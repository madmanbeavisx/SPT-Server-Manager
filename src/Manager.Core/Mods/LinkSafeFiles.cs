using System.Runtime.InteropServices;

namespace Manager.Core.Mods;

/// <summary>
/// File operations for folders that server mods can write to. Nothing here goes through a symbolic link or
/// junction. Paths are given as a root and the names below it.
/// </summary>
internal static class LinkSafeFiles
{
    public static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    /// <summary>
    /// A named pipe, socket or device. .NET cannot tell these from files, so Linux is asked directly.
    /// Does not follow a link and does not open anything.
    /// </summary>
    public static bool IsSpecial(string path)
    {
        const int currentFolder = -100, noFollow = 0x100;
        const uint wantType = 1;
        const int typeMask = 0xF000, regular = 0x8000, folder = 0x4000, link = 0xA000;
        if (!OperatingSystem.IsLinux()) return false;

        // struct statx is 256 bytes on every architecture, with the 16-bit mode at byte 28.
        var result = new byte[256];
        if (Statx(currentFolder, path, noFollow, wantType, result) != 0) return false; // Nothing there.
        return (BitConverter.ToUInt16(result, 28) & typeMask) is not (regular or folder or link);
    }

    [DllImport("libc.so.6", EntryPoint = "statx")]
    private static extern int Statx(
        int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] result);

    /// <summary>
    /// Renames whatever has this name; a link is renamed itself. A file in the way is replaced. Within one parent
    /// folder this needs no rights on the renamed folder. .NET's own calls cannot rename every kind of entry.
    /// </summary>
    public static void Rename(string from, string to)
    {
        if (OperatingSystem.IsLinux())
        {
            if (LinuxRename(from, to) != 0)
                throw new IOException($"{from} could not be renamed: {Marshal.GetLastPInvokeErrorMessage()}.");
        }
        else if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to, overwrite: true);
    }

    [DllImport("libc.so.6", EntryPoint = "rename", SetLastError = true)]
    private static extern int LinuxRename(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    /// <summary>Gives a file a second name. Returns false where the disk cannot do that, such as between two disks.</summary>
    public static bool TryHardLink(string path, string target) =>
        OperatingSystem.IsWindows() ? CreateHardLink(path, target, 0) : LinuxLink(target, path) == 0;

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string path, string target, nint security);

    [DllImport("libc.so.6", EntryPoint = "link", SetLastError = true)]
    private static extern int LinuxLink(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string target, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    /// <summary>
    /// Gives a folder the group and mode of another one. As far as possible: some disks do not know them, and
    /// that must not stop the caller.
    /// </summary>
    public static void CopyAccess(string from, string to)
    {
        const int currentFolder = -100, noFollow = 0x100, keepOwner = -1;
        const uint wantGroup = 0x10;
        if (!OperatingSystem.IsLinux()) return;

        var result = new byte[256]; // As above, with the group at byte 24.
        if (Statx(currentFolder, from, noFollow, wantGroup, result) == 0)
            _ = Chown(to, keepOwner, BitConverter.ToInt32(result, 24));
        try
        {
            File.SetUnixFileMode(to, File.GetUnixFileMode(from)); // After the group, which can clear the setgid bit.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [DllImport("libc.so.6", EntryPoint = "lchown")]
    private static extern int Chown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int owner, int group);

    public static string Join(string root, IEnumerable<string> parts) => Path.Combine([root, .. parts]);

    /// <summary>The name in <paramref name="folder"/> matching exactly, or else ignoring letter case.</summary>
    public static string? Find(string folder, string name)
    {
        if (!Directory.Exists(folder)) return null;
        var matches = Directory.EnumerateFileSystemEntries(folder)
            .Select(entry => Path.GetFileName(entry))
            .Where(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
        return matches.Contains(name) ? name : matches.FirstOrDefault();
    }

    /// <summary>
    /// The names spelled as they are on disk, or as first seen in <paramref name="seen"/>, so that two
    /// spellings never become two folders.
    /// </summary>
    public static string[] Spell(string root, string[] parts, Dictionary<string, string> seen)
    {
        var spelled = new string[parts.Length];
        var folder = root;
        var linked = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var key = string.Join('/', parts.Take(i + 1));
            spelled[i] = seen.GetValueOrDefault(key) ?? (linked ? null : Find(folder, parts[i])) ?? parts[i];
            seen[key] = spelled[i];
            folder = Path.Combine(folder, spelled[i]);
            linked = linked || IsLink(folder);
        }
        return spelled;
    }

    /// <summary>The position of the first name that is a link, or -1.</summary>
    public static int FirstLink(string root, string[] parts)
    {
        for (var i = 0; i < parts.Length; i++)
            if (IsLink(root = Path.Combine(root, parts[i])))
                return i;
        return -1;
    }

    /// <summary>Deletes a file, a folder with everything in it, or a link itself. Does nothing if missing.</summary>
    public static void Delete(string path)
    {
        if (IsLink(path))
        {
            // Windows removes a link to a folder as a folder.
            if (OperatingSystem.IsWindows() && File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                Directory.Delete(path);
            else
                File.Delete(path);
        }
        else if (Directory.Exists(path))
        {
            foreach (var entry in Directory.GetFileSystemEntries(path)) Delete(entry);
            Directory.Delete(path);
        }
        else if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>
    /// Copies everything in a folder. A link is made again as a link, and special files are left out.
    /// </summary>
    /// <param name="before">An earlier copy that nobody writes to. Files that did not change since are shared with it. Null for none.</param>
    public static void CopyContents(string from, string to, CancellationToken ct = default, string? before = null)
    {
        Directory.CreateDirectory(to);
        if (before is not null && (IsLink(before) || !Directory.Exists(before))) before = null;
        foreach (var entry in Directory.GetFileSystemEntries(from))
        {
            ct.ThrowIfCancellationRequested();
            var copy = Path.Combine(to, Path.GetFileName(entry));
            if (new FileInfo(entry).LinkTarget is { } target)
            {
                // Windows has two kinds of link.
                if (File.GetAttributes(entry).HasFlag(FileAttributes.Directory)) Directory.CreateSymbolicLink(copy, target);
                else File.CreateSymbolicLink(copy, target);
            }
            else if (IsSpecial(entry)) continue;
            else if (Directory.Exists(entry)) CopyContents(entry, copy, ct, before is null ? null : Path.Combine(before, Path.GetFileName(entry)));
            else if (before is null || !TryShare(entry, Path.Combine(before, Path.GetFileName(entry)), copy)) File.Copy(entry, copy);
        }
    }

    private static bool TryShare(string file, string before, string copy)
    {
        var (now, then) = (new FileInfo(file), new FileInfo(before));
        return then.Exists && then.LinkTarget is null && !IsSpecial(before)
            && now.Length == then.Length && now.LastWriteTimeUtc == then.LastWriteTimeUtc && TryHardLink(copy, before);
    }

    /// <summary>Deletes the folders above a removed entry that are now empty, but never the root.</summary>
    public static void PruneEmpty(string root, string[] parts)
    {
        for (var length = parts.Length - 1; length > 0; length--)
        {
            var folder = Join(root, parts.Take(length));
            if (!Directory.Exists(folder)) continue;
            if (IsLink(folder) || Directory.EnumerateFileSystemEntries(folder).Any()) return;
            Directory.Delete(folder);
        }
    }
}
