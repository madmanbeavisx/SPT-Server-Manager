using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.GitHub;

namespace Manager.Core.Mods;

/// <summary>
/// Answers for Fika's two mods from Fika's own releases on GitHub, and leaves every other mod to the Forge (Decorator).
/// So SPT can be set up, started and kept up to date while the Forge is away. The newest SPT comes from GitHub, too.
/// </summary>
public sealed partial class FikaFromGitHub(IForgeClient forge, IGitHub github, string downloads) : IForgeClient
{
    private sealed record Part(string Guid, string Name, string Repo, string File);

    private const string Owner = "project-fika", SptOwner = "SP-Tushonka", SptRepo = "build";

    /// <summary>Where people can read about one of Fika's mods.</summary>
    public static string PageOf(int modId) => $"https://github.com/{Owner}/{Of(modId).Repo}";

    // The file names only matter if a release gets a second archive.
    private static Part Of(int modId) => modId == FikaMods.Server
        ? new Part("Fika", "Project Fika - Server", "Fika-Server-CSharp", "Fika.Server.Release.3.0.0.zip")
        : new Part("com.fika.core", "Project Fika", "Fika-Plugin", "Fika.Release.3.0.0.zip");

    public async Task<ForgeMod> GetModAsync(int modId, string sptVersion, string? version, CancellationToken ct)
    {
        if (!FikaMods.Contains(modId)) return await forge.GetModAsync(modId, sptVersion, version, ct);
        var part = Of(modId);
        var found = await AskAsync(async () =>
        {
            var game = await GameOfAsync(sptVersion, ct);
            if (version is not null)
                // Named, so it is only refused if it is known to be for another game version.
                return await ReleaseAsync(part, version, ct) is { } named && (game is null || GameOf(named) is not { } its || its == game) ? named : null;
            return game is null ? null : (await github.GetReleasesAsync(Owner, part.Repo, ct))
                .Where(r => GameOf(r) == game && FileOf(part, r) is not null).MaxBy(r => VersionOf(r), ModVersionOrder.Instance);
        });
        return new ForgeMod(modId, part.Guid, part.Name, "", PageOf(modId),
            found is not null && FileOf(part, found) is { } file ? ToVersion(part, found, file) : null);
    }

    public async Task<UpdateReport> GetUpdatesAsync(IReadOnlyDictionary<int, string> installed, string sptVersion, CancellationToken ct)
    {
        var others = WithoutFika(installed);
        var report = others.Count == 0 ? UpdateReport.Empty : await forge.GetUpdatesAsync(others, sptVersion, ct);
        var updates = new Dictionary<int, ForgeVersion>(report.Updates);
        foreach (var (id, version) in installed.Where(m => FikaMods.Contains(m.Key)))
            if ((await GetModAsync(id, sptVersion, null, ct)).Version is { } newest && ModVersionOrder.Instance.Compare(newest.Version, version) > 0)
                updates[id] = newest;
        return report with { Updates = updates };
    }

    public async Task<IReadOnlyList<ReleaseNotes>> GetNotesAsync(int modId, CancellationToken ct) =>
        FikaMods.Contains(modId)
            ? (await AskAsync(() => github.GetReleasesAsync(Owner, Of(modId).Repo, ct)))
                .Select(r => new ReleaseNotes(VersionOf(r), r.Notes ?? "", IsMarkdown: true)).ToList()
            : await forge.GetNotesAsync(modId, ct);

    public async Task<string> DownloadAsync(int modId, ForgeVersion version, CancellationToken ct)
    {
        if (!FikaMods.Contains(modId)) return await forge.DownloadAsync(modId, version, ct);
        var kept = Path.Combine(downloads, DownloadFolder.NameOf(modId, version.Id));
        if (File.Exists(kept)) return kept;

        var part = Of(modId);
        var file = await AskAsync(async () =>
            await ReleaseAsync(part, version.Version, ct) is { } release && FileOf(part, release) is { } archive
                ? await github.DownloadAsync(SourceOf(part, release, archive), ct)
                : throw new ModRefusedException($"Fika's release {version.Version} is not on GitHub any more."));
        Directory.CreateDirectory(downloads);
        File.Move(file, kept, overwrite: true);
        return kept;
    }

    // Fika's two mods need each other and nothing else, and always change together.
    public Task<IReadOnlyList<ForgeDependency>> GetDependenciesAsync(int modId, string version, string sptVersion, CancellationToken ct) =>
        FikaMods.Contains(modId) ? Task.FromResult<IReadOnlyList<ForgeDependency>>([]) : forge.GetDependenciesAsync(modId, version, sptVersion, ct);

    public Task<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>> GetDependenciesAsync(
        IReadOnlyDictionary<int, string> mods, string sptVersion, CancellationToken ct) =>
        forge.GetDependenciesAsync(WithoutFika(mods), sptVersion, ct);

    public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetAcceptedAsync(int modId, string version, CancellationToken ct) =>
        FikaMods.Contains(modId)
            ? Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<string>>>(new Dictionary<int, IReadOnlyList<string>>())
            : forge.GetAcceptedAsync(modId, version, ct);

    public Task<IReadOnlyList<ForgeMod>> SearchAsync(string text, string sptVersion, CancellationToken ct) => forge.SearchAsync(text, sptVersion, ct);
    public Task<IReadOnlyList<string>> GetFilesAsync(int modId, int versionId, CancellationToken ct) => forge.GetFilesAsync(modId, versionId, ct);
    public void Refresh() => forge.Refresh();

    public async Task<SptRelease?> GetNewestSptAsync(CancellationToken ct) =>
        (await AskAsync(() => github.GetReleasesAsync(SptOwner, SptRepo, ct)))
            .Where(r => FullVersion().IsMatch(r.Tag) && r.Archives.Any(f => SptDownload().IsMatch(f.Name)))
            .MaxBy(r => r.Tag, ModVersionOrder.Instance) is { } newest
            ? new SptRelease(newest.Tag, $"https://github.com/{SptOwner}/{SptRepo}/releases/tag/{newest.Tag}") : null;

    private static Dictionary<int, string> WithoutFika(IReadOnlyDictionary<int, string> mods) =>
        mods.Where(m => !FikaMods.Contains(m.Key)).ToDictionary();

    // Callers know one kind of trouble.
    private static async Task<T> AskAsync<T>(Func<Task<T>> ask)
    {
        try
        {
            return await ask();
        }
        catch (GitHubUnavailableException e)
        {
            throw new ForgeUnavailableException(e.Message);
        }
    }

    private async Task<GitHubRelease?> ReleaseAsync(Part part, string version, CancellationToken ct)
    {
        try
        {
            return await github.GetReleaseAsync(Owner, part.Repo, "v" + version.Trim().TrimStart('v', 'V'), ct);
        }
        catch (ModRefusedException)
        {
            return null;
        }
    }

    /// <summary>The build of the game that an SPT is for. Its download is named after it: SPT-5.0.1-48982-e29211c.7z.</summary>
    private async Task<string?> GameOfAsync(string spt, CancellationToken ct)
    {
        try
        {
            var release = await github.GetReleaseAsync(SptOwner, SptRepo, spt, ct);
            return release.Archives.Select(f => SptDownload().Match(f.Name)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        }
        catch (ModRefusedException)
        {
            return null;
        }
    }

    // The notes say "Compatible with EFT 1.3.5.48982".
    private static string? GameOf(GitHubRelease fika) =>
        GameVersion().Match(fika.Notes ?? "") is { Success: true } match ? match.Groups[1].Value : null;

    private static GitHubFile? FileOf(Part part, GitHubRelease release) => GitHubUpdates.Choose(part.File, release.Archives);

    private static GitHubSource SourceOf(Part part, GitHubRelease release, GitHubFile file) =>
        new(Owner, part.Repo, release.Tag, file.Name, release.Published);

    private static string VersionOf(GitHubRelease release) => new GitHubSource("", "", release.Tag, "").Version;

    private static ForgeVersion ToVersion(Part part, GitHubRelease release, GitHubFile file) =>
        new(IdOf(VersionOf(release)), VersionOf(release), SourceOf(part, release, file).Link, file.Size, "compatible");

    // Kept downloads are named after a number, which GitHub does not have for a version.
    private static int IdOf(string version) => BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(version))) & int.MaxValue;

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+\z")]
    private static partial Regex FullVersion();

    [GeneratedRegex(@"^SPT-[0-9.]+-([0-9]+)-")]
    private static partial Regex SptDownload();

    [GeneratedRegex(@"\bEFT\s+(?:[0-9]+\.)+([0-9]+)\b")]
    private static partial Regex GameVersion();
}
