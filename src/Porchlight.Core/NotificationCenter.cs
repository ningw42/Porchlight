using System.Runtime.ExceptionServices;

namespace Porchlight.Core;

/// <summary>Routes notifications synchronously on the owning UI thread.</summary>
public sealed class NotificationCenter : IAsyncDisposable
{
    readonly INotificationChannel[] channels;
    readonly List<Action> unsubscribe = [];
    readonly OrderedDictionary<TerminalRef, (AgentNotification Notification, ChannelScope Scope)> unresolvedByTarget = [];
    readonly Queue<Action> changes = [];
    bool draining, windowActive;
    TerminalRef? watched;
    Task? disposal;

    public event Action<TerminalRef, ChannelScope>? Activated;

    public NotificationCenter(IEnumerable<INotificationChannel> channels)
    {
        this.channels = [.. channels];
        foreach (var channel in this.channels)
        {
            void Activate(TerminalRef target) => OnActivated(target, channel.Scope);
            channel.Activated += Activate;
            channel.Dismissed += Retract;
            unsubscribe.Add(() => { channel.Activated -= Activate; channel.Dismissed -= Retract; });
        }
    }

    void EnqueueIfLive(Action change)
    {
        if (disposal != null) return;
        changes.Enqueue(change);
        Drain();
    }

    void Drain()
    {
        if (draining) return;
        draining = true;
        List<Exception>? failures = null;
        try
        {
            while (changes.TryDequeue(out var next))
            {
                try { next(); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
        }
        finally { draining = false; }
        if (failures is [var failure]) ExceptionDispatchInfo.Throw(failure);
        if (failures != null) throw new AggregateException(failures);
    }

    public void Notify(AgentNotification notification) => EnqueueIfLive(() => Show(notification));

    void Show(AgentNotification notification)
    {
        if (windowActive && watched == notification.Target) return;
        var scope = windowActive ? ChannelScope.Foreground : ChannelScope.Background;
        // Replay background notices oldest first, including the latest update to each target.
        bool replacing = unresolvedByTarget.Remove(notification.Target, out var previous);
        unresolvedByTarget.Add(notification.Target, (notification, scope));
        foreach (var channel in channels)
        {
            if (channel.Scope == scope || channel.Scope == ChannelScope.Always) channel.Show(notification);
            else if (replacing && channel.Scope == previous.Scope) channel.Withdraw(notification.Target);
        }
    }

    public void Clear() => EnqueueIfLive(() =>
    {
        unresolvedByTarget.Clear();
        foreach (var channel in channels) channel.WithdrawAll();
    });

    public void Retract(TerminalRef target) => EnqueueIfLive(() => Withdraw(target));

    void Withdraw(TerminalRef target)
    {
        if (!unresolvedByTarget.Remove(target)) return;
        foreach (var channel in channels) channel.Withdraw(target);
    }

    public ValueTask DisposeAsync()
    {
        if (disposal == null)
        {
            // Publish one completion before any channel can reenter during cleanup.
            var cleanup = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = cleanup.Task.Unwrap();
            changes.Clear();
            changes.Enqueue(() => cleanup.SetResult(DisposeChannels()));
            Drain();
        }
        return new(disposal);
    }

    async Task DisposeChannels()
    {
        unresolvedByTarget.Clear();
        foreach (var detach in unsubscribe) detach();
        unsubscribe.Clear();
        await Task.WhenAll(channels.Select(async channel =>
        {
            try { channel.WithdrawAll(); }
            finally { await channel.DisposeAsync(); }
        }));
    }

    void OnActivated(TerminalRef target, ChannelScope scope) => EnqueueIfLive(() =>
    {
        Withdraw(target);
        Activated?.Invoke(target, scope);
    });

    public void SetPresence(bool windowActive, TerminalRef? watched, IReadOnlyList<NotificationChange>? pending = null)
    {
        if (disposal != null) return;
        // Queue the complete drain before calling any channel: a failed delivery cannot drop later edges.
        changes.Enqueue(() => UpdatePresence(windowActive, watched, pending));
        if (pending != null)
            foreach (var change in pending)
                changes.Enqueue(change.Notification is { } notice ? () => Show(notice) : () => Withdraw(change.Target));
        Drain();
    }

    void UpdatePresence(bool windowActive, TerminalRef? watched, IReadOnlyList<NotificationChange>? pending)
    {
        bool returning = !this.windowActive && windowActive;
        this.windowActive = windowActive;
        this.watched = watched;
        if (windowActive && watched != null) Withdraw(watched);
        if (!returning) return;

        // The reader can resolve or replace an alert before its UI callback. Don't announce the stale version.
        var superseded = pending is { Count: > 0 } ? pending.Select(c => c.Target).ToHashSet() : null;
        foreach (var (notice, _) in unresolvedByTarget.Values.Where(entry => entry.Scope == ChannelScope.Background).ToArray())
        {
            if (superseded?.Contains(notice.Target) == true) continue;
            unresolvedByTarget[notice.Target] = (notice, ChannelScope.Foreground);
            foreach (var channel in channels)
            {
                if (channel.Scope == ChannelScope.Background) channel.Withdraw(notice.Target);
                if (channel.Scope == ChannelScope.Foreground) channel.Show(notice);
            }
        }
    }
}
