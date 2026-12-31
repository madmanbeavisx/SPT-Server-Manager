using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>What is known about updates. Error says why that may be nothing or old.</summary>
/// <param name="Checked">When the Forge last answered.</param>
internal sealed record UpdateNews(UpdateReport? Report, string? Error, DateTimeOffset? Checked = null);

internal interface IUpdateChecker
{
    /// <summary>Checks if it is time to, but does not wait long for the Forge.</summary>
    Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed);

    /// <summary>Asks the Forge again now, and waits until it has answered or was given up. For a user who asks for it.</summary>
    Task CheckNowAsync(IReadOnlyList<InstalledMod> installed);
}

/// <summary>
/// Asks the Forge for updates in the background and keeps the answer (Cache-aside). An answer belongs to one list of
/// mods and versions, so a mod change leads to a new check.
/// </summary>
internal sealed class UpdateChecker(
    IForgeClient forge, ManagerSettings settings, TimeProvider time, UserText text,
    IHostApplicationLifetime lifetime, ILogger<UpdateChecker> log) : IUpdateChecker
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly Lock _lock = new();
    private Entry _entry = new("");

    public async Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed)
    {
        var versions = UploadedMods.ForgeVersions(installed);
        if (versions.Count == 0) return new UpdateNews(null, null);

        var (entry, check) = Begin(versions, now: false);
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
                : new UpdateNews(entry.Report, entry.Error, entry.Checked);
    }

    public async Task CheckNowAsync(IReadOnlyList<InstalledMod> installed)
    {
        forge.Refresh();
        var versions = UploadedMods.ForgeVersions(installed);
        if (versions.Count > 0) await Begin(versions, now: true).Check;
    }

    // Starts a check if it is time to, or now. One that already runs is not started again.
    private (Entry Entry, Task Check) Begin(IReadOnlyDictionary<int, string> versions, bool now)
    {
        var key = string.Join(',', versions.OrderBy(m => m.Key).Select(m => $"{m.Key}:{m.Value}"));
        lock (_lock)
        {
            if (_entry.Key != key) _entry = new Entry(key);
            var entry = _entry;
            if (entry.Check.IsCompleted && (now || time.GetUtcNow() >= entry.Next))
                entry.Check = Task.Run(() => CheckAsync(entry, versions));
            return (entry, entry.Check);
        }
    }

    // Never fails.
    private async Task CheckAsync(Entry entry, IReadOnlyDictionary<int, string> versions)
    {
        try
        {
            var report = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, lifetime.ApplicationStopping,
                ct => forge.GetUpdatesAsync(versions, settings.SptVersion, ct));
            var done = time.GetUtcNow();
            lock (_lock) (entry.Report, entry.Error, entry.Checked, entry.Next) = (report, null, done, done + Every);
        }
        catch (Exception e)
        {
            if (e is not (ForgeUnavailableException or OperationCanceledException)) log.LogError(e, "The update check failed.");
            var error = "Updates could not be checked. " + text.Describe(e).Text;
            lock (_lock) (entry.Error, entry.Next) = (error, time.GetUtcNow() + AfterFailure);
        }
    }

    /// <summary>What is known for one list of mods. Guarded by the checker's lock.</summary>
    private sealed class Entry(string key)
    {
        public string Key => key;
        public Task Check { get; set; } = Task.CompletedTask;
        public DateTimeOffset Next { get; set; }
        public UpdateReport? Report { get; set; }
        public DateTimeOffset? Checked { get; set; }
        public string? Error { get; set; }
    }
}
