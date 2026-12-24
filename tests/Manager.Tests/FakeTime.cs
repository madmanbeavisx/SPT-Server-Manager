using System.Threading.Channels;

namespace Manager.Tests;

/// <summary>A clock that only moves when it is told to.</summary>
internal sealed class FakeTime : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<Timer> _timers = [];
    private readonly Channel<TimeSpan> _started = Channel.CreateUnbounded<TimeSpan>();
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _now;
    }

    /// <summary>Waits until a timer of this length has been started.</summary>
    public async Task TimerStarted(TimeSpan length)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await _started.Reader.ReadAsync(limit.Token) != length) { }
    }

    public void Advance(TimeSpan by)
    {
        List<Timer> due;
        lock (_lock)
        {
            _now += by;
            due = _timers.Where(t => t.Due <= _now).ToList();
            _timers.RemoveAll(due.Contains);
        }
        foreach (var timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Timer timer;
        lock (_lock)
        {
            timer = new Timer(this, _now + dueTime, () => callback(state));
            _timers.Add(timer);
        }
        _started.Writer.TryWrite(dueTime);
        return timer;
    }

    private sealed class Timer(FakeTime time, DateTimeOffset due, Action fire) : ITimer
    {
        public DateTimeOffset Due => due;
        public void Fire() => fire();
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
            lock (time._lock) time._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
