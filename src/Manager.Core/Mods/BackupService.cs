using System.Globalization;
using System.Text.RegularExpressions;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Mods;

/// <summary>
/// Copies of the mods to go back to (Memento). Full backups also hold the profiles, for the admin to use:
/// nothing here ever writes to the live profiles. SPT must be stopped, except for a copy of client files only.
/// Files that did not change are shared with the backup before, so nothing may write into a backup.
/// </summary>
public partial class BackupService(ManagerPaths paths, TimeProvider time)
{
    private const int Kept = 10;
    private const string NameFormat = "yyyyMMdd-HHmmss";
    private const string Mods = "mods", Profiles = "profiles", Client = "client", ModsJson = "mods.json";

    // Backups are built and thrown away under this name, so half a backup never looks like a real one.
    private string Incomplete => Path.Combine(paths.Backups, "incomplete");

    /// <summary>Backs up profiles and mods, and returns the backup's folder. Keeps the last ten.</summary>
    public string Create(CancellationToken ct)
    {
        Build(Incomplete, ct, (copy, before) =>
        {
            CopyFolder(paths.Profiles, copy, Profiles, before, ct);
            CopyFolder(paths.UserMods, copy, Mods, before, ct);
        });

        var made = time.GetUtcNow();
        while (Path.Exists(NameAt(made))) made = made.AddSeconds(1);
        Directory.Move(Incomplete, NameAt(made));
        Prune(NameAt(made));
        return NameAt(made);

        string NameAt(DateTimeOffset at) =>
            Path.Combine(paths.Backups, at.ToString(NameFormat, CultureInfo.InvariantCulture));
    }

    /// <summary>Copies only what a change of client files touches. Not one of the ten backups.</summary>
    public string CreateClientCopy(CancellationToken ct)
    {
        var part = paths.ClientUndo + ".part";
        Build(part, ct, (_, _) => { });
        Delete(paths.ClientUndo);
        Directory.Move(part, paths.ClientUndo);
        return paths.ClientUndo;
    }

    public void DeleteClientCopy() => Delete(paths.ClientUndo);

    /// <summary>
    /// Puts the mods back as they were in the backup. Can be cut off anywhere and done again. Everything is
    /// copied next to its place first, and then whole folders change places by renaming. If anything fails, what
    /// was there before is back and nothing of it is deleted.
    /// </summary>
    public void Restore(string backup, bool clientOnly)
    {
        var list = Path.Combine(backup, ModsJson);
        var id = Guid.NewGuid().ToString("N");
        var folders = new List<Swap>();
        if (!clientOnly) folders.Add(new Swap(Path.Combine(backup, Mods), paths.UserMods, id));
        folders.Add(new Swap(Path.Combine(backup, Client), paths.Client, id));
        if (!File.Exists(list) || !folders.All(f => Directory.Exists(f.From)))
            throw new IOException("The backup is not complete.");

        var newList = paths.ModsJson + ".restore";
        var renamed = new Stack<(string From, string To)>();
        try
        {
            foreach (var folder in folders)
            {
                DeleteLeftovers(folder.Live, "restore");
                Directory.CreateDirectory(folder.New);
                // First, so that what is copied into it gets the right group too.
                if (AccessSource(folder.Live) is { } source) CopyAccess(source, folder.New);
                CopyContents(folder.From, folder.New);
            }
            ConfigFiles.Replace(newList, File.ReadAllBytes(list));

            foreach (var folder in folders)
            {
                if (ConfigFiles.Exists(folder.Live)) Move(folder.Live, folder.Old);
                Move(folder.New, folder.Live);
            }
            Move(newList, paths.ModsJson);
        }
        catch
        {
            foreach (var (from, to) in renamed) Try(() => Rename(to, from));
            foreach (var folder in folders) Try(() => Delete(folder.New));
            Try(() => File.Delete(newList));
            throw;
        }

        DeleteLeftovers();

        void Move(string from, string to)
        {
            Rename(from, to);
            renamed.Push((from, to));
        }
    }

    /// <summary>
    /// Deletes what earlier restores left next to the live folders, as far as possible: SPT's mods can make
    /// folders that the manager may not empty.
    /// </summary>
    public void DeleteLeftovers()
    {
        foreach (var live in new[] { paths.UserMods, paths.Client })
        {
            DeleteLeftovers(live, "restore");
            // Without a live folder, the one set aside is the only one there is.
            if (Directory.Exists(live)) DeleteLeftovers(live, "old");
        }
    }

    /// <summary>One step of a restore. Both names are in the same folder.</summary>
    protected virtual void Rename(string from, string to) => LinkSafeFiles.Rename(from, to);

    /// <summary>A folder to put back: the live one is set aside as Old, and New takes its place.</summary>
    private sealed record Swap(string From, string Live, string Id)
    {
        public string New => $"{Live}.restore-{Id}";
        public string Old => $"{Live}.old-{Id}";
    }

    private static void DeleteLeftovers(string live, string kind)
    {
        Try(() =>
        {
            foreach (var path in Leftovers(live, kind)) Try(() => Delete(path));
        });
    }

    private static List<string> Leftovers(string live, string kind)
    {
        var parent = Path.GetDirectoryName(live)!;
        var start = $"{Path.GetFileName(live)}.{kind}-";
        if (!Directory.Exists(parent)) return [];
        return Directory.GetFileSystemEntries(parent, start + "*")
            .Where(path => Guid.TryParseExact(Path.GetFileName(path)[start.Length..], "N", out _))
            .ToList();
    }

    // After a kill between two renames there is no live folder, but the one set aside knows its rights.
    private static string? AccessSource(string live) =>
        IsFolder(live) ? live : Leftovers(live, "old").Where(IsFolder).MaxBy(Directory.GetLastWriteTimeUtc);

    private static bool IsFolder(string path) => !IsLink(path) && Directory.Exists(path);

    private void Build(string copy, CancellationToken ct, Action<string, string?> addMore)
    {
        Delete(copy);
        var before = Newest();
        try
        {
            Directory.CreateDirectory(copy);
            CopyFolder(paths.Client, copy, Client, before, ct);
            // Always there, so that a backup without it is known to be broken.
            if (File.Exists(paths.ModsJson)) File.Copy(paths.ModsJson, Path.Combine(copy, ModsJson));
            else File.WriteAllText(Path.Combine(copy, ModsJson), "[]");
            addMore(copy, before);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            Try(() => Delete(copy)); // The next backup deletes what is left.
            throw;
        }
    }

    private static void CopyFolder(string from, string copy, string name, string? before, CancellationToken ct)
    {
        var to = Path.Combine(copy, name);
        if (IsLink(from)) throw new IOException($"user/{Path.GetFileName(from)} is a link.");
        if (Directory.Exists(from)) CopyContents(from, to, ct, before is null ? null : Path.Combine(before, name));
        else Directory.CreateDirectory(to);
    }

    private string? Newest() => Directory.Exists(paths.Backups) ? NewestFirst().FirstOrDefault() : null;

    private IEnumerable<string> NewestFirst() => Directory.GetDirectories(paths.Backups)
        .Where(folder => BackupName().IsMatch(Path.GetFileName(folder)) && !IsLink(folder))
        .OrderByDescending(folder => Path.GetFileName(folder), StringComparer.Ordinal);

    private void Prune(string current)
    {
        var old = NewestFirst().Where(folder => folder != current).Skip(Kept - 1).ToList();
        foreach (var folder in old)
        {
            try
            {
                Directory.Move(folder, Incomplete);
                Delete(Incomplete);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return; // An old backup too many is no reason to stop. The next change tries again.
            }
        }
    }

    // For cleaning up, which must not hide or cause a failure.
    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^[0-9]{8}-[0-9]{6}\z")]
    private static partial Regex BackupName();
}
