using Manager.Core.Mods;
using Manager.Core.Restarts;
using Manager.Core.Server;
using Manager.Core.Watching;
using Manager.Web.News;

namespace Manager.Web.Restarts;

/// <summary>What can be done with coming restarts.</summary>
internal interface IRestarts
{
    RestartSchedule Schedule { get; }

    /// <summary>The next restart, or null.</summary>
    RestartView? Next { get; }

    void Save(RestartSchedule schedule);

    /// <summary>Counts down to a restart. Refused while there is a countdown, or SPT does not run.</summary>
    void Begin(int minutes, string by);

    /// <summary>Ends the countdown. Restarts of the schedule after it still come.</summary>
    void Cancel(string by);
}

/// <summary>Warns before restarts and carries them out. <see cref="RestartPlanner"/> decides when.</summary>
internal sealed class RestartService : IRestarts
{
    public const int LongestCountdown = 240;
    private const string Scheduled = "the schedule";

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StartWithin = TimeSpan.FromMinutes(10);

    private readonly RestartPlanner _planner = new();
    private readonly RestartStore _store;
    private readonly IServerProcess _spt;
    private readonly IServerControl _control;
    private readonly IFikaGame _game;
    private readonly IModChanges _changes;
    private readonly ModQueue _queue;
    private readonly OperationGate _gate;
    private readonly NewsHub _news;
    private readonly UserText _text;
    private readonly TimeProvider _time;
    private readonly ILogger<RestartService> _log;
    private volatile RestartSchedule _schedule = RestartSchedule.None;

    public RestartService(
        RestartStore store, IServerProcess spt, IServerControl control, IFikaGame game, IModChanges changes, ModQueue queue,
        OperationGate gate, NewsHub news, UserText text, TimeProvider time, ILogger<RestartService> log)
    {
        (_store, _spt, _control, _game, _changes, _queue) = (store, spt, control, game, changes, queue);
        (_gate, _news, _text, _time, _log) = (gate, news, text, time, log);
        try
        {
            _schedule = store.Load();
            if (_schedule.Problem is not null) _schedule = RestartSchedule.None;
        }
        catch (InvalidDataException e)
        {
            log.LogError(e, "The schedule of restarts is not used."); // The panel works without it.
        }
        _planner.Use(_schedule, time.GetUtcNow());
    }

    public RestartSchedule Schedule => _schedule;
    public RestartView? Next => _planner.View;

    public void Save(RestartSchedule schedule)
    {
        if (schedule.Problem is { } problem) throw new RefusedException(StatusCodes.Status400BadRequest, problem);
        _store.Save(schedule);
        _schedule = schedule;
        _planner.Use(schedule, _time.GetUtcNow());
    }

    public void Begin(int minutes, string by)
    {
        if (minutes is < 1 or > LongestCountdown)
            throw new RefusedException(StatusCodes.Status400BadRequest, $"Choose 1 to {LongestCountdown} minutes.");
        if (_spt.State != ServerState.Running) throw RefusedException.Conflict("SPT is not running.");
        if (!_planner.Begin(minutes, by, _time.GetUtcNow())) throw RefusedException.Conflict("There is a countdown to a restart already.");
    }

    public void Cancel(string by)
    {
        if (!_planner.Cancel()) throw RefusedException.Conflict("There is no countdown to cancel.");
        _news.Publish(new RestartCanceled(by));
    }

    public async Task TickAsync(CancellationToken ct)
    {
        var (now, next) = (_time.GetUtcNow(), _planner.View);
        // Asked at the last moment, so that a raid that has just begun counts.
        var raidRuns = next is not null && now >= next.At ? (await _game.ReadAsync(ct))?.AnyRaid : null;
        if (_planner.Tick(now, raidRuns, _spt.State == ServerState.Running) is not { } step) return;
        var by = _planner.View?.By;
        switch (step.Kind)
        {
            case RestartStepKind.Warn:
                _news.Publish(new RestartComing(step.Minutes, by));
                await _game.SayAsync($"The server restarts in {(step.Minutes == 1 ? "1 minute" : step.Minutes + " minutes")}.", ct);
                break;
            case RestartStepKind.Waits:
                _news.Publish(new RestartWaits(step.Minutes));
                await _game.SayAsync("The server restarts after this raid.", ct);
                break;
            case RestartStepKind.Restart:
                await RestartAsync(by, ct);
                break;
            case RestartStepKind.GivesUp:
                _news.Publish(new RestartFailed("The manager was busy for ten minutes."));
                break;
        }
    }

    private async Task RestartAsync(string? by, CancellationToken ct)
    {
        if (_gate.Current is not null) return; // It is tried again at the next tick.
        try
        {
            if (by is null && _schedule.WithQueue && await PlanQueueAsync(ct) is { } plan) await RestartWithAsync(plan, ct);
            else await _control.RestartAsync(by ?? Scheduled);
        }
        catch (RefusedException) when (_spt.State == ServerState.Running)
        {
            return; // Something else was quicker.
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogError(e, "The planned restart failed.");
            _news.Publish(new RestartFailed(_text.Describe(e).Text));
        }
        _planner.Done(_time.GetUtcNow());
    }

    /// <summary>Null if nothing waits, or it cannot be done now. Then SPT only restarts.</summary>
    private async Task<Guid?> PlanQueueAsync(CancellationToken ct)
    {
        try
        {
            return _queue.Pending().Count == 0 ? null : (await _changes.PlanQueueAsync(ct)).Id;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "The queue could not be made with the planned restart.");
            _gate.LastError = "The queued changes were not made at the planned restart: " + _text.Describe(e).Text;
            return null;
        }
    }

    // SPT is stopped for the change, so that it starts once and not twice.
    private async Task RestartWithAsync(Guid plan, CancellationToken ct)
    {
        await _control.StopAsync(Scheduled);
        try
        {
            _changes.Apply(plan);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _gate.LastError = "The queued changes were not made at the planned restart: " + _text.Describe(e).Text;
        }
        var until = _time.GetUtcNow() + StartWithin;
        while (true)
        {
            while (_gate.Current is not null) await Task.Delay(Pause, _time, ct);
            try
            {
                if (_spt.State == ServerState.Stopped) await _control.StartAsync();
                return;
            }
            catch (RefusedException) when (_gate.Current is not null && _time.GetUtcNow() < until)
            {
                // Something else was quicker. Then SPT starts after it.
            }
        }
    }
}
