using System.Security.Cryptography;
using System.Text;
using Manager.Core.Archives;
using Manager.Core.Mods;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Files;

/// <summary>A file cannot be opened or saved. The message is shown to the user.</summary>
public sealed class FileRefusedException(string message) : Exception(message);

/// <summary>The file is not the one that was opened any more.</summary>
public sealed class FileChangedException() : Exception(
    "This file was changed by something else since you opened it. Copy your text, open the file again and make the change there.");

public sealed record EditableFile(string Path, string Name);

public sealed record EditableGroup(string Area, string Name, IReadOnlyList<EditableFile> Files);

/// <param name="Version">Says which content this is. Needed to save.</param>
/// <param name="CanUndo">Whether the content from before the last save is still known.</param>
/// <param name="Trouble">What went wrong after the file was saved, or null.</param>
public sealed record FileText(string Path, string Text, string Version, bool CanUndo, string? Trouble = null);

/// <summary>
/// Lists, reads and changes text files in the given areas. A path is the area, the folder and the path in it. SPT's
/// mods can write to most of these folders, so nothing goes through a link and special files are never opened.
/// </summary>
public sealed class FileEditor(ManagerPaths paths, IReadOnlyList<IEditableArea> areas)
{
    public const int MaxBytes = 1024 * 1024;

    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".json5", ".yaml", ".yml", ".ini", ".cfg", ".conf", ".toml", ".txt", ".xml",
    };

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Mark = [0xEF, 0xBB, 0xBF];

    private readonly Lock _lock = new();

    private sealed record Target(IEditableArea Area, string Path, string InFolder, string File);

    public IReadOnlyList<EditableGroup> List() => areas
        .SelectMany(area => area.Folders()
            .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .Select(folder => new EditableGroup(area.Key, folder.Name, Names(folder.Folder)
                .Where(name => IsEditable(area, name))
                .OrderBy(name => name.Count(c => c == '/')).ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => new EditableFile($"{area.Key}/{folder.Id}/{name}", name))
                .ToList())))
        .Where(group => group.Files.Count > 0)
        .ToList();

    public FileText Read(string path)
    {
        lock (_lock)
        {
            var target = Find(path);
            var content = ReadBytes(target);
            return Describe(target, content);
        }
    }

    public FileText Save(string path, string text, string version)
    {
        lock (_lock)
        {
            var target = Find(path);
            var before = ReadBytes(target);
            if (Hash(before) != version) throw new FileChangedException();
            var old = Decode(before);

            // Browsers only know \n. The file keeps the line ends it has.
            text = text.ReplaceLineEndings(old.Contains("\r\n") ? "\r\n" : "\n");
            // Some mods use their own kind of JSON, which is then "broken" from the start.
            if (FileSyntax.Mistake(target.File, text) is { } mistake && FileSyntax.Mistake(target.File, old) is null)
                throw new FileRefusedException(mistake + " Nothing was saved.");

            byte[] after;
            try
            {
                after = [.. before.AsSpan().StartsWith(Mark) ? Mark : [], .. Utf8.GetBytes(text)];
            }
            catch (EncoderFallbackException)
            {
                throw new FileRefusedException("The text has a character that cannot be saved.");
            }
            if (after.Length > MaxBytes) throw TooLarge();
            return after.AsSpan().SequenceEqual(before) ? Describe(target, before) : Replace(target, before, after);
        }
    }

    /// <summary>Puts back what was there before the last save. Doing it again takes that back.</summary>
    public FileText Undo(string path, string version)
    {
        lock (_lock)
        {
            var target = Find(path);
            var now = ReadBytes(target);
            if (Hash(now) != version) throw new FileChangedException();
            if (Previous(target, version) is not { } previous) throw new FileRefusedException("There is no earlier version of this file.");
            return Replace(target, now, previous);
        }
    }

    private FileText Replace(Target target, byte[] before, byte[] after)
    {
        // First, so that a file is never changed without a way back.
        Directory.CreateDirectory(paths.Edits);
        ConfigFiles.Replace(UndoFile(target), [.. Encoding.ASCII.GetBytes(Hash(after)), .. before]);
        ConfigFiles.Replace(target.File, after);
        try
        {
            target.Area.Changed(target.InFolder);
            return Describe(target, after);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Describe(target, after) with { Trouble = "The file was saved, but: " + e.Message };
        }
    }

    private FileText Describe(Target target, byte[] content)
    {
        var version = Hash(content);
        return new FileText(target.Path, Decode(content), version, Previous(target, version) is not null);
    }

    /// <summary>The content before the last save, if that save is what is in the file now.</summary>
    private byte[]? Previous(Target target, string version)
    {
        var file = UndoFile(target);
        if (!File.Exists(file)) return null;
        var saved = File.ReadAllBytes(file);
        return saved.AsSpan().StartsWith(Encoding.ASCII.GetBytes(version)) ? saved[version.Length..] : null;
    }

    private string UndoFile(Target target) => Path.Combine(paths.Edits, Hash(Encoding.UTF8.GetBytes(target.Path)));

    private Target Find(string path)
    {
        string[] parts;
        try
        {
            parts = ArchivePaths.Split(path);
        }
        catch (ModRefusedException)
        {
            throw NotFound();
        }
        if (parts.Length < 3) throw NotFound();
        var area = areas.FirstOrDefault(a => a.Key == parts[0]) ?? throw NotFound();
        var folder = area.Folders().FirstOrDefault(f => f.Id == parts[1]) ?? throw NotFound();
        var names = parts[2..];
        var inFolder = string.Join('/', names);
        if (!IsEditable(area, inFolder)) throw new FileRefusedException("This file cannot be edited here.");

        var file = Join(folder.Folder, names);
        if (IsLink(folder.Folder) || FirstLink(folder.Folder, names) >= 0 || IsSpecial(file) || !File.Exists(file)) throw NotFound();
        return new Target(area, string.Join('/', parts), inFolder, file);
    }

    private static byte[] ReadBytes(Target target)
    {
        // Not by its length first, as the file may be growing.
        using var stream = File.OpenRead(target.File);
        var buffer = new byte[MaxBytes + 1];
        var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return length > MaxBytes ? throw TooLarge() : buffer[..length];
    }

    private static string Decode(byte[] content)
    {
        try
        {
            var text = Utf8.GetString(content.AsSpan().StartsWith(Mark) ? content.AsSpan(Mark.Length) : content);
            if (!text.Contains('\0')) return text;
        }
        catch (DecoderFallbackException)
        {
        }
        throw new FileRefusedException("This is not a normal text file, so it cannot be edited here.");
    }

    // The ".deps.json" next to a DLL is made with it and is no setting.
    private static bool IsEditable(IEditableArea area, string name) =>
        Types.Contains(Path.GetExtension(name))
        && !name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
        && area.Allows(name);

    /// <summary>The files in a folder, with their paths in it. Links and special files are left out.</summary>
    private static IEnumerable<string> Names(string folder, string prefix = "")
    {
        if (IsLink(folder) || !Directory.Exists(folder)) yield break;
        foreach (var entry in Directory.GetFileSystemEntries(folder))
        {
            var name = Path.GetFileName(entry);
            if (IsLink(entry) || name.Contains('\\')) continue;
            if (Directory.Exists(entry))
                foreach (var inside in Names(entry, prefix + name + "/")) yield return inside;
            else if (!IsSpecial(entry)) yield return prefix + name;
        }
    }

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static FileRefusedException NotFound() => new("This file does not exist any more. Load the page again.");

    private static FileRefusedException TooLarge() => new("Files over 1 MB cannot be edited here.");
}
