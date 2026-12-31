using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Core.GitHub;

/// <summary>What GitHub says about updates. The error is about the mods that are not in the report.</summary>
/// <param name="Unreachable">Whether it is worth asking again soon.</param>
public sealed record GitHubNews(UpdateReport Report, string? Error, bool Unreachable);

/// <summary>Finds newer releases of the mods that came from GitHub, and plans updating to them.</summary>
public sealed partial class GitHubUpdates(IGitHub github, IModStore store)
{
    // Files that turned out not to be an update. After a restart of the manager they are offered once more.
    private readonly ConcurrentDictionary<(int ModId, string Link), string> _refused = new();

    /// <summary>Changes when an update turned out not to be one.</summary>
    public int Refusals => _refused.Count;

    /// <summary>Stops offering this file as an update of this mod.</summary>
    public void Refuse(int modId, GitHubSource source, string reason) => _refused[(modId, source.Link)] = reason;

    /// <summary>Never fails because of GitHub.</summary>
    public async Task<GitHubNews> FindAsync(IReadOnlyList<InstalledMod> installed, CancellationToken ct)
    {
        var updates = new Dictionary<int, ForgeVersion>();
        var blocked = new Dictionary<int, string>();
        var errors = new List<string>();
        var unreachable = false;
        foreach (var mod in installed)
        {
            if (mod.Source is not { } source) continue;
            try
            {
                var release = await github.GetReleaseAsync(source.Owner, source.Repo, null, ct);
                if (!IsNewer(source, release)) continue;
                var (next, file, problem) = Next(mod.ModId, source, release);
                if (file is not null) updates[mod.ModId] = VersionOf(next, file);
                else blocked[mod.ModId] = problem;
            }
            catch (NoReleaseException)
            {
                // It was installed from a pre-release, and there is nothing else yet.
            }
            catch (ModRefusedException e)
            {
                errors.Add($"{mod.Name}: {e.Message}");
            }
            catch (GitHubUnavailableException e)
            {
                // The others would only have to wait for the same answer.
                errors.Add(e.Message);
                unreachable = true;
                break;
            }
        }
        return new GitHubNews(new UpdateReport(updates, blocked, new HashSet<int>()),
            errors.Count == 0 ? null : string.Join(' ', errors), unreachable);
    }

    /// <summary>Those of these mods that came from GitHub.</summary>
    public IReadOnlyList<int> Among(IReadOnlyList<int> modIds) =>
        store.Load().Where(m => m.Source is not null && modIds.Contains(m.ModId)).Select(m => m.ModId).ToList();

    /// <summary>
    /// Updates to the newest releases, which are downloaded when the plan is carried out. Mods that cannot be updated
    /// are left out with a warning.
    /// </summary>
    public async Task<ChangePlan> PlanAsync(IReadOnlyList<int> modIds, CancellationToken ct)
    {
        var changes = new List<ModChange>();
        var leftOut = new List<string>();
        var warnings = new List<string>();
        foreach (var mod in store.Load().Where(m => modIds.Contains(m.ModId)))
        {
            if (mod.Source is not { } source) continue;
            try
            {
                var release = await github.GetReleaseAsync(source.Owner, source.Repo, null, ct);
                var (next, file, problem) = Next(mod.ModId, source, release);
                if (!IsNewer(source, release)) leftOut.Add($"{mod.Name} is already up to date.");
                else if (file is null) leftOut.Add($"{mod.Name} is not updated: {problem}");
                else
                {
                    changes.Add(new ModChange(ChangeKind.Update, mod.ModId, mod.Guid, mod.Name, VersionOf(next, file), mod.DependsOn,
                        Source: next));
                    warnings.Add($"{mod.Name} is from GitHub. The manager cannot tell whether its new version works with this SPT version and Fika.");
                }
            }
            catch (ModRefusedException e)
            {
                leftOut.Add($"{mod.Name} is not updated: {e.Message}");
            }
            catch (GitHubUnavailableException e) when (changes.Count > 0)
            {
                leftOut.Add($"{mod.Name} is not updated: {e.Message}");
            }
        }
        if (changes.Count == 0) throw new ModRefusedException(leftOut.Count == 0 ? "There is nothing to update." : string.Join(' ', leftOut));
        return new ChangePlan(Guid.NewGuid(), changes, [.. leftOut, .. warnings]);
    }

    /// <summary>Whether a release is newer. If the tags are not version numbers, its day decides.</summary>
    public static bool IsNewer(GitHubSource installed, GitHubRelease newest)
    {
        if (installed.Tag == newest.Tag) return false;
        var (a, b) = (Version(installed.Tag), Version(newest.Tag));
        return char.IsAsciiDigit(a[0]) && char.IsAsciiDigit(b[0])
            ? ModVersionOrder.Instance.Compare(b, a) > 0 : newest.Published > installed.Published;

        static string Version(string tag) => new GitHubSource("", "", tag, "").Version is { Length: > 0 } version ? version : " ";
    }

    /// <summary>
    /// The file that follows this one in a newer release: the same name apart from versions, or the only one. Null if
    /// that is not clear, because another file may hold another mod.
    /// </summary>
    public static GitHubFile? Choose(string previous, IReadOnlyList<GitHubFile> archives)
    {
        if (archives.Count == 1) return archives[0];
        if (archives.FirstOrDefault(f => f.Name == previous) is { } same) return same;
        var alike = archives.Where(f => WithoutVersions(f.Name) == WithoutVersions(previous)).ToList();
        return alike.Count == 1 ? alike[0] : null;
    }

    private static ForgeVersion VersionOf(GitHubSource source, GitHubFile file) =>
        new(0, source.Version, source.Link, file.Size, "unknown");

    // The file is null if there is a problem.
    private (GitHubSource Next, GitHubFile? File, string Problem) Next(int modId, GitHubSource source, GitHubRelease release)
    {
        var next = source with { Tag = release.Tag, Published = release.Published };
        if (Choose(source.File, release.Archives) is not { } file)
            return (next, null, $"it is not clear which file of release {next.Version} to use. Paste the link of the right one.");
        next = next with { File = file.Name };
        return _refused.TryGetValue((modId, next.Link), out var reason) ? (next, null, reason) : (next, file, "");
    }

    private static string WithoutVersions(string name) => Numbers().Replace(name.ToLowerInvariant(), "#");

    [GeneratedRegex(@"v?[0-9]+(\.[0-9]+)*")]
    private static partial Regex Numbers();
}
