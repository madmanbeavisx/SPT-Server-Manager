using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>What is known about updates. Error says why that may be nothing or old.</summary>
internal sealed record UpdateNews(UpdateReport? Report, string? Error);

internal interface IUpdateChecker
{
    /// <summary>Checks if it is time to, but does not wait long for the Forge.</summary>
    Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed);

    /// <summary>Makes the next look ask the Forge again.</summary>
    void Refresh();
}

/// <summary>
/// Asks the Forge for updates in the background and keeps the answer (Cache-aside). An answer belongs to one list of
/// mods and versions, so a mod change leads to a new check.
/// </summary>
internal sealed class UpdateChecker(
    IForgeClient forge, ManagerSettings settings, TimeProvider time, UserText text,
    IHostApplicationLifetime lifetime, ILogger<UpdateChecker> log) : IUpdateChecker
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(2);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly Lock _lock = new();
    private Entry _entry = new("");

    public async Task<UpdateNews> GetAsync(IReadOnlyList<InstalledMod> installed)
    {
        var versions = UploadedMods.ForgeVersions(installed);
        if (versions.Count == 0) return new UpdateNews(null, null);

        var key = string.Join(',', versions.OrderBy(m => m.Key).Select(m => $"{m.Key}:{m.Value}"));
        Entry entry;
        Task check;
        lock (_lock)
        {
            if (_entry.Key != key) _entry = new Entry(key);
            entry = _entry;
            if (entry.Check.IsCompleted && time.GetUtcNow() >= entry.Next)
                entry.Check = Task.Run(() => CheckAsync(entry, versions));
            check = entry.Check;
        }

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
                : new UpdateNews(entry.Report, entry.Error);
    }

    public void Refresh()
    {
        forge.Refresh();
        lock (_lock) _entry.Next = default;
    }

    // Never fails.
    private async Task CheckAsync(Entry entry, IReadOnlyDictionary<int, string> versions)
    {
        try
        {
            var report = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, lifetime.ApplicationStopping,
                ct => forge.GetUpdatesAsync(versions, settings.SptVersion, ct));
            lock (_lock) (entry.Report, entry.Error, entry.Next) = (report, null, time.GetUtcNow() + Every);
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
        public string? Error { get; set; }
    }
}
