using System.Text.RegularExpressions;
using Manager.Core.Archives;

namespace Manager.Core.GitHub;

/// <summary>What a pasted link points at. Without a tag it is the newest release, without a file any of its archives.</summary>
public sealed partial record GitHubLink(string Owner, string Repo, string? Tag, string? File)
{
    private const string Unknown = "Paste the link to a mod on GitHub, such as https://github.com/name/mod.";

    /// <summary>Refuses what cannot be used with a <see cref="ModRefusedException"/>.</summary>
    public static GitHubLink Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var address)
            || address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp
            || address.Host is not ("github.com" or "www.github.com") || !address.IsDefaultPort || address.UserInfo.Length > 0)
            throw new ModRefusedException(Unknown);

        var parts = address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (parts.Length < 2) throw new ModRefusedException(Unknown);
        var (owner, repo) = (parts[0], parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1]);
        if (!Name().IsMatch(owner) || !Name().IsMatch(repo) || IsDots(owner) || IsDots(repo)) throw new ModRefusedException(Unknown);

        return parts[2..] switch
        {
            ["archive" or "zipball" or "tarball", ..] =>
                throw new ModRefusedException("This is GitHub's \"Source code\" file, which is not a finished mod. Use the link of the repository or of a file in a release."),
            ["releases", "tag", _, ..] => new GitHubLink(owner, repo, TagOf(parts[4..]), null),
            ["releases", "latest", "download", var file] => new GitHubLink(owner, repo, null, Archive(file)),
            ["releases", "download", _, .., var file] => new GitHubLink(owner, repo, TagOf(parts[4..^1]), Archive(file)),
            _ => new GitHubLink(owner, repo, null, null),
        };
    }

    public static bool IsArchive(string file) =>
        file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);

    private static string Archive(string file) =>
        IsArchive(file) ? file : throw new ModRefusedException("The manager can only install a zip or 7z file.");

    // A tag may have slashes.
    private static string TagOf(string[] parts)
    {
        var tag = string.Join('/', parts);
        return tag.Length > 0 && !tag.Split('/').Any(IsDots) ? tag : throw new ModRefusedException(Unknown);
    }

    // These would lead to another address.
    private static bool IsDots(string part) => part is "." or "..";

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\z")]
    private static partial Regex Name();
}
