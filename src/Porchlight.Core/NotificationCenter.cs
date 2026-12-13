namespace Porchlight.Core;

/// <summary>Routes notifications synchronously on the owning UI thread.</summary>
public sealed class NotificationCenter : IAsyncDisposable
{
    readonly INotificationChannel[] channels;
    readonly OrderedDictionary<TerminalRef, (AgentNotification Notification, ChannelScope Scope)> active = [];
    bool windowActive;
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

    public void Notify(AgentNotification notification)
    {
        if (disposal != null || (windowActive && watched == notification.Target)) return;
        var scope = windowActive ? ChannelScope.Foreground : ChannelScope.Background;
        // Replay background notices oldest first, including the latest update to each target.
        bool replacing = active.Remove(notification.Target, out var previous);
        active.Add(notification.Target, (notification, scope));
        foreach (var channel in channels)
        {
            if (channel.Scope == scope || channel.Scope == ChannelScope.Always) channel.Show(notification);
            else if (replacing && channel.Scope == previous.Scope) channel.Withdraw(notification.Target);
        }
    }

    public void Clear()
    {
        if (disposal != null) return;
        active.Clear();
        foreach (var channel in channels) channel.WithdrawAll();
    }

    public void Retract(TerminalRef target)
    {
        if (!active.Remove(target)) return;
        foreach (var channel in channels) channel.Withdraw(target);
    }

    public ValueTask DisposeAsync() => new(disposal ??= DisposeChannels());

    Task DisposeChannels()
    {
        active.Clear();
        foreach (var channel in channels)
        {
            channel.Activated -= OnActivated;
            channel.Dismissed -= Retract;
        }
        return Task.WhenAll(channels.Select(async channel =>
        {
            try { channel.WithdrawAll(); }
            finally { await channel.DisposeAsync(); }
        }));
    }

    void OnActivated(TerminalRef target)
    {
        Retract(target);
        Activated?.Invoke(target);
    }

    public void SetPresence(bool windowActive, TerminalRef? watched)
    {
        bool returning = !this.windowActive && windowActive;
        this.windowActive = windowActive;
        this.watched = watched;
        if (windowActive && watched != null) Retract(watched);
        if (!returning) return;

        foreach (var (notice, _) in active.Values.Where(entry => entry.Scope == ChannelScope.Background).ToArray())
        {
            active[notice.Target] = (notice, ChannelScope.Foreground);
            foreach (var channel in channels)
            {
                if (channel.Scope == ChannelScope.Background) channel.Withdraw(notice.Target);
                if (channel.Scope == ChannelScope.Foreground) channel.Show(notice);
            }
        }
    }
}
