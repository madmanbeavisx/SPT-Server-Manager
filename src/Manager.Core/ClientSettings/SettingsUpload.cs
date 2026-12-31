using Manager.Core.Archives;
using Manager.Core.Files;
using Manager.Core.Mods;

namespace Manager.Core.ClientSettings;

/// <summary>A file from an upload, with the path it is kept under.</summary>
public sealed record UploadedSettings(string Path, string Text);

/// <summary>Reads uploaded settings: one file, or an archive with files in BepInEx. Nothing of an upload is kept here.</summary>
public sealed class SettingsUpload(ManagerPaths paths)
{
    public const long MaxBytes = 32 * 1024 * 1024;
    public const string TooLarge = "The file is over 32 MB.";
    public const int MostFiles = 200;

    private static readonly ModArchive Archive = new(
        [new ZipArchiveReader(MostFiles * (long)EditableText.MaxBytes), new SevenZipArchiveReader(MostFiles * (long)EditableText.MaxBytes)]);

    /// <param name="folder">Where a single file belongs. Of no meaning for archives.</param>
    public IReadOnlyList<UploadedSettings> Read(string file, string name, string folder) =>
        Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".7z"
            ? ReadArchive(file)
            : [new(CheckName(name, folder), ReadText(file, name))];

    private static string CheckName(string name, string folder) => name.AsSpan().ContainsAny('/', '\\')
        ? throw new FileRefusedException("This file has an unsafe name.") : UploadRules.Check($"{folder}/{name}");

    private List<UploadedSettings> ReadArchive(string file)
    {
        var layout = Archive.Inspect(file);
        if (layout.Server.Count > 0) throw new FileRefusedException("This archive has a server mod in it. Install mods on the Mods tab.");
        if (layout.Client.Count > MostFiles) throw new FileRefusedException($"This archive has over {MostFiles} files.");
        var files = layout.Client.Values.Select(path => (From: path, To: UploadRules.Check(path)))
            .OrderBy(path => path.To, StringComparer.OrdinalIgnoreCase).ToList();

        var unpacked = Path.Combine(paths.ClientSettings, "incoming");
        try
        {
            LinkSafeFiles.Delete(unpacked);
            Archive.Extract(file, layout, Path.Combine(unpacked, "server"), unpacked);
            return files.Select(path => new UploadedSettings(path.To, ReadText(Path.Combine(unpacked, path.From), path.To))).ToList();
        }
        finally
        {
            LinkSafeFiles.Delete(unpacked);
        }
    }

    private static string ReadText(string file, string name)
    {
        if (new FileInfo(file).Length > EditableText.MaxBytes) throw new FileRefusedException($"{Path.GetFileName(name)} is over 1 MB.");
        try
        {
            return EditableText.Decode(File.ReadAllBytes(file));
        }
        catch (FileRefusedException)
        {
            throw new FileRefusedException($"{Path.GetFileName(name)} is not a normal text file.");
        }
    }
}
