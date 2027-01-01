using System.Diagnostics;
using Manager.Core.Mods;

namespace Manager.Core.Headless;

/// <summary>
/// The folder that one client runs from. The game's data is there as links to the shared copy, and everything that SPT
/// or the client may write to is the client's own.
/// </summary>
public sealed class ClientFolder(GameCopy copy, Guid id)
{
    /// <summary>What a new game copy leaves alone: the client's settings and what it keeps about itself.</summary>
    private static readonly string[] Kept = ["BepInEx/config", "SPT_Runtime"];

    public string Folder { get; } = Path.Combine(copy.Clients, id.ToString("N"));

    /// <summary>What the folder is made from, besides the links.</summary>
    internal string Base => copy.Base;

    private string BuiltFile => Path.Combine(Folder, "built.txt");

    /// <summary>Makes the folder from the shared copy, unless it is from that one already.</summary>
    public void Build()
    {
        var stamp = copy.Stamp?.ToString() ?? throw new HeadlessRefusedException("There is no finished copy of the game yet.");
        if (File.Exists(BuiltFile) && File.ReadAllText(BuiltFile) == stamp) return;

        Clear();
        Install.Folders.Copy(copy.Base, Folder); // With the client's own il2cpp_data, which SPT patches together with the program.
        var data = Path.Combine(Folder, GameSource.Data);
        foreach (var folder in Directory.EnumerateDirectories(copy.Data)) SharedLinks.Folder(Path.Combine(data, Path.GetFileName(folder)), folder);
        foreach (var file in Directory.EnumerateFiles(copy.Data)) SharedLinks.File(Path.Combine(data, Path.GetFileName(file)), file);
        File.WriteAllText(BuiltFile, stamp); // Last, so that half a folder is made again.
    }

    /// <summary>
    /// Removes the client's folder. Links are removed as links, so the shared copy stays. Windows holds the files of a
    /// program for a moment after its end, so this tries again for a while.
    /// </summary>
    public async Task DeleteAsync(TimeSpan? patience = null)
    {
        for (var tried = Stopwatch.StartNew(); ; await Task.Delay(250))
            try
            {
                File.Delete(BuiltFile); // First, so that half a folder is made again.
                LinkSafeFiles.Delete(Folder);
                return;
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(Folder))
            {
                return; // There is none.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (tried.Elapsed >= (patience ?? TimeSpan.FromSeconds(15)))
                    throw new HeadlessRefusedException($"The folder of the headless client could not be deleted: {e.Message} Try again in a moment.");
            }
    }

    private void Clear()
    {
        if (!Directory.Exists(Folder)) return;
        File.Delete(BuiltFile);
        Clear(Folder, "");
    }

    private static void Clear(string folder, string path)
    {
        foreach (var entry in Directory.GetFileSystemEntries(folder))
        {
            var name = path + Path.GetFileName(entry);
            if (Kept.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (!LinkSafeFiles.IsLink(entry) && Kept.Any(kept => kept.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase))) Clear(entry, name + "/");
            else LinkSafeFiles.Delete(entry);
        }
    }
}
