using System.Buffers.Text;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Manager.Core.Mods;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Packs;

/// <summary>The zip with client mods that players download, and the secret code in its link.</summary>
public interface IPlayerPack
{
    string Code { get; }

    /// <summary>Compares in constant time.</summary>
    bool IsCode(string text);

    /// <summary>The current pack, or null if there is none. It stays readable while a new one is made.</summary>
    Stream? OpenRead();

    /// <summary>Makes the pack again. If that fails, the last good one stays.</summary>
    void Rebuild(IReadOnlyList<InstalledMod> mods);
}

public class PlayerPack(ManagerPaths paths) : IPlayerPack
{
    private const int CodeBytes = 32;
    private const string NewLine = "\r\n"; // Players use Windows.
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly Lock _codeLock = new();
    private readonly Lock _rebuildLock = new();
    private readonly ShippedFiles _shipped = new(Path.Combine(paths.Pack, "shipped.json"));
    private string? _code;

    public string File => Path.Combine(paths.Pack, "player-pack.zip");

    private string CodeFile => Path.Combine(paths.Pack, "code");

    /// <summary>Made once and kept, so that the link friends have stays right.</summary>
    public string Code
    {
        get
        {
            lock (_codeLock) return _code ??= ReadCode() ?? MakeCode();
        }
    }

    public bool IsCode(string text) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(Code));

    public Stream? OpenRead()
    {
        try
        {
            // Sharing also allows the file to be replaced by a newer one.
            return new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void Rebuild(IReadOnlyList<InstalledMod> mods)
    {
        lock (_rebuildLock)
        {
            var contents = mods.Where(m => m.ClientFiles.Count > 0).ToList();
            var current = contents.SelectMany(m => m.ClientFiles).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Directory.CreateDirectory(paths.Pack);
            var before = _shipped.Load();
            var remove = before.Where(path => !current.Contains(path)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (current.Count == 0 && remove.Count == 0) return;

            var temp = File + ".tmp";
            try
            {
                Write(temp, contents, remove);
                // Saved before the pack is out, so that a cut-off here cannot make the manager forget a file.
                _shipped.Save([.. current, .. remove]);
                try
                {
                    Rename(temp, File);
                }
                catch
                {
                    _shipped.Save(before);
                    throw;
                }
            }
            finally
            {
                System.IO.File.Delete(temp);
            }
        }
    }

    private void Write(string target, IReadOnlyList<InstalledMod> mods, IReadOnlyList<string> remove)
    {
        using var zip = new ZipArchive(System.IO.File.Create(target), ZipArchiveMode.Create);
        foreach (var mod in mods)
        foreach (var file in mod.ClientFiles)
            Add(zip, mod, file.Path);

        AddText(zip, "MODS.txt", mods.Select(m => $"{OneLine(m.Name)} {OneLine(m.Version)}").Order(StringComparer.OrdinalIgnoreCase));
        if (remove.Count > 0)
            AddText(zip, "REMOVE-THESE-FILES.txt",
                remove.Prepend("Delete these files from your SPT folder if you have them. They came with an earlier player pack."));
    }

    private void Add(ZipArchive zip, InstalledMod mod, string path) => ClientFileSource.Use(paths, mod, path,
        (source, parts) => zip.CreateEntryFromFile(source, string.Join('/', parts)));

    private static void AddText(ZipArchive zip, string name, IEnumerable<string> lines)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        foreach (var line in lines) writer.Write(line + NewLine);
    }

    // Names come from the Forge.
    private static string OneLine(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));

    private string? ReadCode()
    {
        if (!System.IO.File.Exists(CodeFile)) return null;
        var saved = System.IO.File.ReadAllText(CodeFile);
        return saved.Length == Base64Url.GetEncodedLength(CodeBytes) && Base64Url.IsValid(saved) ? saved : null;
    }

    private string MakeCode()
    {
        var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(CodeBytes));
        Directory.CreateDirectory(paths.Pack);
        ConfigFiles.Replace(CodeFile, Encoding.ASCII.GetBytes(code), OwnerOnly);
        return code;
    }
}

/// <summary>Makes the player pack again whenever the mods change (Adapter).</summary>
public sealed class PackRebuilder(IPlayerPack pack) : IModsChanged
{
    public void ModsChanged(IReadOnlyList<InstalledMod> mods) => pack.Rebuild(mods);
}
