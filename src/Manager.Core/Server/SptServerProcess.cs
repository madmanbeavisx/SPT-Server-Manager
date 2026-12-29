namespace Manager.Core.Server;

/// <summary>
/// Runs SPT and follows its state (State). Starts and stops are
/// done one at a time. Each run has one watcher, which alone handles its end.
/// </summary>
public sealed class SptServerProcess(
    ISptControl control, IHealthProbe health, LogBuffer log, TimeProvider time,
    params IServerSettings[] settings) : IServerProcess
{
    private static readonly TimeSpan HealthEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KillLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OutputLimit = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private ServerState _state = ServerState.Stopped;
    private DateTimeOffset? _runningSince;
    private Run? _run;
    private volatile string? _startError;

    public ServerState State
    {
        get { lock (_lock) return _state; }
    }

    public DateTimeOffset? RunningSince
    {
        get { lock (_lock) return _runningSince; }
    }

    public bool ModsRejected
    {
        get { lock (_lock) return _state is ServerState.Starting or ServerState.Running && _run?.ModCheck.Rejected == true; }
    }

    public string? RejectionReason
    {
        get { lock (_lock) return _state is ServerState.Starting or ServerState.Running ? _run?.ModCheck.Reason : null; }
    }

    public string? StartError => _startError;

    public IReadOnlyList<string> Log => log.Lines;

    public bool TakeOverLeftover()
    {
        if (control.FindLeftover() is not { } process) return false;
        var run = new Run(process);
        lock (_lock) (_run, _state) = (run, ServerState.Failed);
        log.AddFromManager("SPT is still running from before.");
        _ = WatchAsync(run);
        return true;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_run is { } last)
            {
                if (!last.Process.Exited.IsCompleted)
                {
                    if (State == ServerState.Failed) log.AddFromManager("SPT is still running. Stop it first.");
                    return;
                }
                await last.Ended.Task; // Its settings must be saved before new ones are put in place.
            }

            ILaunchedProcess process;
            _startError = null;
            try
            {
                foreach (var setting in settings) setting.Apply();
                SetState(ServerState.Starting);
                log.AddFromManager("Starting SPT.");
                process = control.Start();
            }
            catch (Exception e)
            {
                SetState(ServerState.Failed);
                log.AddFromManager(_startError = $"SPT could not be started: {e.Message}");
                return;
            }

            var run = new Run(process);
            lock (_lock) _run = run;
            _ = WatchAsync(run);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var run = _run;
            if (run is null || run.Process.Exited.IsCompleted)
            {
                if (run is not null) await run.Ended.Task;
                SetState(ServerState.Stopped);
                return;
            }

            lock (_lock)
            {
                run.StopRequested = true;
                _state = ServerState.Stopping;
                _runningSince = null;
            }
            log.AddFromManager("Stopping SPT.");
            if (!await EndProcessAsync(run.Process))
            {
                SetState(ServerState.Failed);
                log.AddFromManager("SPT could not be stopped.");
                return;
            }
            await run.Ended.Task;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Asks SPT to stop and, one time limit later, kills it. The limit runs from the request, however long the
    /// asking takes. Returns false if SPT is still there.
    /// </summary>
    private async Task<bool> EndProcessAsync(ILaunchedProcess spt)
    {
        using var endStop = new CancellationTokenSource();
        var stop = control.AskToStopAsync(endStop.Token);
        var ended = await spt.Exited.EndsWithinAsync(StopLimit, time);
        if (!ended)
        {
            await endStop.CancelAsync();
            log.AddFromManager("SPT did not stop in time. Ending it.");
            using var endKill = new CancellationTokenSource();
            var kill = control.KillAsync(endKill.Token);
            ended = await spt.Exited.EndsWithinAsync(KillLimit, time);
            await FinishAsync(kill, endKill, ended);
        }
        await FinishAsync(stop, endStop, ended);
        return ended;
    }

    /// <summary>A call that did its job gets a moment to return. Then it is ended.</summary>
    private async Task FinishAsync(Task call, CancellationTokenSource end, bool itsJobIsDone)
    {
        if (itsJobIsDone) await call.EndsWithinAsync(OutputLimit, time);
        await end.CancelAsync();
        await call;
    }

    public async Task<bool> WaitUntilHealthyAsync(TimeSpan limit, CancellationToken ct)
    {
        Run? run;
        ServerState state;
        lock (_lock) (run, state) = (_run, _state);
        if (run is null) return false;
        if (run.Process.Exited.IsCompleted)
        {
            await run.Ended.Task.WaitAsync(ct);
            return false;
        }
        if (state == ServerState.Running) return true;

        try
        {
            return await run.Healthy.Task.WaitAsync(limit, time, ct);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Follows one run from start to end. Never fails.</summary>
    private async Task WatchAsync(Run run)
    {
        var output = ReadOutputAsync(run.Process, line =>
        {
            log.Add(line);
            lock (_lock) run.ModCheck.Read(line);
        });
        using var ended = new CancellationTokenSource();
        var polling = PollHealthAsync(run, ended.Token);

        var code = "unknown";
        try
        {
            code = (await run.Process.Exited).ToString();
        }
        catch (Exception e)
        {
            log.AddFromManager($"Lost track of SPT: {e.Message}");
        }
        try
        {
            await ended.CancelAsync();
            await polling;
        }
        catch (Exception e)
        {
            // Nothing the health check does may keep this run from ending.
            log.AddFromManager($"The health check failed: {e.Message}");
        }
        // Something SPT started may keep the output open, so this does not wait for ever.
        await output.EndsWithinAsync(OutputLimit, time);

        bool asked;
        lock (_lock) asked = run.StopRequested;
        log.AddFromManager(asked ? "SPT stopped." : $"SPT stopped unexpectedly (exit code {code}).");
        foreach (var setting in settings)
        {
            try
            {
                setting.Capture();
            }
            catch (Exception e)
            {
                log.AddFromManager($"SPT's settings could not be saved: {e.Message}");
            }
        }

        lock (_lock)
        {
            _state = run.StopRequested ? ServerState.Stopped : ServerState.Failed;
            _runningSince = null;
        }
        run.Healthy.TrySetResult(false);
        run.Ended.SetResult();
    }

    private async Task PollHealthAsync(Run run, CancellationToken ended)
    {
        try
        {
            while (!await IsHealthyAsync(ended))
                await Task.Delay(HealthEvery, time, ended);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_lock)
        {
            if (_state != ServerState.Starting || run.Process.Exited.IsCompleted) return;
            _state = ServerState.Running;
            _runningSince = time.GetUtcNow();
        }
        log.AddFromManager("SPT is running.");
        run.Healthy.TrySetResult(true);
    }

    private async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            return await health.IsHealthyAsync(ct);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ReadOutputAsync(ILaunchedProcess process, Action<string> line)
    {
        try
        {
            await process.ReadOutputAsync(line);
        }
        catch (Exception e)
        {
            log.AddFromManager($"Output could not be read: {e.Message}");
        }
    }

    private void SetState(ServerState state)
    {
        lock (_lock)
        {
            _state = state;
            _runningSince = null;
        }
    }

    private sealed class Run(ILaunchedProcess process)
    {
        public ILaunchedProcess Process => process;
        public TaskCompletionSource<bool> Healthy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Completes when the watcher is done with this run.</summary>
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool StopRequested { get; set; }
        public ModCheckReader ModCheck { get; } = new();
    }
}
