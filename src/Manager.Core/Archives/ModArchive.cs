namespace Manager.Core.Archives;

/// <summary>Checks a downloaded archive and extracts its mod files.</summary>
public class ModArchive(IEnumerable<IArchiveReader> readers)
{
    public const long MaxBytes = 2147483648;
    internal const string Protected = "This archive is protected with a password.";
    internal const string TooLarge = "This archive is over 2 GB unpacked.";

    private const string Client = "BepInEx";
    private static readonly string[][] ServerRoots = [["SPT_Runtime", "user", "mods"], ["user", "mods"]];

    private readonly IArchiveReader[] _readers = readers.ToArray();

    public ModLayout Inspect(string file)
    {
        var reader = ReaderFor(file);
        var entries = Read(() => reader.List(file));
        CheckEntries(entries);

        var files = entries.Select(e => (Name: e.Path, Parts: ArchivePaths.Split(e.Path))).ToList();
        var skip = HasWrappingFolder(files.Select(f => f.Parts).ToList()) ? 1 : 0;

        var server = new Dictionary<string, string>();
        var client = new Dictionary<string, string>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, allParts) in files)
        {
            var parts = allParts[skip..];
            if (IsClientFile(parts))
                Add(client, name, string.Join('/', parts[1..].Prepend(Client)));
            else if (ServerRootOf(parts) is { } root)
            {
                var rest = parts[root.Length..];
                // SPT only loads folders from user/mods.
                if (rest.Length == 1) throw new ModRefusedException("This archive has a file directly in user/mods.");
                Add(server, name, string.Join('/', rest));
            }
        }

        if (server.Count == 0 && client.Count == 0)
            throw new ModRefusedException("This archive has no mod files in user/mods or BepInEx.");
        if (targets.Any(t => Parents(t).Any(targets.Contains)))
            throw new ModRefusedException("This archive has a path that is both a file and a folder.");
        return new ModLayout(server, client);

        void Add(Dictionary<string, string> side, string name, string path)
        {
            var key = (side == client ? "client/" : "server/") + path;
            if (!targets.Add(key)) throw new ModRefusedException("This archive has the same file twice.");
            side.Add(name, path);
        }
    }

    /// <summary>Whether a list of an archive's files has server and client files, by the rules of <see cref="Inspect"/>.</summary>
    public static (bool Server, bool Client) Sides(IReadOnlyList<string> paths)
    {
        var files = paths.Select(ArchivePaths.Split).ToList();
        if (HasWrappingFolder(files)) files = files.Select(f => f[1..]).ToList();
        return (files.Any(f => ServerRootOf(f) is not null), files.Any(IsClientFile));
    }

    public void Extract(string file, ModLayout layout, string serverDir, string clientDir)
    {
        var targets = new Dictionary<string, string>();

        // The layout is checked again here, so no caller can write outside the two folders.
        foreach (var (name, path) in layout.Server)
        {
            var parts = ArchivePaths.Split(path);
            if (parts.Length < 2) throw new ModRefusedException(ArchivePaths.Unsafe);
            targets.Add(name, ArchivePaths.Resolve(serverDir, string.Join('/', parts)));
        }

        foreach (var (name, path) in layout.Client)
        {
            var parts = ArchivePaths.Split(path);
            if (parts.Length < 2 || parts[0] != Client) throw new ModRefusedException(ArchivePaths.Unsafe);
            targets.Add(name, ArchivePaths.Resolve(Path.Combine(clientDir, Client), string.Join('/', parts[1..])));
        }

        var reader = ReaderFor(file);
        Read(() =>
        {
            reader.Extract(file, targets);
            return true;
        });
    }

    private IArchiveReader ReaderFor(string file)
    {
        var header = new byte[8];
        int length;
        using (var stream = File.OpenRead(file))
            length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);

        return _readers.FirstOrDefault(r => r.CanRead(header.AsSpan(0, length)))
            ?? throw new ModRefusedException("This file is not a zip or 7z file.");
    }

    // The archive libraries throw many kinds of exception on bad input. Disk errors are passed on as they are.
    private static T Read<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException
            || e is not (ModRefusedException or IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            throw new ModRefusedException("This archive is damaged.");
        }
    }

    private static void CheckEntries(IReadOnlyList<ArchiveEntry> entries)
    {
        var left = MaxBytes;
        foreach (var entry in entries)
        {
            if (entry.IsProtected) throw new ModRefusedException(Protected);
            if (entry.IsLink) throw new ModRefusedException("This archive contains a link.");
            if (entry.Size < 0 || entry.Size > left) throw new ModRefusedException(TooLarge);
            left -= entry.Size;
        }
    }

    // Exactly one folder around everything, and not a folder that is itself part of a mod path.
    private static bool HasWrappingFolder(IReadOnlyList<string[]> files) =>
        files.Count > 0
        && files.All(f => f.Length > 1 && Same(f[0], files[0][0]))
        && !Same(files[0][0], Client)
        && !ServerRoots.Any(root => Same(files[0][0], root[0]));

    private static bool IsClientFile(string[] parts) => parts.Length > 1 && Same(parts[0], Client);

    private static string[]? ServerRootOf(string[] parts) => ServerRoots.FirstOrDefault(root => IsUnder(parts, root));

    private static IEnumerable<string> Parents(string path)
    {
        for (var end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
            yield return path[..end];
    }

    private static bool IsUnder(string[] parts, string[] root) =>
        parts.Length > root.Length && root.Select((segment, i) => Same(segment, parts[i])).All(same => same);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
