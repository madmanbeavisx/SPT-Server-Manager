using System.Text.RegularExpressions;
using Manager.Core.Mods;

namespace Manager.Core.Players;

/// <summary>Finds SPT's profiles. They are only ever read.</summary>
public static partial class ProfileFiles
{
    /// <summary>What the sign-in names of the profiles begin with that Fika makes for headless clients.</summary>
    public const string HeadlessPrefix = "headless_";

    public static IReadOnlyList<(string Id, string File)> In(ManagerPaths paths) =>
        LinkSafeFiles.IsLink(paths.Profiles) || !Directory.Exists(paths.Profiles) ? []
            : Directory.GetFiles(paths.Profiles)
                .Where(file => ProfileFile().IsMatch(Path.GetFileName(file)))
                .Select(file => (Path.GetFileNameWithoutExtension(file).ToLowerInvariant(), file)).ToList();

    /// <summary>Opens one without being in SPT's way, or returns null for what is no normal file.</summary>
    public static FileStream? Open(string file) => LinkSafeFiles.IsLink(file) || LinkSafeFiles.IsSpecial(file) ? null
        : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    [GeneratedRegex(@"^[0-9a-fA-F]{24}\.json\z")]
    private static partial Regex ProfileFile();
}
