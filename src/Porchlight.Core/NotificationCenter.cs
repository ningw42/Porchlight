using System.Runtime.ExceptionServices;

namespace Porchlight.Core;

/// <summary>Routes notifications synchronously on the owning UI thread.</summary>
public sealed class NotificationCenter : IAsyncDisposable
{
    readonly IInAppNotificationChannel inApp;
    readonly ISystemNotificationChannel? system;
    readonly HashSet<TerminalRef> backgroundTargets = [];
    readonly Queue<Action> deliveries = [];
    TerminalRef? viewed, cardViewed;
    bool foreground = true;
    bool draining;
    Task? disposal;

    /// <summary>The flag identifies a click from a background notification, regardless of current foreground state.</summary>
    public event Action<TerminalRef, bool>? Activated;

    public NotificationCenter(IInAppNotificationChannel inApp, ISystemNotificationChannel? system = null)
    {
        this.inApp = inApp;
        this.system = system;
        inApp.Activated += ActivateInApp;
        inApp.Dismissed += Dismiss;
        if (system != null) system.Activated += ActivateBackground;
    }

    public void SetPresence(bool appForeground, TerminalRef? viewed, IReadOnlyList<NotificationChange>? batch = null)
    {
        if (disposal != null) return;
        // If activation overtook a queued catalog refresh, update the card silently. A subsequent
        // foreground arrival can announce; only delivery while away needs an OS mirror.
        bool announce = appForeground && foreground;
        foreground = appForeground;
        if (appForeground) deliveries.Enqueue(ClearBackground);
        // A catalog drain has at most one edge per target. Remove resolved alerts before a
        // view change can reveal them; keep arrivals in their original priority order.
        if (batch != null)
            foreach (var change in batch)
                if (change.Notification == null) QueueWithdrawal(change.Target);
        deliveries.Enqueue(() =>
        {
            if (cardViewed == viewed) return;
            inApp.SetViewed(viewed);
            cardViewed = viewed;
        });
        // Navigation withdraws the toast once; retrying a failed card update is not another navigation.
        if (this.viewed != viewed && viewed != null) QueueBackgroundWithdrawal(viewed);
        this.viewed = viewed;

        // Queue the entire catalog drain before calling out. Nested actions follow it in order.
        NotificationKind? chime = null;
        if (batch != null)
            foreach (var change in batch)
            {
                if (change.Notification is not { } notice) continue;
                bool announceArrival = announce && notice.Target != viewed;
                deliveries.Enqueue(() => inApp.Show(notice, announceArrival));
                if (announceArrival && (chime == null || notice.Kind == NotificationKind.NeedsInput))
                    chime = notice.Kind;
                if (!appForeground && system != null) deliveries.Enqueue(() =>
                {
                    // A channel may post the toast before it reports a delivery failure.
                    backgroundTargets.Add(notice.Target);
                    system.Show(notice);
                });
            }
        if (system != null && chime is { } kind) deliveries.Enqueue(() => system.Chime(kind));
        Drain();
    }

    void QueueWithdrawal(TerminalRef target)
    {
        deliveries.Enqueue(() => inApp.Withdraw(target));
        QueueBackgroundWithdrawal(target);
    }

    void QueueBackgroundWithdrawal(TerminalRef target)
    {
        if (system != null) deliveries.Enqueue(() =>
        {
            if (!backgroundTargets.Contains(target)) return;
            system.Withdraw(target);
            backgroundTargets.Remove(target);
        });
    }

    void ClearBackground()
    {
        if (backgroundTargets.Count == 0) return;
        system!.WithdrawAll();
        backgroundTargets.Clear();
    }

    public void Clear()
    {
        if (disposal != null) return;
        deliveries.Enqueue(inApp.WithdrawAll);
        deliveries.Enqueue(ClearBackground);
        Drain();
    }

    void ActivateInApp(TerminalRef target) => Activate(target, fromBackground: false);
    void ActivateBackground(TerminalRef target) => Activate(target, fromBackground: true);

    void Activate(TerminalRef target, bool fromBackground)
    {
        if (disposal != null) return;
        QueueWithdrawal(target);
        deliveries.Enqueue(() => Activated?.Invoke(target, fromBackground));
        Drain();
    }

    void Dismiss(TerminalRef target)
    {
        if (disposal != null) return;
        QueueWithdrawal(target);
        Drain();
    }

    void Drain()
    {
        if (draining) return;
        draining = true;
        List<Exception>? failures = null;
        try
        {
            while (deliveries.TryDequeue(out var next))
            {
                try { next(); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
        }
        finally { draining = false; }
        if (failures is [var failure]) ExceptionDispatchInfo.Throw(failure);
        if (failures != null) throw new AggregateException(failures);
    }

    public ValueTask DisposeAsync()
    {
        if (disposal == null)
        {
            // Publish one completion before any channel can reenter during cleanup.
            var cleanup = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = cleanup.Task.Unwrap();
            deliveries.Clear();
            deliveries.Enqueue(() => cleanup.SetResult(DisposeChannels()));
            Drain();
        }
        return new(disposal);
    }

    async Task DisposeChannels()
    {
        inApp.Activated -= ActivateInApp;
        inApp.Dismissed -= Dismiss;
        if (system != null) system.Activated -= ActivateBackground;
        var closeCard = Close(inApp, inApp.WithdrawAll);
        var closeSystem = system == null ? Task.CompletedTask : Close(system, ClearBackground);
        await Task.WhenAll(closeCard, closeSystem);

        static async Task Close(IAsyncDisposable channel, Action withdrawAll)
        {
            try { withdrawAll(); }
            finally { await channel.DisposeAsync(); }
        }
    }
}
