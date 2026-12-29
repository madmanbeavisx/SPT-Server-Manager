using Manager.Core.Server;

namespace Manager.Web;

/// <summary>
/// Stands in for SPT, to work on the page without it (Null Object). Used with --fake-server in Development only.
/// </summary>
internal sealed class FakeServer(TimeProvider time, LogBuffer log) : IServerProcess
{
    private static readonly TimeSpan StartTime = TimeSpan.FromSeconds(4);

    private readonly Lock _lock = new();
    private DateTimeOffset? _started;

    public ServerState State
    {
        get
        {
            lock (_lock)
                return _started is not { } started ? ServerState.Stopped
                    : time.GetUtcNow() - started < StartTime ? ServerState.Starting : ServerState.Running;
        }
    }

    public DateTimeOffset? RunningSince
    {
        get { lock (_lock) return State == ServerState.Running ? _started + StartTime : null; }
    }

    public bool ModsRejected => false;

    public string? RejectionReason => null;

    public string? StartError => null;

    public bool TakeOverLeftover() => false;

    public IReadOnlyList<string> Log => log.Lines;

    public Task StartAsync(CancellationToken ct)
    {
        lock (_lock) _started ??= time.GetUtcNow();
        log.AddFromManager("Pretending to start SPT.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        lock (_lock) _started = null;
        log.AddFromManager("Pretending to stop SPT.");
        return Task.CompletedTask;
    }

    public async Task<bool> WaitUntilHealthyAsync(TimeSpan limit, CancellationToken ct)
    {
        await Task.Delay(StartTime, time, ct);
        return State == ServerState.Running;
    }
}
