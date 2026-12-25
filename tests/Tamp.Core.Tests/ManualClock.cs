using Tamp.Tests;

namespace Tamp.Core.Tests;

/// <summary>
/// A <see cref="TimeProvider"/> whose time moves only when a test calls <see cref="Advance"/>, and whose timers fire
/// only when the clock reaches them (#153). That is the difference from <c>PollingTests.VirtualTime</c>, which fires
/// every timer at once: a grace period has to be observed <em>not</em> to have expired before it is observed to
/// expire, so here a timer stays pending until the test moves time past its due point.
/// </summary>
/// <remarks>
/// Thread-safe: the code under test schedules timers on its own threads while the test thread reads and advances.
/// Callbacks run on the thread that calls <see cref="Advance"/>, outside the lock.
/// </remarks>
internal sealed class ManualClock : TimeProvider
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = Start;

    /// <summary>How far the clock has been advanced.</summary>
    public TimeSpan Elapsed { get { lock (_gate) return _now - Start; } }

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => GetUtcNow().Ticks;

    /// <summary>
    /// Due points of the timers that are scheduled and have not fired, measured from the clock's start, in order.
    /// </summary>
    public IReadOnlyList<TimeSpan> PendingDueTimes()
    {
        lock (_gate)
            return _timers.Where(t => t.Due is not null).Select(t => t.Due!.Value - Start).Order().ToList();
    }

    /// <summary>
    /// Wait until <paramref name="count"/> timers are pending, or <paramref name="orUntil"/> completes, and return the
    /// pending due times either way.
    /// </summary>
    /// <remarks>
    /// Waits on how many deadlines are scheduled rather than on their values, so that a wrong deadline fails the
    /// caller's equality assertion straight away with a precise diff instead of failing as a timeout. Returning
    /// when <paramref name="orUntil"/> completes does the same for code that never schedules on this clock at all.
    /// The bound is a hang guard, not a timing assertion: a slow runner makes the test slower, never red.
    /// </remarks>
    public async Task<IReadOnlyList<TimeSpan>> WaitForPendingAsync(int count, Task orUntil)
    {
        var guard = DateTime.UtcNow + HangWatch.Guard;
        while (true)
        {
            var pending = PendingDueTimes();
            if (pending.Count >= count || orUntil.IsCompleted) return pending;
            if (DateTime.UtcNow > guard)
                throw new TimeoutException($"Timed out waiting for {count} pending timer(s); pending: [{string.Join(", ", pending)}].");
            await Task.Delay(10);
        }
    }

    /// <summary>Move time forward, firing every timer whose due point is reached, in due order.</summary>
    public void Advance(TimeSpan by)
    {
        if (by < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(by), by, "Time only moves forward.");
        DateTimeOffset target;
        lock (_gate) target = _now + by;

        while (true)
        {
            ManualTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due is { } due && due <= target).MinBy(t => t.Due);
                if (next is null) { _now = target; return; }
                _now = next.Due!.Value;
                next.Due = next.Period is { } p && p > TimeSpan.Zero ? _now + p : null;
            }
            next.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            timer.Schedule(dueTime, period, _now);
        }
        return timer;
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due;
        public TimeSpan? Period;

        public void Schedule(TimeSpan dueTime, TimeSpan period, DateTimeOffset now)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            Period = period == Timeout.InfiniteTimeSpan ? null : period;
        }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (!clock._timers.Contains(this)) return false;
                Schedule(dueTime, period, clock._now);
                return true;
            }
        }

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
