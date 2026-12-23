using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Manager.Core.Mods;

namespace Manager.Core.Server;

internal enum FileState { Missing, NotAFile, Broken, Read }

/// <summary>
/// Reading and writing JSON files in SPT's configs folder, which SPT's mods can write to: nothing is read or
/// written through a link, and special files are never opened.
/// </summary>
internal static class ConfigFiles
{
    private static readonly JsonDocumentOptions Lenient = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
    };

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Whether anything at all has this name, including a link that leads nowhere.</summary>
    public static bool Exists(string path) => LinkSafeFiles.IsLink(path) || Path.Exists(path);

    public static FileState Read(string path, out JsonNode? json)
    {
        json = null;
        if (LinkSafeFiles.IsLink(path) || LinkSafeFiles.IsSpecial(path) || Directory.Exists(path))
            return FileState.NotAFile;
        if (!File.Exists(path)) return FileState.Missing;
        try
        {
            using var stream = File.OpenRead(path);
            json = JsonNode.Parse(stream, documentOptions: Lenient);
            return FileState.Read;
        }
        catch (JsonException)
        {
            return FileState.Broken;
        }
    }

    public static void Write(string path, JsonNode? json) =>
        Replace(path, System.Text.Encoding.UTF8.GetBytes(json?.ToJsonString(Indented) ?? "null"));

    /// <summary>
    /// Writes a new file next to <paramref name="path"/> and renames it into place, so that a link there is
    /// replaced and not followed, and a cut-off write leaves the old file. A folder of that name is kept under
    /// another one.
    /// </summary>
    public static void Replace(string path, byte[] content, UnixFileMode? mode = null)
    {
        // A name nobody can guess, opened only if nothing has it yet.
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetRandomFileName()}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (mode is not null && !OperatingSystem.IsWindows()) options.UnixCreateMode = mode;
        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            if (Directory.Exists(path) && !LinkSafeFiles.IsLink(path))
                Directory.Move(path, $"{path}.aside-{Path.GetRandomFileName()}");
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
