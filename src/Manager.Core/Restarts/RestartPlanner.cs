namespace Manager.Core.Restarts;

/// <summary>What is to be done now: tell the players, restart SPT, or nothing more because it did not work.</summary>
public enum RestartStepKind { Warn, Waits, Restart, GivesUp }

/// <param name="Minutes">How long until the restart, or how long it waits for a raid at most.</param>
public sealed record RestartStep(RestartStepKind Kind, int Minutes);

/// <param name="By">Who asked for it, or null for the schedule.</param>
/// <param name="Waits">Whether it waits for a raid to end.</param>
/// <param name="Counting">Whether it was announced already.</param>
public sealed record RestartView(DateTimeOffset At, string? By, bool Waits, bool Counting);

/// <summary>
/// Counts down to the next restart and says what to do when (State). It knows neither SPT nor Discord, and does
/// nothing by itself. One countdown runs at a time.
/// </summary>
public sealed class RestartPlanner
{
    private static readonly int[] Marks = [30, 10, 1];
    private static readonly TimeSpan OpensBefore = TimeSpan.FromMinutes(Marks[0]);
    private static readonly TimeSpan TooLate = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GivesUpAfter = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private RestartSchedule _schedule = RestartSchedule.None;
    private DateTimeOffset? _next;
    private Countdown? _countdown;

    public RestartView? View
    {
        get
        {
            lock (_lock)
                return _countdown is { } now ? new RestartView(now.At, now.By, now.WaitsSince is not null, true)
                    : _next is { } next ? new RestartView(next, null, false, false) : null;
        }
    }

    /// <summary>Uses this schedule from now on. A countdown of the old one ends, but not one that somebody asked for.</summary>
    public void Use(RestartSchedule schedule, DateTimeOffset now)
    {
        lock (_lock)
        {
            (_schedule, _next) = (schedule, schedule.NextAfter(now));
            if (_countdown is { Scheduled: true }) _countdown = null;
        }
    }

    /// <summary>False if there is a countdown already.</summary>
    public bool Begin(int minutes, string? by, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_countdown is not null) return false;
            _countdown = new Countdown(now.AddMinutes(minutes), by, false);
            return true;
        }
    }

    /// <summary>Ends the countdown. The next restart of the schedule still comes. False if nothing counts down.</summary>
    public bool Cancel()
    {
        lock (_lock)
        {
            var any = _countdown is not null;
            _countdown = null;
            return any;
        }
    }

    /// <summary>Call this every few seconds. It asks for a restart again until <see cref="Done"/> is called.</summary>
    /// <param name="raidRuns">Null if that is not known, which counts as yes.</param>
    public RestartStep? Tick(DateTimeOffset now, bool? raidRuns, bool sptRuns)
    {
        lock (_lock)
        {
            if (_countdown is null) Open(now);
            if (_countdown is not { } countdown) return null;
            if (!sptRuns)
            {
                if (now >= countdown.At) _countdown = null; // A server that is stopped stays stopped.
                return null;
            }
            return now < countdown.At ? Warn(countdown, now) : Due(countdown, now, raidRuns != false);
        }
    }

    public void Done(DateTimeOffset now)
    {
        lock (_lock)
        {
            _countdown = null;
            if (_next <= now + OpensBefore) _next = _schedule.NextAfter(now + OpensBefore); // This one was as good.
        }
    }

    private void Open(DateTimeOffset now)
    {
        if (_next is not { } next || now < next - OpensBefore) return;
        _next = _schedule.NextAfter(next > now ? next : now);
        if (now < next + TooLate) _countdown = new Countdown(next, null, true);
    }

    private static RestartStep? Warn(Countdown countdown, DateTimeOffset now)
    {
        var left = (int)Math.Ceiling((countdown.At - now).TotalMinutes);
        if (countdown.Warned is { } warned && !Marks.Any(mark => mark < warned && left <= mark)) return null;
        countdown.Warned = left;
        return new RestartStep(RestartStepKind.Warn, left);
    }

    private RestartStep? Due(Countdown countdown, DateTimeOffset now, bool raidRuns)
    {
        if (!countdown.Final)
        {
            if (raidRuns && now < (countdown.WaitsSince ?? now).AddMinutes(_schedule.RaidWaitMinutes))
            {
                if (countdown.WaitsSince is not null) return null;
                countdown.WaitsSince = now;
                return new RestartStep(RestartStepKind.Waits, _schedule.RaidWaitMinutes);
            }
            countdown.Final = true;
            if (countdown.WaitsSince is not null)
            {
                // Nobody knew when it would come, so there is one more warning.
                (countdown.At, countdown.Warned, countdown.WaitsSince) = (now.AddMinutes(1), null, null);
                return Warn(countdown, now);
            }
        }
        if (now - countdown.At < GivesUpAfter) return new RestartStep(RestartStepKind.Restart, 0);
        _countdown = null;
        return new RestartStep(RestartStepKind.GivesUp, 0);
    }

    private sealed class Countdown(DateTimeOffset at, string? by, bool scheduled)
    {
        public DateTimeOffset At { get; set; } = at;
        public string? By => by;
        public bool Scheduled => scheduled;
        public int? Warned { get; set; }
        public DateTimeOffset? WaitsSince { get; set; }

        /// <summary>Whether it waits for no raid any more.</summary>
        public bool Final { get; set; }
    }
}
