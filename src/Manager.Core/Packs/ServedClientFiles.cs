using System.Security.Cryptography;
using Manager.Core.Mods;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Packs;

/// <summary>
/// Keeps a BepInEx folder beside SPT with the client mods of all players in it. Server mods that send client mods to
/// players, such as NarcoNet, look for it there. The folder is the manager's: whatever else is in it is deleted.
/// Without <see cref="ManagerPaths.ServedClient"/> this does nothing.
/// </summary>
public sealed class ServedClientFiles(ManagerPaths paths, IClientExtras? extras = null) : IModsChanged
{
    private const string Top = "BepInEx";

    // Everybody may read, and only the manager may write: SPT's mods must not change what the manager works on.
    private const UnixFileMode FileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode FolderMode =
        FileMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    // As the disk compares names.
    private static readonly StringComparer Names =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _lock = new();

    public void ModsChanged(IReadOnlyList<InstalledMod> mods)
    {
        if (paths.ServedClient is not { } root) return;
        lock (_lock)
        {
            var wanted = new HashSet<string>(Names);
            var spelling = Spelling();
            var incoming = Path.Combine(root, ".incoming");
            try
            {
                // SPT may be sending these files right now. A file that is missing here is deleted at the players, so
                // each one is replaced in one step, and the old ones only go when all new ones are there.
                new ClientFileSet(paths, mods, extras).Each((source, parts) =>
                {
                    if (parts.Length < 2 || !parts[0].Equals(Top, StringComparison.OrdinalIgnoreCase)) return;
                    var names = Spelled(parts[1..], spelling);
                    for (var length = 1; length <= names.Length; length++) wanted.Add(Join(root, names.Take(length)));
                    Put(source, root, names, incoming);
                });
            }
            finally
            {
                Delete(incoming);
            }
            DeleteOthers(root, wanted);
        }
    }

    /// <summary>
    /// The names of folders as first seen. Players' Windows takes "Plugins" and "plugins" as one folder, so it must
    /// be one here. BepInEx's own folders have the names that sync mods look for.
    /// </summary>
    private static Dictionary<string, string> Spelling() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["plugins"] = "plugins", ["patchers"] = "patchers", ["config"] = "config",
    };

    private static string[] Spelled(string[] parts, Dictionary<string, string> spelling)
    {
        var names = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var key = string.Join('/', parts.Take(i + 1));
            if (!spelling.TryGetValue(key, out var name)) spelling[key] = name = parts[i];
            names[i] = name;
        }
        return names;
    }

    private static void Put(string source, string root, string[] names, string incoming)
    {
        var folder = root;
        MakeFolder(folder);
        foreach (var name in names[..^1]) MakeFolder(folder = Path.Combine(folder, name));

        var target = Path.Combine(folder, names[^1]);
        if (Directory.Exists(target)) Delete(target);
        if (IsSame(source, target)) return; // Left alone, so that nobody has to look at it again.
        File.Copy(source, incoming, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(incoming, FileMode);
        Rename(incoming, target);
    }

    private static void MakeFolder(string folder)
    {
        if (Directory.Exists(folder)) return;
        Delete(folder); // An older version may have had a file with this name.
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, FolderMode);
    }

    /// <summary>Copies keep their date, so most files need not be read, which takes long on a slow disk.</summary>
    private static bool IsSame(string one, string other)
    {
        var (from, to) = (new FileInfo(one), new FileInfo(other));
        return to.Exists && from.Length == to.Length && (from.LastWriteTimeUtc == to.LastWriteTimeUtc || Hash(one).SequenceEqual(Hash(other)));
    }

    private static byte[] Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    private static void DeleteOthers(string folder, HashSet<string> wanted)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var entry in Directory.GetFileSystemEntries(folder))
            if (!wanted.Contains(entry)) Delete(entry);
            else if (Directory.Exists(entry)) DeleteOthers(entry, wanted);
    }
}

/// <summary>Tells several others that the mods changed (Composite). All are told, even if one fails.</summary>
public sealed class ModsChangedGroup(params IReadOnlyList<IModsChanged> members) : IModsChanged
{
    public void ModsChanged(IReadOnlyList<InstalledMod> mods)
    {
        var errors = new List<Exception>();
        foreach (var member in members)
            try
            {
                member.ModsChanged(mods);
            }
            catch (Exception e)
            {
                errors.Add(e);
            }
        if (errors.Count > 0) throw new IOException(string.Join(' ', errors.Select(e => e.Message).Distinct()), errors[0]);
    }
}
