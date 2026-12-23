using System.Text.Json;
using Manager.Core.Archives;
using Manager.Core.Server;

namespace Manager.Core.Packs;

/// <summary>
/// Remembers every file that was ever in a player pack (Repository), so that players can be told what to delete.
/// Paths are compared without case, because players use Windows.
/// </summary>
internal sealed class ShippedFiles(string file)
{
    /// <summary>The remembered files. A list that cannot be read is set aside, and an empty one is used.</summary>
    public IReadOnlyList<string> Load()
    {
        if (!ConfigFiles.Exists(file)) return [];
        try
        {
            var paths = JsonSerializer.Deserialize<List<string>>(File.ReadAllBytes(file));
            if (paths is not null && paths.All(IsClientFile)) return paths;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        File.Move(file, $"{file}.broken-{Path.GetRandomFileName()}");
        return [];
    }

    public void Save(IReadOnlyList<string> paths) =>
        ConfigFiles.Replace(file, JsonSerializer.SerializeToUtf8Bytes(paths));

    // Players delete what is listed, so nothing but the manager's own kind of path may get in.
    private static bool IsClientFile(string? path)
    {
        try
        {
            return path is not null && ArchivePaths.Split(path) is ["BepInEx", _, ..];
        }
        catch (ModRefusedException)
        {
            return false;
        }
    }
}
