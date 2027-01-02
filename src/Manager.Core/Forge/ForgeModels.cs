namespace Manager.Core.Forge;

/// <summary>One release of a mod on the Forge.</summary>
public record ForgeVersion(int Id, string Version, string Link, long? Size, string FikaCompatibility);

/// <summary>
/// A mod on the Forge. A null Version from a search means "not known from the search", because a search only
/// holds recent releases; ask GetModAsync. From GetModAsync it means no release fits.
/// </summary>
public record ForgeMod(int Id, string Guid, string Name, string Teaser, string Url, ForgeVersion? Version);

/// <summary>A mod another mod needs. Version is null when no release fits.</summary>
public record ForgeDependency(int ModId, string Name, ForgeVersion? Version, bool Conflict, IReadOnlyList<ForgeDependency> Children);

/// <summary>What the Forge says about installed mods, keyed by mod ID. Blocked holds the reason to show.</summary>
public record UpdateReport(
    IReadOnlyDictionary<int, ForgeVersion> Updates,
    IReadOnlyDictionary<int, string> Blocked,
    IReadOnlySet<int> Incompatible)
{
    public static UpdateReport Empty { get; } = new(new Dictionary<int, ForgeVersion>(), new Dictionary<int, string>(), new HashSet<int>());

    /// <summary>Joins it with a report about other mods.</summary>
    public UpdateReport And(UpdateReport other) => new(
        Updates.Concat(other.Updates).ToDictionary(), Blocked.Concat(other.Blocked).ToDictionary(), Incompatible.Union(other.Incompatible).ToHashSet());
}

/// <summary>What the author wrote about a release, as HTML or as Markdown.</summary>
public record ReleaseNotes(string Version, string Text, bool IsMarkdown = false);

/// <summary>A released version of SPT, with the page that says what is new.</summary>
public record SptRelease(string Version, string Url);

/// <summary>The Forge gave no usable answer. The message is shown to the user.</summary>
public class ForgeUnavailableException(string message) : Exception(message);
