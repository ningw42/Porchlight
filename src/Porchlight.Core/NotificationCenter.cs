namespace Porchlight.Core;

/// <summary>Routes notifications synchronously on the owning UI thread.</summary>
public sealed class NotificationCenter : IAsyncDisposable
{
    readonly INotificationChannel[] channels;
    readonly OrderedDictionary<TerminalRef, (AgentNotification Notification, ChannelScope Scope)> unresolvedByTarget = [];
    readonly Queue<Action> changes = [];
    bool routing, windowActive;
    TerminalRef? watched;
    Task? disposal;

    public event Action<TerminalRef>? Activated;

    public NotificationCenter(IEnumerable<INotificationChannel> channels)
    {
        this.channels = [.. channels];
        foreach (var channel in this.channels)
        {
            channel.Activated += OnActivated;
            channel.Dismissed += Retract;
        }
    }

    // Finish delivering one change to every channel before applying a nested channel or UI callback.
    void InOrder(Action change)
    {
        changes.Enqueue(change);
        if (routing) return;
        routing = true;
        try { while (changes.TryDequeue(out var next)) next(); }
        finally { routing = false; }
    }

    public void Notify(AgentNotification notification) => InOrder(() =>
    {
        if (disposal != null || (windowActive && watched == notification.Target)) return;
        var scope = windowActive ? ChannelScope.Foreground : ChannelScope.Background;
        // Replay background notices oldest first, including the latest update to each target.
        bool replacing = unresolvedByTarget.Remove(notification.Target, out var previous);
        unresolvedByTarget.Add(notification.Target, (notification, scope));
        foreach (var channel in channels)
        {
            if (channel.Scope == scope || channel.Scope == ChannelScope.Always) channel.Show(notification);
            else if (replacing && channel.Scope == previous.Scope) channel.Withdraw(notification.Target);
        }
    });

    public void Clear() => InOrder(() =>
    {
        if (disposal != null) return;
        unresolvedByTarget.Clear();
        foreach (var channel in channels) channel.WithdrawAll();
    });

    public void Retract(TerminalRef target) => InOrder(() => Withdraw(target));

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
            InOrder(() => cleanup.SetResult(DisposeChannels()));
        }
        return new(disposal);
    }

    async Task DisposeChannels()
    {
        unresolvedByTarget.Clear();
        foreach (var channel in channels)
        {
            channel.Activated -= OnActivated;
            channel.Dismissed -= Retract;
        }
        await Task.WhenAll(channels.Select(async channel =>
        {
            try { channel.WithdrawAll(); }
            finally { await channel.DisposeAsync(); }
        }));
    }

    void OnActivated(TerminalRef target) => InOrder(() =>
    {
        if (disposal != null) return;
        Withdraw(target);
        Activated?.Invoke(target);
    });

    public void SetPresence(bool windowActive, TerminalRef? watched) => InOrder(() =>
    {
        bool returning = !this.windowActive && windowActive;
        this.windowActive = windowActive;
        this.watched = watched;
        if (windowActive && watched != null) Withdraw(watched);
        if (!returning) return;

        foreach (var (notice, _) in unresolvedByTarget.Values.Where(entry => entry.Scope == ChannelScope.Background).ToArray())
        {
            unresolvedByTarget[notice.Target] = (notice, ChannelScope.Foreground);
            foreach (var channel in channels)
            {
                if (channel.Scope == ChannelScope.Background) channel.Withdraw(notice.Target);
                if (channel.Scope == ChannelScope.Foreground) channel.Show(notice);
            }
        }
    });
}
