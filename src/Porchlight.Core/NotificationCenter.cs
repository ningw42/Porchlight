using System.Runtime.ExceptionServices;

namespace Porchlight.Core;

/// <summary>Routes notifications synchronously on the owning UI thread.</summary>
public sealed class NotificationCenter : IAsyncDisposable
{
    readonly IInAppNotificationChannel inApp;
    readonly ISystemNotificationChannel? system;
    NotificationOptions options;
    readonly ActiveNotices cards;
    readonly ActiveNotices? toasts;
    readonly Queue<Action> deliveries = [];
    TerminalRef? viewed, cardViewed;
    bool foreground = true;
    bool draining;
    List<Exception>? failures;
    Task? disposal;

    /// <summary>The flag identifies a click from a background notification, regardless of current foreground state.</summary>
    public event Action<TerminalRef, bool>? Activated;

    public NotificationCenter(IInAppNotificationChannel inApp, ISystemNotificationChannel? system = null, NotificationOptions? options = null)
    {
        this.inApp = inApp;
        this.system = system;
        this.options = options ?? NotificationOptions.Default;
        cards = new(inApp.Withdraw, inApp.WithdrawAll);
        if (system != null) toasts = new(system.Withdraw, system.WithdrawAll);
        inApp.Activated += ActivateInApp;
        inApp.Dismissed += Dismiss;
        if (system != null) system.Activated += ActivateBackground;
    }

    public void SetOptions(NotificationOptions next)
    {
        if (disposal != null || next == options) return;
        var previous = options;
        options = next;
        if (!previous.Enabled) return;
        if (!next.Enabled)
        {
            Clear();
            return;
        }

        // Inspect the active targets at delivery time: a reentrant edit follows the whole batch.
        deliveries.Enqueue(() =>
        {
            WithdrawDisabled(cards);
            if (toasts != null) WithdrawDisabled(toasts);
        });
        Drain();

        void WithdrawDisabled(ActiveNotices active)
        {
            foreach (var (target, kind) in active.Targets)
            {
                if (disposal != null) return;
                if (previous.For(kind).Enabled && !next.For(kind).Enabled)
                    Deliver(() => active.Withdraw(target));
            }
        }
    }

    public void PreviewSound(NotificationSound sound)
    {
        if (!Enum.IsDefined(sound)) throw new ArgumentOutOfRangeException(nameof(sound));
        if (disposal != null || system == null || sound == NotificationSound.None) return;
        deliveries.Enqueue(() => system.Chime(sound));
        Drain();
    }

    bool Allowed(NotificationKind kind) => options.Enabled && options.For(kind).Enabled;

    public void SetPresence(bool appForeground, TerminalRef? viewed, IReadOnlyList<NotificationChange>? batch = null,
        IReadOnlySet<(TerminalRef Target, NotificationKind Kind)>? backlog = null)
    {
        if (disposal != null) return;
        // If activation overtook a queued catalog refresh, update the card silently. A subsequent
        // foreground arrival can announce; only delivery while away needs an OS mirror.
        bool announce = appForeground && foreground;
        foreground = appForeground;
        if (appForeground && toasts != null) deliveries.Enqueue(toasts.Clear);
        // A catalog drain has at most one edge per target. Remove resolved alerts before a
        // view change can reveal them; keep arrivals in their original priority order.
        if (batch != null)
            foreach (var change in batch)
                if (change.Notification is not { } notice || !Allowed(notice.Kind)) QueueWithdrawal(change.Target);
        deliveries.Enqueue(() =>
        {
            if (cardViewed == viewed) return;
            inApp.SetViewed(viewed);
            if (viewed != null) cards.Forget(viewed);
            cardViewed = viewed;
        });
        // Navigation withdraws the toast once; retrying a failed card update is not another navigation.
        if (this.viewed != viewed && viewed != null) QueueBackgroundWithdrawal(viewed);
        this.viewed = viewed;

        // Queue the entire catalog drain before calling out. Nested actions follow it in order.
        NotificationSound chime = NotificationSound.None;
        if (batch != null)
            foreach (var change in batch)
            {
                if (change.Notification is not { } notice || !Allowed(notice.Kind)) continue;
                var sound = options.For(notice.Kind).Sound;
                bool announceArrival = announce && notice.Target != viewed && backlog?.Contains((notice.Target, notice.Kind)) != true;
                deliveries.Enqueue(() => cards.Show(notice, () => inApp.Show(notice, announceArrival)));
                if (announceArrival && sound != NotificationSound.None &&
                    (chime == NotificationSound.None || notice.Kind == NotificationKind.NeedsInput))
                    chime = sound;
                if (!appForeground && system != null)
                    deliveries.Enqueue(() => toasts!.Show(notice, () => system.Show(notice, sound)));
            }
        if (system != null && chime != NotificationSound.None) deliveries.Enqueue(() => system.Chime(chime));
        Drain();
    }

    void QueueWithdrawal(TerminalRef target)
    {
        deliveries.Enqueue(() => cards.Withdraw(target));
        QueueBackgroundWithdrawal(target);
    }

    void QueueBackgroundWithdrawal(TerminalRef target)
    {
        if (toasts != null) deliveries.Enqueue(() => toasts.Withdraw(target));
    }

    // Channels can fail either before or after displaying a notice. Always track before
    // calling out, and forget only after a successful withdrawal or view change.
    sealed class ActiveNotices(Action<TerminalRef> withdraw, Action withdrawAll)
    {
        readonly Dictionary<TerminalRef, NotificationKind> targets = [];
        public IEnumerable<KeyValuePair<TerminalRef, NotificationKind>> Targets => targets;

        public void Show(AgentNotification notice, Action show)
        {
            bool replacing = targets.TryGetValue(notice.Target, out var old) && old != notice.Kind;
            targets[notice.Target] = notice.Kind;
            try { show(); }
            catch (Exception error) when (replacing)
            {
                // No way to know which kind survived. Retract the superseded target.
                try { Withdraw(notice.Target); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        public void Forget(TerminalRef target) => targets.Remove(target);

        public void Withdraw(TerminalRef target)
        {
            if (!targets.ContainsKey(target)) return;
            withdraw(target);
            targets.Remove(target);
        }

        public void Clear()
        {
            if (targets.Count == 0) return;
            withdrawAll();
            targets.Clear();
        }
    }

    public void Clear()
    {
        if (disposal != null) return;
        deliveries.Enqueue(cards.Clear);
        if (toasts != null) deliveries.Enqueue(toasts.Clear);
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

    void Deliver(Action action)
    {
        try { action(); }
        catch (Exception error) { (failures ??= []).Add(error); }
    }

    void Drain()
    {
        if (draining) return;
        draining = true;
        try
        {
            while (deliveries.TryDequeue(out var next)) Deliver(next);
            if (failures is [var failure]) ExceptionDispatchInfo.Throw(failure);
            if (failures != null) throw new AggregateException(failures);
        }
        finally { draining = false; failures = null; }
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
        var closeCard = Close(inApp, cards.Clear);
        var closeSystem = system == null ? Task.CompletedTask : Close(system, toasts!.Clear);
        await Task.WhenAll(closeCard, closeSystem);

        static async Task Close(IAsyncDisposable channel, Action withdrawAll)
        {
            try { withdrawAll(); }
            finally { await channel.DisposeAsync(); }
        }
    }
}
