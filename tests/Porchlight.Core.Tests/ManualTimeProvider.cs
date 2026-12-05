namespace Porchlight.Core.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    readonly object gate = new();
    readonly List<ManualTimer> timers = [];
    readonly List<(int Required, TaskCompletionSource Waiter)> timerWaiters = [];
    DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public Task WaitForActiveTimerAsync(int expectedCount = 1)
    {
        lock (gate)
        {
            if (timers.Count(t => t.DueAt != null) >= expectedCount)
                return Task.CompletedTask;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            timerWaiters.Add((expectedCount, waiter));
            return waiter.Task;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate) return now;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (gate) return now.UtcTicks;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
        DateTimeOffset target;
        lock (gate) target = now + delta;

        while (true)
        {
            ManualTimer? next = null;
            TimerCallback? callback = null;
            object? state = null;
            lock (gate)
            {
                foreach (var timer in timers)
                {
                    if (timer.DueAt is { } due && due <= target && (next == null || due < next.DueAt))
                        next = timer;
                }
                if (next == null)
                {
                    now = target;
                    return;
                }

                now = next.DueAt!.Value;
                callback = next.Callback;
                state = next.State;
                next.DueAt = next.Period is { } period && period != Timeout.InfiniteTimeSpan && period > TimeSpan.Zero
                    ? now + period
                    : null;
            }
            callback(state);
        }
    }

    void Register(ManualTimer timer)
    {
        List<TaskCompletionSource>? release = null;
        lock (gate)
        {
            if (!timers.Contains(timer))
                timers.Add(timer);
            int active = timers.Count(t => t.DueAt != null);
            for (int i = timerWaiters.Count - 1; i >= 0; i--)
            {
                if (active >= timerWaiters[i].Required)
                {
                    release ??= [];
                    release.Add(timerWaiters[i].Waiter);
                    timerWaiters.RemoveAt(i);
                }
            }
        }
        if (release != null)
        {
            foreach (var waiter in release)
                waiter.TrySetResult();
        }
    }

    void Unregister(ManualTimer timer)
    {
        lock (gate)
        {
            timers.Remove(timer);
            timer.DueAt = null;
        }
    }

    sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        bool disposed;
        internal TimerCallback Callback { get; } = callback;
        internal object? State { get; } = state;
        internal DateTimeOffset? DueAt;
        internal TimeSpan? Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool fireNow = false;
            lock (owner.gate)
            {
                if (disposed) return false;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    DueAt = null;
                    Period = null;
                    return true;
                }
                if (dueTime < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(dueTime));
                Period = period;
                if (dueTime == TimeSpan.Zero)
                {
                    DueAt = period != Timeout.InfiniteTimeSpan && period > TimeSpan.Zero
                        ? owner.now + period
                        : null;
                    fireNow = true;
                }
                else
                {
                    DueAt = owner.now + dueTime;
                    owner.Register(this);
                }
            }
            if (fireNow) Callback(State);
            return true;
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return;
                disposed = true;
                owner.Unregister(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
