using System.Reflection;
using Manager.Core.Updates;

namespace Manager.Web;

/// <param name="Newest">A newer version than this one, or null.</param>
/// <param name="CanUpdate">Whether the updater runs, so that the page can offer its button.</param>
/// <param name="Pair">The SPT and Fika of the newer version, if known.</param>
/// <param name="ByDownload">Whether the user gets a new version as a file, and not with Docker.</param>
/// <param name="Error">What went wrong with the last update, while there is still something to update to.</param>
internal sealed record PanelNews(string Version, string? Newest, string? Url, bool CanUpdate, string? Error, TestedPair? Pair = null, bool ByDownload = false);

internal interface IPanelUpdates
{
    /// <summary>Checks for a new version if it is time to, but does not wait long.</summary>
    Task<PanelNews> GetAsync();

    /// <summary>Has the updater replace this container. It goes on after the request.</summary>
    void Begin();
}

/// <summary>Knows whether there is a newer manager (Cache-aside), and passes the wish to update on to the updater.</summary>
internal sealed class PanelUpdates(
    IReleases releases, UpdaterMailbox updater, OperationGate gate, ChangeReport report, UserText text, TimeProvider time,
    IHostApplicationLifetime lifetime, ManagerSettings settings) : IPanelUpdates
{
    public static readonly Version Own = Assembly.GetExecutingAssembly().GetName().Version is { } v
        ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);

    private static readonly TimeSpan Every = TimeSpan.FromHours(6);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private Task _check = Task.CompletedTask;
    private DateTimeOffset _next;
    private Release? _newest;

    public async Task<PanelNews> GetAsync()
    {
        Task check;
        lock (_lock)
        {
            if (_check.IsCompleted && time.GetUtcNow() >= _next) _check = Task.Run(CheckAsync);
            check = _check;
        }
        // Without an answer in time, the page asks again later.
        await Task.WhenAny(check, Task.Delay(Patience, time));

        Release? newest;
        lock (_lock) newest = _newest is { } found && found.Version > Own ? found : null;
        var state = updater.Read();
        return new PanelNews(Own.ToString(), newest?.Version.ToString(), newest?.Url, state is not null,
            newest is null || state is not { Working: false, Error: { } error } ? null : text.Clean(error), newest?.Pair,
            ByDownload: settings.Standalone is not null);
    }

    private async Task CheckAsync()
    {
        Release? found = null;
        try
        {
            found = await releases.NewestAsync(lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException)
        {
        }
        lock (_lock)
        {
            _newest = found ?? _newest;
            _next = time.GetUtcNow() + (found is null ? AfterFailure : Every);
        }
    }

    public void Begin()
    {
        var before = 0;
        var operation = Operation.PanelUpdate();
        operation.Step = "Asking the updater";
        _ = gate.Begin(operation, () =>
        {
            if (updater.Read() is not { } state) throw RefusedException.Conflict("The updater is not running. The readme says how to turn it on.");
            if (state.Working) throw RefusedException.Conflict(operation.Refusal);
            before = state.Run;
        }, ct => report.RunAsync(() => FollowAsync(operation, before, ct)));
    }

    // Usually ends with this container. The updater keeps what went wrong, because it is still there afterwards.
    private async Task FollowAsync(Operation operation, int before, CancellationToken closing)
    {
        gate.LastError = null;
        updater.Ask();
        var asked = time.GetTimestamp();
        try
        {
            while (true)
            {
                var state = updater.Read();
                if (state is not null && state.Run != before)
                {
                    if (!state.Working) return;
                    operation.Step = state.Step;
                }
                else if (state is null || time.GetElapsedTime(asked) > AnswerLimit)
                {
                    updater.TakeBack();
                    throw RefusedException.Conflict("The updater does not answer. See its log with: docker compose logs updater");
                }
                await Task.Delay(Pause, time, closing);
            }
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested)
        {
        }
    }
}
