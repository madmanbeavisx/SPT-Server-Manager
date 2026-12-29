using Manager.Core.Mods;

namespace Manager.Core.Server;

/// <summary>
/// The manager's own server mod, which has SPT save all profiles when it closes. By itself SPT only does that once a
/// minute. It is put in place before every start, because an undo or the user may have taken it away.
/// </summary>
/// <param name="source">The folder with the mod's files, which come with the manager.</param>
public sealed class SaveMod(string source, ManagerPaths paths, Action<string> log) : IServerSettings
{
    /// <summary>Its folder in user/mods.</summary>
    public const string Folder = "spt-server-manager";

    public void Apply()
    {
        try
        {
            PutInPlace();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"The mod that saves profiles when SPT closes could not be put in place, so a stop can lose the last minute of progress: {e.Message}");
        }
    }

    private void PutInPlace()
    {
        var files = Directory.GetFiles(source).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);
        if (LinkSafeFiles.IsLink(paths.UserMods)) throw new IOException("user/mods is a link.");
        var target = Path.Combine(paths.UserMods, Folder);
        if (IsThere(target, files)) return;

        LinkSafeFiles.Delete(target);
        Directory.CreateDirectory(target);
        foreach (var (name, content) in files) ConfigFiles.Replace(Path.Combine(target, name), content);
    }

    private static bool IsThere(string target, Dictionary<string, byte[]> files)
    {
        if (LinkSafeFiles.IsLink(target) || !Directory.Exists(target)) return false;
        var there = Directory.GetFileSystemEntries(target);
        return there.Length == files.Count && there.All(path =>
            files.TryGetValue(Path.GetFileName(path), out var content)
            && !LinkSafeFiles.IsLink(path) && !LinkSafeFiles.IsSpecial(path) && File.Exists(path)
            && new FileInfo(path).Length == content.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(content));
    }

    public void Capture() { }
}
