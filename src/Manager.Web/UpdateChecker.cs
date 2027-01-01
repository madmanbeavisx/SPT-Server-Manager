using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>What is known about updates. Error says why that may be nothing or old.</summary>
/// <param name="Checked">When the Forge last answered, or GitHub if no mod is from the Forge.</param>
/// <param name="Unmet">What installed mods lack, or null if that is not known.</param>
internal sealed record UpdateNews(
    UpdateReport? Report, string? Error, DateTimeOffset? Checked = null, IReadOnlyDictionary<int, UnmetNeed>? Unmet = null);

internal interface IUpdateChecker
{
    /// <summary>Checks if it is time to, but does not wait long for the Forge.</summary>
    Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed);

    /// <summary>Asks the Forge again now, and waits until it has answered or was given up. For a user who asks for it.</summary>
    Task CheckNowAsync(IReadOnlyList<InstalledMod> installed);
}

/// <summary>
/// Asks the Forge and GitHub for updates in the background and keeps the answers (Cache-aside). They belong to one list
/// of mods and versions, so a mod change leads to a new check. Neither waits for the other or hides its answer.
/// </summary>
internal sealed class UpdateChecker(
    IForgeClient forge, IGitHub github, GitHubUpdates githubUpdates, ManagerSettings settings, TimeProvider time, UserText text,
    IHostApplicationLifetime lifetime, DependencyCheck dependencies, ILogger<UpdateChecker> log) : IUpdateChecker
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly Lock _lock = new();
    private Entry _entry = new("");

    public async Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed)
    {
        if (!CanBeChecked(installed)) return new UpdateNews(null, null);

        var (entry, check) = Begin(installed, now: false);
        try
        {
            await check.WaitAsync(Patience, time);
        }
        catch (TimeoutException)
        {
            // It goes on, and its answer is there the next time.
        }

        lock (_lock)
            return entry is { Report: null, Error: null }
                ? new UpdateNews(null, "Still checking for updates. Reload the page in a moment.")
                : new UpdateNews(entry.Report, entry.Error, entry.Checked, entry.Unmet);
    }

    public async Task CheckNowAsync(IReadOnlyList<InstalledMod> installed)
    {
        forge.Refresh();
        github.Refresh();
        if (CanBeChecked(installed)) await Begin(installed, now: true).Check;
    }

    private static bool CanBeChecked(IReadOnlyList<InstalledMod> installed) =>
        installed.Any(m => m.Source is not null || !UploadedMods.Contains(m.ModId));

    // Starts a check if it is time to, or now. One that already runs is not started again.
    private (Entry Entry, Task Check) Begin(IReadOnlyList<InstalledMod> installed, bool now)
    {
        var key = string.Join(',', installed.OrderBy(m => m.ModId).Select(m => $"{m.ModId}:{m.Version}:{m.Source}")) + "#" + githubUpdates.Refusals;
        lock (_lock)
        {
            if (_entry.Key != key) _entry = new Entry(key);
            var entry = _entry;
            if (entry.Check.IsCompleted && (now || time.GetUtcNow() >= entry.Next))
                entry.Check = Task.Run(() => CheckAsync(entry, installed));
            return (entry, entry.Check);
        }
    }

    // Never fails.
    private async Task CheckAsync(Entry entry, IReadOnlyList<InstalledMod> installed)
    {
        lock (_lock) entry.Next = DateTimeOffset.MaxValue; // Each part brings it forward.
        await Task.WhenAll(CheckForgeAsync(entry, UploadedMods.ForgeVersions(installed)), CheckGitHubAsync(entry, installed), CheckNeedsAsync(entry, installed));
    }

    // An extra: the updates are shown whether or not it works.
    private async Task CheckNeedsAsync(Entry entry, IReadOnlyList<InstalledMod> installed)
    {
        try
        {
            var unmet = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, lifetime.ApplicationStopping, ct => dependencies.FindAsync(installed, ct));
            lock (_lock) entry.Unmet = unmet;
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException) log.LogWarning(e, "What the installed mods need could not be checked.");
        }
    }

    private async Task CheckGitHubAsync(Entry entry, IReadOnlyList<InstalledMod> installed)
    {
        if (installed.All(m => m.Source is null)) return;
        GitHubNews news;
        try
        {
            news = await githubUpdates.FindAsync(installed, lifetime.ApplicationStopping);
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException) log.LogError(e, "The update check on GitHub failed.");
            news = new GitHubNews(entry.GitHub ?? Nothing, text.Describe(e).Text, true);
        }
        var done = time.GetUtcNow();
        lock (_lock)
        {
            (entry.GitHub, entry.GitHubError) = (news.Report, news.Error is null ? null : "Updates on GitHub could not be checked. " + news.Error);
            entry.ComesNext(done + (news.Unreachable ? AfterFailure : Every));
            if (!news.Unreachable && installed.All(m => UploadedMods.Contains(m.ModId))) entry.Checked = done;
        }
    }

    private static readonly UpdateReport Nothing =
        new(new Dictionary<int, ForgeVersion>(), new Dictionary<int, string>(), new HashSet<int>());

    private async Task CheckForgeAsync(Entry entry, IReadOnlyDictionary<int, string> versions)
    {
        if (versions.Count == 0) return;
        try
        {
            var report = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, lifetime.ApplicationStopping,
                ct => forge.GetUpdatesAsync(versions, settings.SptVersion, ct));
            var done = time.GetUtcNow();
            lock (_lock)
            {
                (entry.Forge, entry.ForgeError, entry.Checked) = (report, null, done);
                entry.ComesNext(done + Every);
            }
        }
        catch (Exception e)
        {
            if (e is not (ForgeUnavailableException or OperationCanceledException)) log.LogError(e, "The update check failed.");
            var error = "Updates could not be checked. " + text.Describe(e).Text;
            lock (_lock)
            {
                entry.ForgeError = error;
                entry.ComesNext(time.GetUtcNow() + AfterFailure);
            }
        }
    }

    /// <summary>What is known for one list of mods. Guarded by the checker's lock.</summary>
    private sealed class Entry(string key)
    {
        public string Key => key;
        public Task Check { get; set; } = Task.CompletedTask;
        public DateTimeOffset Next { get; set; }
        public UpdateReport? Forge { get; set; }
        public string? ForgeError { get; set; }
        public UpdateReport? GitHub { get; set; }
        public string? GitHubError { get; set; }
        public DateTimeOffset? Checked { get; set; }
        public IReadOnlyDictionary<int, UnmetNeed>? Unmet { get; set; }

        public string? Error => string.Join(' ', new[] { ForgeError, GitHubError }.Where(e => e is not null)) is { Length: > 0 } both ? both : null;

        // The two never know the same mod.
        public UpdateReport? Report => Forge is null || GitHub is null ? Forge ?? GitHub : new UpdateReport(
            Forge.Updates.Concat(GitHub.Updates).ToDictionary(), Forge.Blocked.Concat(GitHub.Blocked).ToDictionary(), Forge.Incompatible);

        public void ComesNext(DateTimeOffset at) => Next = at < Next ? at : Next;
    }
}
