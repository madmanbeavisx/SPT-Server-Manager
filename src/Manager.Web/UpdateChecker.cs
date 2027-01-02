using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>What is known about updates. Error says why that may be nothing or old.</summary>
/// <param name="Checked">When it was last found out which updates there are.</param>
/// <param name="Unmet">What installed mods lack, or null if that is not known.</param>
/// <param name="ForgeNote">What it means for the mods from the Forge that it is away, or null.</param>
internal sealed record UpdateNews(
    UpdateReport? Report, string? Error, DateTimeOffset? Checked = null, IReadOnlyDictionary<int, UnmetNeed>? Unmet = null,
    string? ForgeNote = null);

internal interface IUpdateChecker
{
    /// <summary>Checks if it is time to, but does not wait long for the answers.</summary>
    Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed);

    /// <summary>Asks again now, and waits until everyone has answered or was given up. For a user who asks for it.</summary>
    Task CheckNowAsync(IReadOnlyList<InstalledMod> installed);
}

/// <summary>
/// Asks for the updates of Fika, of the mods from GitHub and of those from the Forge in the background, and keeps the
/// answers (Cache-aside). They belong to one list of mods and versions, so a mod change leads to a new check. None of the
/// three waits for another or hides its answer. The Forge is an extra: if it is away, that is a note and no error.
/// </summary>
internal sealed class UpdateChecker(
    IForgeClient forge, IGitHub github, GitHubUpdates githubUpdates, ManagerSettings settings, TimeProvider time, UserText text,
    IHostApplicationLifetime lifetime, DependencyCheck dependencies, ILogger<UpdateChecker> log) : IUpdateChecker
{
    public const string ForgeIsAway =
        "The Forge can't be reached, so mods from there get no updates. To update one, paste its GitHub link under \"Add a mod\".";

    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly Lock _lock = new();
    private Entry _entry = new("", []);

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

        lock (_lock) return new UpdateNews(entry.Report, entry.Error, entry.Checked, entry.Unmet, entry.Forge.Error);
    }

    public async Task CheckNowAsync(IReadOnlyList<InstalledMod> installed)
    {
        forge.Refresh();
        github.Refresh();
        if (CanBeChecked(installed)) await Begin(installed, now: true).Check;
    }

    private static bool CanBeChecked(IReadOnlyList<InstalledMod> installed) => !installed.All(UploadedMods.IsOwnFile);

    // Starts a check if it is time to, or now. One that already runs is not started again.
    private (Entry Entry, Task Check) Begin(IReadOnlyList<InstalledMod> installed, bool now)
    {
        var key = string.Join(',', installed.OrderBy(m => m.ModId).Select(m => $"{m.ModId}:{m.Version}:{m.Source}:{m.OwnFile}")) + "#" + githubUpdates.Refusals;
        lock (_lock)
        {
            if (_entry.Key != key) _entry = new Entry(key, installed);
            var entry = _entry;
            if (entry.Check.IsCompleted && entry.Parts.Where(part => now || time.GetUtcNow() >= part.Next).ToList() is { Count: > 0 } due)
                entry.Check = Task.Run(() => CheckAsync(entry, due, installed));
            return (entry, entry.Check);
        }
    }

    // Never fails.
    private Task CheckAsync(Entry entry, IReadOnlyList<Part> due, IReadOnlyList<InstalledMod> installed)
    {
        var checks = new List<Task>();
        if (due.Contains(entry.Fika)) checks.Add(CheckFikaAsync(entry, installed));
        if (due.Contains(entry.GitHub)) checks.Add(CheckGitHubAsync(entry, installed));
        if (due.Contains(entry.Forge)) checks.AddRange([CheckForgeAsync(entry, installed), CheckNeedsAsync(entry, installed)]);
        return Task.WhenAll(checks);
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
            if (e is not (ForgeUnavailableException or OperationCanceledException)) log.LogWarning(e, "What the installed mods need could not be checked.");
        }
    }

    private async Task CheckFikaAsync(Entry entry, IReadOnlyList<InstalledMod> installed)
    {
        try
        {
            var versions = installed.Where(m => FikaMods.Contains(m.ModId)).ToDictionary(m => m.ModId, m => m.Version);
            var report = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, lifetime.ApplicationStopping,
                ct => forge.GetUpdatesAsync(versions, settings.SptVersion, ct), "GitHub");
            Answered(entry, entry.Fika, report);
        }
        catch (Exception e)
        {
            if (e is not (ForgeUnavailableException or OperationCanceledException)) log.LogError(e, "The update check of Fika failed.");
            Failed(entry.Fika, "Fika's updates could not be checked. " + text.Describe(e).Text, AfterFailure);
        }
    }

    private async Task CheckGitHubAsync(Entry entry, IReadOnlyList<InstalledMod> installed)
    {
        try
        {
            var news = await githubUpdates.FindAsync(installed, lifetime.ApplicationStopping);
            var error = news.Error is null ? null : "Updates on GitHub could not be checked. " + news.Error;
            if (!news.Unreachable) Answered(entry, entry.GitHub, news.Report, error);
            else
            {
                lock (_lock) entry.GitHub.Report = news.Report;
                Failed(entry.GitHub, error, AfterFailure);
            }
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException) log.LogError(e, "The update check on GitHub failed.");
            Failed(entry.GitHub, "Updates on GitHub could not be checked. " + text.Describe(e).Text, AfterFailure);
        }
    }

    private async Task CheckForgeAsync(Entry entry, IReadOnlyList<InstalledMod> installed)
    {
        try
        {
            var report = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, lifetime.ApplicationStopping,
                ct => forge.GetUpdatesAsync(UploadedMods.ForgeVersions(installed), settings.SptVersion, ct));
            Answered(entry, entry.Forge, report);
        }
        catch (Exception e)
        {
            if (e is not (ForgeUnavailableException or OperationCanceledException)) log.LogError(e, "The update check on the Forge failed.");
            Failed(entry.Forge, ForgeIsAway, Every); // It may be away for good.
        }
    }

    private void Answered(Entry entry, Part part, UpdateReport report, string? error = null)
    {
        var now = time.GetUtcNow();
        lock (_lock) (part.Report, part.Error, part.Next, entry.Checked) = (report, error, now + Every, now);
    }

    // An older answer stays, because it is better than none.
    private void Failed(Part part, string? error, TimeSpan wait)
    {
        var now = time.GetUtcNow();
        lock (_lock) (part.Error, part.Next) = (error, now + wait);
    }

    /// <summary>One of those who are asked. Guarded by the checker's lock.</summary>
    private sealed class Part
    {
        public DateTimeOffset Next { get; set; }
        public UpdateReport? Report { get; set; }
        public string? Error { get; set; }
        public bool IsOpen => Report is null && Error is null;
    }

    /// <summary>What is known for one list of mods. Guarded by the checker's lock.</summary>
    private sealed class Entry
    {
        public Entry(string key, IReadOnlyList<InstalledMod> installed)
        {
            Key = key;
            if (installed.Any(m => FikaMods.Contains(m.ModId))) Parts.Add(Fika);
            if (installed.Any(m => m.Source is not null)) Parts.Add(GitHub);
            if (installed.Any(UploadedMods.IsFromForge)) Parts.Add(Forge);
        }

        public string Key { get; }
        public Task Check { get; set; } = Task.CompletedTask;
        public Part Fika { get; } = new();
        public Part GitHub { get; } = new();
        public Part Forge { get; } = new();

        /// <summary>Those that know one of the mods.</summary>
        public List<Part> Parts { get; } = [];

        public DateTimeOffset? Checked { get; set; }
        public IReadOnlyDictionary<int, UnmetNeed>? Unmet { get; set; }

        public string? Error
        {
            get
            {
                var errors = new[] { Fika.Error, GitHub.Error, Parts.Any(p => p.IsOpen) ? "Still checking for updates. Reload the page in a moment." : null };
                return string.Join(' ', errors.Where(e => e is not null)) is { Length: > 0 } all ? all : null;
            }
        }

        // No two of them know the same mod.
        public UpdateReport? Report =>
            Parts.Select(p => p.Report).OfType<UpdateReport>().ToList() is { Count: > 0 } reports ? reports.Aggregate((a, b) => a.And(b)) : null;
    }
}
