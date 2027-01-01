using System.Security.Cryptography;
using Manager.Core.Archives;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Mods;

/// <summary>The files of installed mods.</summary>
public interface IModFiles
{
    /// <summary>Installs or updates, and returns the details with the files filled in.</summary>
    InstalledMod Install(InstalledMod details, string archive, IReadOnlyList<InstalledMod> installed);

    void Remove(InstalledMod mod);

    /// <summary>
    /// Refuses files that belong to another mod or to a folder added by hand. Installing checks this too, but only once
    /// SPT is stopped.
    /// </summary>
    /// <param name="removed">Mods that will be removed before, so their folders are free.</param>
    void RefuseTaken(int modId, ModLayout layout, IReadOnlyList<InstalledMod> installed, IReadOnlyList<InstalledMod> removed);

    /// <summary>Folders in user/mods that hold no file of any installed mod.</summary>
    IReadOnlyList<string> AddedByHand(IReadOnlyList<InstalledMod> installed);
}

/// <summary>
/// Puts a mod's files in place and takes them away again. There is no rollback here: the caller stops SPT
/// and takes a backup first. The caller also saves the list after each call, before the next one.
/// </summary>
public class ModFiles(ManagerPaths paths, ModArchive archives, IModStore store) : IModFiles
{
    public InstalledMod Install(InstalledMod details, string archive, IReadOnlyList<InstalledMod> installed)
    {
        var layout = WithoutSharedDocuments(details.ModId, archives.Inspect(archive), installed);
        // Extracting can stop halfway and follows links, so it goes to a new folder of the manager's own.
        var staging = Path.Combine(paths.Staging, Guid.NewGuid().ToString("N"));
        try
        {
            var serverStage = Path.Combine(staging, "server");
            var clientStage = Path.Combine(staging, "client");
            archives.Extract(archive, layout, serverStage, clientStage);

            RefuseClashes(details.ModId, layout, installed);

            var previous = installed.FirstOrDefault(m => m.ModId == details.ModId);
            var server = InstallServer(serverStage, layout.Server.Values.ToList(), previous, installed);
            var client = InstallClient(clientStage, layout.Client.Values.ToList(), details.ModId, previous);
            return details with { ServerFiles = server, ClientFiles = client };
        }
        finally
        {
            Delete(staging);
        }
    }

    public void RefuseTaken(int modId, ModLayout layout, IReadOnlyList<InstalledMod> installed, IReadOnlyList<InstalledMod> removed)
    {
        layout = WithoutSharedDocuments(modId, layout, installed);
        RefuseClashes(modId, layout, installed);
        var old = Recorded(installed.FirstOrDefault(m => m.ModId == modId)?.ServerFiles ?? []).Select(f => f.Parts).ToList();
        RefuseHandFolders(layout.Server.Values.ToList(), old, [.. installed, .. removed]);
    }

    public void Remove(InstalledMod mod)
    {
        var root = paths.UserMods;
        var mine = Recorded(mod.ServerFiles).Select(f => f.Parts).ToList();
        var theirs = store.Load()
            .Where(m => m.ModId != mod.ModId)
            .SelectMany(m => Recorded(m.ServerFiles))
            .Select(f => f.Parts)
            .ToList();
        if (mine.Count > 0) RefuseLinkedRoot();

        foreach (var folder in mine.GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase))
        {
            if (theirs.Any(p => Same(p[0], folder.Key)))
                foreach (var parts in folder) RemoveShared(parts, theirs);
            else if (Find(root, folder.Key) is { } name)
            {
                var path = Path.Combine(root, name);
                if (Directory.Exists(path) || IsLink(path)) Delete(path);
            }
        }

        Delete(paths.ClientFiles(mod.ModId));
    }

    public IReadOnlyList<string> AddedByHand(IReadOnlyList<InstalledMod> installed) =>
        NotInstalled(installed).Where(name => name != SaveMod.Folder).ToList();

    private IReadOnlyList<string> NotInstalled(IReadOnlyList<InstalledMod> installed)
    {
        if (!Directory.Exists(paths.UserMods)) return [];
        var owned = installed
            .SelectMany(m => Recorded(m.ServerFiles))
            .Select(f => Find(paths.UserMods, f.Parts[0]))
            .ToHashSet(StringComparer.Ordinal);
        return Directory.GetDirectories(paths.UserMods)
            .Select(folder => Path.GetFileName(folder))
            .Where(name => !owned.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private List<InstalledFile> InstallServer(
        string stage, IReadOnlyList<string> incoming, InstalledMod? previous, IReadOnlyList<InstalledMod> installed)
    {
        var root = paths.UserMods;
        var old = Recorded(previous?.ServerFiles ?? []).ToList();
        if (incoming.Count == 0 && old.Count == 0) return [];
        RefuseLinkedRoot();

        var others = installed.Where(m => m.ModId != previous?.ModId).SelectMany(m => Recorded(m.ServerFiles));
        RefuseHandFolders(incoming, old.Select(f => f.Parts).ToList(), installed);

        // Everything is checked before anything in user/mods changes.
        var plan = new SpellingPlan(root, old.Select(f => f.Parts).ToList(), others.Select(f => f.Parts).ToList());
        var writes = incoming.Select(p => (Staged: Path.Combine(stage, p), Path: plan.Incoming(p.Split('/')))).ToList();
        var recorded = old.Select(f => (Path: plan.Recorded(f.Parts), f.Sha256)).ToList();

        foreach (var path in writes.Select(w => w.Path).Concat(recorded.Select(f => f.Path)))
            RefuseUnsafeEntry(path.Current);

        var shipped = writes.Select(w => w.Path.ToString()).ToHashSet(StringComparer.Ordinal);
        var dropped = recorded
            .Where(f => !shipped.Contains(f.Path.ToString()))
            .Where(f => Join(root, f.Path.Current) is var file && File.Exists(file) && !ChangedByAdmin(file, f.Sha256))
            .Select(f => f.Path)
            .ToList();
        var doomed = dropped.Select(p => Join(root, p.Current)).ToHashSet(StringComparer.Ordinal);
        foreach (var (_, path) in writes) RefuseBlocked(path.Current, doomed);

        var lastShipped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, hash) in recorded) lastShipped[path.ToString()] = hash;

        plan.Rename();

        foreach (var path in dropped)
        {
            File.Delete(Join(root, path.Final));
            PruneEmpty(root, path.Final);
        }

        var records = new List<InstalledFile>();
        foreach (var (staged, path) in writes)
        {
            var target = Join(root, path.Final);
            if (!File.Exists(target) || !ChangedByAdmin(target, lastShipped.GetValueOrDefault(path.ToString())))
                Copy(staged, target);
            records.Add(new InstalledFile(path.ToString(), Hash(staged)));
        }
        return records;
    }

    // A folder added by hand is never written to. A second spelling next to one of this mod's own is left alone.
    private void RefuseHandFolders(
        IReadOnlyList<string> incoming, IReadOnlyList<string[]> old, IReadOnlyList<InstalledMod> installed)
    {
        var exact = incoming.Select(p => p.Split('/')[0]).ToHashSet(StringComparer.Ordinal);
        var anyCase = exact.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = old.Select(p => p[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (NotInstalled(installed).FirstOrDefault(h => exact.Contains(h) || (anyCase.Contains(h) && !own.Contains(h)))
            is { } taken)
            throw new ModRefusedException($"The folder {taken} in user/mods was added by hand.");
    }

    // Links are never followed, and opening a pipe or a device could block for good.
    private void RefuseUnsafeEntry(string[] parts)
    {
        var link = FirstLink(paths.UserMods, parts);
        if (link >= 0)
            throw new ModRefusedException($"user/mods/{string.Join('/', parts.Take(link + 1))} is a link. Delete it first.");
        if (IsSpecial(Join(paths.UserMods, parts)))
            throw new ModRefusedException($"user/mods/{string.Join('/', parts)} is not a normal file. Delete it first.");
    }

    // Only the manager has these files, so the whole folder is written again, but for what the admin changed.
    private List<InstalledFile> InstallClient(string stage, IReadOnlyList<string> incoming, int modId, InstalledMod? previous)
    {
        var root = paths.ClientFiles(modId);
        var changed = Recorded(previous?.ClientFiles ?? [])
            .Select(f => (Path: string.Join('/', f.Parts), File: Join(root, f.Parts), f.Parts, f.Sha256))
            .Where(f => !IsLink(root) && FirstLink(root, f.Parts) < 0 && File.Exists(f.File) && ChangedByAdmin(f.File, f.Sha256))
            .DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(f => f.Path, f => File.ReadAllBytes(f.File), StringComparer.OrdinalIgnoreCase);
        Delete(root);

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<InstalledFile>();
        foreach (var path in incoming)
        {
            var parts = Spell(root, path.Split('/'), seen);
            var staged = Path.Combine(stage, path);
            Copy(staged, Join(root, parts));
            if (changed.GetValueOrDefault(path) is { } kept) File.WriteAllBytes(Join(root, parts), kept);
            records.Add(new InstalledFile(string.Join('/', parts), Hash(staged)));
        }
        return records;
    }

    // Another mod shares this folder, so only this file goes. A link is deleted itself, never followed.
    private void RemoveShared(string[] recorded, IReadOnlyList<string[]> theirs)
    {
        var root = paths.UserMods;
        var parts = Spell(root, recorded, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var link = FirstLink(root, parts);
        if (link >= 0)
        {
            var toFile = link == parts.Length - 1;
            parts = parts[..(link + 1)];
            var prefix = string.Join('/', parts) + "/";
            // Another mod's files are reached through this link, so it stays.
            if (!toFile && theirs.Any(p => string.Join('/', p).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return;
        }

        var path = Join(root, parts);
        if (link >= 0 || File.Exists(path)) Delete(path);
        PruneEmpty(root, parts);
    }

    // An add-on often brings the licence of its mod. The one that is there stays, and it keeps a single owner, so that no
    // path is in the player pack twice.
    private static ModLayout WithoutSharedDocuments(int modId, ModLayout layout, IReadOnlyList<InstalledMod> installed)
    {
        var others = installed.Where(m => m.ModId != modId).ToList();
        return new ModLayout(Without(layout.Server, m => m.ServerFiles), Without(layout.Client, m => m.ClientFiles));

        Dictionary<string, string> Without(
            IReadOnlyDictionary<string, string> incoming, Func<InstalledMod, IReadOnlyList<InstalledFile>> side)
        {
            var taken = others.SelectMany(m => Recorded(side(m))).Select(f => string.Join('/', f.Parts))
                .Where(DocumentFile.Is).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return incoming.Where(f => !taken.Contains(f.Value)).ToDictionary();
        }
    }

    private static void RefuseClashes(int modId, ModLayout layout, IReadOnlyList<InstalledMod> installed)
    {
        var others = installed.Where(m => m.ModId != modId).ToList();
        RefuseClashes(others, m => m.ServerFiles, layout.Server.Values.ToList());
        RefuseClashes(others, m => m.ClientFiles, layout.Client.Values.ToList());
    }

    private static void RefuseClashes(
        IReadOnlyList<InstalledMod> others,
        Func<InstalledMod, IReadOnlyList<InstalledFile>> side,
        IReadOnlyList<string> incoming)
    {
        var files = incoming.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = incoming.SelectMany(Parents).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var other in others)
        foreach (var (parts, _) in Recorded(side(other)))
        {
            var path = string.Join('/', parts);
            if (files.Contains(path) || folders.Contains(path) || Parents(path).Any(files.Contains))
                throw new ModRefusedException($"{other.Name} already has the file {path}.");
        }
    }

    // A file cannot go where a folder stays, or under a file that stays.
    private void RefuseBlocked(string[] parts, HashSet<string> doomed)
    {
        var target = Join(paths.UserMods, parts);
        var parents = Enumerable.Range(1, parts.Length - 1).Select(n => Join(paths.UserMods, parts.Take(n)));
        if (parents.Any(p => File.Exists(p) && !doomed.Contains(p)) || (Directory.Exists(target) && !Empties(target)))
            throw new ModRefusedException($"user/mods/{string.Join('/', parts)} is in the way. Delete it first.");

        bool Empties(string folder)
        {
            var entries = Directory.GetFileSystemEntries(folder);
            return entries.Length > 0
                && entries.All(e => !IsLink(e) && (Directory.Exists(e) ? Empties(e) : doomed.Contains(e)));
        }
    }

    private void RefuseLinkedRoot()
    {
        if (IsLink(paths.UserMods)) throw new ModRefusedException("user/mods is a link. Delete it first.");
    }

    // The list is a file on disk, so its paths are checked like any others. Unsafe ones are ignored.
    private static IEnumerable<(string[] Parts, string Sha256)> Recorded(IReadOnlyList<InstalledFile> files)
    {
        foreach (var file in files)
        {
            string[] parts;
            try
            {
                parts = ArchivePaths.Split(file.Path);
            }
            catch (ModRefusedException)
            {
                continue;
            }
            // A single name would be a whole folder, not a file in one.
            if (parts.Length > 1) yield return (parts, file.Sha256);
        }
    }

    // DLLs are always replaced. Any other file is the admin's once it differs from what was shipped.
    private static bool ChangedByAdmin(string file, string? shippedHash) =>
        !Same(Path.GetExtension(file), ".dll") && Hash(file) != shippedHash;

    // A new file, not a move or an overwrite, so it takes the group of the folder it lands in.
    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Delete(to);
        File.Copy(from, to);
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (var end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
            yield return path[..end];
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
