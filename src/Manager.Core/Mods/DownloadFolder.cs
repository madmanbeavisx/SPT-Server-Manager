using System.Text.RegularExpressions;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Mods;

/// <summary>The names of kept downloads, and the clearing of what is no longer needed of them.</summary>
public partial class DownloadFolder(ManagerPaths paths, Action<string> log)
{
    /// <summary>The end of a name while the download runs.</summary>
    internal const string Part = ".part";

    internal static string NameOf(int modId, int versionId) => $"{modId}-{versionId}";

    /// <summary>
    /// Deletes half downloads, downloads of versions that are not installed, and whatever was being unpacked when
    /// the manager was killed. Call only while no change runs. Never fails: what cannot be deleted stays.
    /// </summary>
    public void Clear(IReadOnlyList<InstalledMod> installed)
    {
        var needed = installed.Select(m => NameOf(m.ModId, m.VersionId)).ToHashSet(StringComparer.Ordinal);
        Clear(paths.Staging, _ => true);
        Clear(paths.Downloads, name => OwnName().IsMatch(name) && !needed.Contains(name));
    }

    private void Clear(string folder, Func<string, bool> unneeded) => Try(folder, () =>
    {
        if (IsLink(folder) || !Directory.Exists(folder)) return;
        foreach (var entry in Directory.GetFileSystemEntries(folder).Where(e => unneeded(Path.GetFileName(e))))
            Try(entry, () => Delete(entry));
    });

    private void Try(string path, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            log($"{path} could not be cleared: {e.Message}");
        }
    }

    // Anything else was put there by somebody else.
    [GeneratedRegex(@"^[0-9]+-[0-9]+(\.part)?\z")]
    private static partial Regex OwnName();
}
