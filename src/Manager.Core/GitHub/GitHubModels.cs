using System.Text.Json.Serialization;
using Manager.Core.Archives;

namespace Manager.Core.GitHub;

/// <summary>Where a mod came from: one file of one release.</summary>
public sealed record GitHubSource(string Owner, string Repo, string Tag, string File, DateTimeOffset? Published = null)
{
    /// <summary>The tag as people read it: "v1.0" is 1.0.</summary>
    [JsonIgnore]
    public string Version => Tag is ['v' or 'V', >= '0' and <= '9', ..] ? Tag[1..] : Tag;

    /// <summary>The repository's page.</summary>
    [JsonIgnore]
    public string Page => $"https://github.com/{Owner}/{Repo}";

    /// <summary>The file's own link.</summary>
    [JsonIgnore]
    public string Link => $"{Page}/releases/download/{Uri.EscapeDataString(Tag)}/{Uri.EscapeDataString(File)}";
}

/// <summary>A file of a release. GitHub has no checksum for old ones.</summary>
public sealed record GitHubFile(string Name, long Size, string? Sha256);

/// <summary>A release with those of its files that can hold a mod.</summary>
public sealed record GitHubRelease(string Tag, IReadOnlyList<GitHubFile> Archives, DateTimeOffset? Published = null, string? Notes = null);

/// <summary>The repository has no full release, or cannot be seen.</summary>
public sealed class NoReleaseException(string message) : ModRefusedException(message);

/// <summary>GitHub gave no usable answer. The message is shown to the user.</summary>
public sealed class GitHubUnavailableException(string message) : Exception(message);

/// <summary>GitHub's public releases.</summary>
public interface IGitHub
{
    /// <summary>The release with this tag, or the newest full one if it is null.</summary>
    /// <param name="askNow">For a user who waits for it: a kept answer must be new, unless GitHub gives none now.</param>
    Task<GitHubRelease> GetReleaseAsync(string owner, string repo, string? tag, CancellationToken ct, bool askNow = false);

    /// <summary>The last full releases.</summary>
    Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(string owner, string repo, CancellationToken ct);

    /// <summary>Returns the file, which the caller must delete. Nothing is kept if this fails.</summary>
    Task<string> DownloadAsync(GitHubSource source, CancellationToken ct);

    /// <summary>Forgets answers that are over a minute old.</summary>
    void Refresh();
}
