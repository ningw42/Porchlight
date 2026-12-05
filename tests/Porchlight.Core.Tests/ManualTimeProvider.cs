namespace Porchlight.Core.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    readonly object gate = new();
    readonly List<ManualTimer> timers = [];
    readonly List<TaskCompletionSource> waiters = [];
    DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate) return now;
    }

    public Task WaitForActiveTimerAsync()
    {
        lock (gate)
        {
            if (timers.Any(t => t.DueAt != null))
                return Task.CompletedTask;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add(waiter);
            return waiter.Task;
        }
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
                next.DueAt = null;
            }
            next.Callback(next.State);
        }
    }

    void Register(ManualTimer timer)
    {
        List<TaskCompletionSource>? release = null;
        lock (gate)
        {
            if (!timers.Contains(timer)) timers.Add(timer);
            if (waiters.Count > 0)
            {
                release = [.. waiters];
                waiters.Clear();
            }
        }
        if (release != null)
        {
            foreach (var waiter in release) waiter.TrySetResult();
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

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (disposed) return false;
                if (dueTime == Timeout.InfiniteTimeSpan) { DueAt = null; return true; }
                DueAt = owner.now + dueTime;
            }
            owner.Register(this);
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
