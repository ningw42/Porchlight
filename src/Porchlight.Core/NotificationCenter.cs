using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

/// <summary>Routes notifications synchronously on the owning UI thread.</summary>
public sealed class NotificationCenter : IAsyncDisposable
{
    public const string StaleSessionNotice = "That terminal is no longer available.";
    readonly IMultiplexer multiplexer;
    readonly IInAppNotificationChannel inApp;
    readonly ISystemNotificationChannel? system;
    readonly Action<Action>? postTurn;
    NotificationOptions rules;
    WindowPresence? presence;
    bool foreground = true;
    Action? settling;
    SnapshotCursor? startup;
    HashSet<(TerminalSessionId, AttentionKind)>? backlog;

    readonly List<AgentAttention> newestFirst = [];
    readonly Dictionary<TerminalSessionId, AttentionKind> toasts = [];
    TerminalSessionId? viewed;
    readonly Queue<Action> deliveries = [];
    bool draining, renderPending, ended;
    Task? disposal;
    List<Exception>? failures;

    public event Action<NotificationActivation>? Activated;

    public NotificationCenter(IMultiplexer multiplexer, IInAppNotificationChannel inApp,
        ISystemNotificationChannel? system = null, NotificationOptions? options = null, Action<Action>? postTurn = null)
    {
        this.multiplexer = multiplexer;
        this.inApp = inApp;
        this.system = system;
        this.postTurn = postTurn;
        rules = options ?? NotificationOptions.Default;
        inApp.Activated += ActivateInApp;
        inApp.Dismissed += Dismiss;
        if (system != null) system.Activated += ActivateBackground;
    }

    public static NotificationCenter Deferred(IMultiplexer multiplexer, IInAppNotificationChannel inApp,
        ISystemNotificationChannel? system, Action<Action> postTurn) =>
        new(multiplexer, inApp, system, postTurn: postTurn) { startup = multiplexer.OpenCursor() };

    public void SuspendWatch()
    {
        if (!ended) multiplexer.Watch(null);
    }

    void Seal()
    {
        ended = true;
        settling = null;
        startup = null;
        backlog = null;
        multiplexer.Watch(null);
    }

    bool StopIfEnded()
    {
        if (ended) return true;
        if (multiplexer.CurrentSnapshot.Connection != ConnectionState.Ended) return false;
        Seal();
        Enqueue(() =>
        {
            Attempt(ClearToasts);
            newestFirst.Clear();
            Render([]);
        });
        return true;
    }

    public void Sync(WindowPresence presence)
    {
        if (ended)
        {
            // A failed clear is still owed, but a sealed center never pulls again.
            if (disposal == null && (renderPending || toasts.Count != 0)) Enqueue(() =>
            {
                if (presence.AppForeground) Attempt(ClearToasts);
                if (renderPending) Render([]);
            });
            return;
        }
        if (StopIfEnded()) return;
        multiplexer.Watch(presence.WatchedPane);
        var previous = this.presence;
        this.presence = presence;
        if (presence.AppForeground) settling = null;
        else if (postTurn != null && settling == null && previous != null &&
            ((previous.MainActive && !presence.MainActive) || (previous.AuxiliaryActive && !presence.AuxiliaryActive)))
        {
            // WinUI deactivates one window before activating another. A foreground
            // handoff cancels this turn, even if another deactivation follows it.
            Action? resume = null;
            resume = () =>
            {
                if (settling != resume) return;
                settling = null;
                if (!StopIfEnded()) Route(this.presence);
            };
            postTurn(settling = resume);
            return;
        }
        if (settling == null) Route(presence);
    }

    void FoldStartup(bool appForeground)
    {
        // On return, include a publication whose repaint activation overtook. Once
        // foreground, even a single intervening resolution breaks continuity.
        bool away = !foreground || !appForeground;
        while (startup!.TryAdvance(out var next))
            if (!away) backlog?.IntersectWith(Attention(next));
        if (away) backlog = Attention(startup.Current).ToHashSet();

        static IEnumerable<(TerminalSessionId, AttentionKind)> Attention(MultiplexerSnapshot snapshot)
        {
            foreach (var agent in snapshot.Agents)
                if (agent.AttentionKind is { } kind) yield return (agent.SessionId, kind);
        }
    }

    public void SetOptions(NotificationOptions next)
    {
        if (StopIfEnded()) return;
        var previous = rules;
        rules = next;
        if (startup != null)
        {
            FoldStartup(foreground);
            startup = null;
            if (settling == null) Route(presence ?? new(true, false, false, false, null));
            return;
        }
        if (previous == next || !previous.Enabled) return;
        Enqueue(() =>
        {
            if (ended) return;
            if (!next.Enabled) Attempt(ClearToasts);
            else foreach (var (id, kind) in toasts)
                if (!next.For(kind).Enabled) Attempt(() => WithdrawToast(id));
            if (newestFirst.RemoveAll(n => !next.Enabled || !next.For(n.Kind).Enabled) > 0) Render([]);
        });
    }

    public void PreviewSound(NotificationSound sound)
    {
        if (!Enum.IsDefined(sound)) throw new ArgumentOutOfRangeException(nameof(sound));
        if (disposal == null && system != null && sound != NotificationSound.None) Enqueue(() => system.Chime(sound));
    }

    void Route(WindowPresence presence)
    {
        bool announce = foreground && presence.AppForeground;
        if (startup != null) FoldStartup(presence.AppForeground);
        foreground = presence.AppForeground;
        if (startup != null) return;

        // Pull synchronously after Watch. Nested calls capture their own batch and
        // rules now, but can't interrupt any channel in the current delivery.
        var batch = multiplexer.DrainAttention();
        var options = rules;
        var silent = backlog;
        backlog = null;
        Enqueue(() =>
        {
            if (ended) return;
            if (presence.AppForeground) Attempt(ClearToasts);
            if (batch.IsEmpty && viewed == presence.ViewedPane && !renderPending) return;
            var arrivals = ApplyChanges(batch, presence.ViewedPane, options);
            var announcements = ImmutableArray.CreateBuilder<AgentAttention>();
            var sound = NotificationSound.None;
            foreach (var notice in arrivals)
            {
                if (!announce || notice.SessionId == viewed || silent?.Contains((notice.SessionId, notice.Kind)) == true) continue;
                announcements.Add(notice);
                var candidate = options.For(notice.Kind).Sound;
                if (candidate != NotificationSound.None && (sound == NotificationSound.None || notice.Kind == AttentionKind.NeedsInput))
                    sound = candidate;
            }
            if (ended) return;
            Attempt(() => Render(announcements.ToImmutable()));
            if (system == null || ended) return;
            if (!presence.AppForeground)
                foreach (var notice in arrivals)
                {
                    if (ended) return;
                    Attempt(() => ShowToast(notice, options.For(notice.Kind).Sound));
                }
            if (sound != NotificationSound.None) system.Chime(sound);
        });
    }

    List<AgentAttention> ApplyChanges(ImmutableArray<AttentionChange> batch, TerminalSessionId? pane, NotificationOptions options)
    {
        // Resolve before revealing hidden cards. A retraction and navigation to
        // the same pane share one withdrawal, even if the OS rejects it.
        var newlyViewed = viewed == pane ? null : pane;
        var arrivals = new List<AgentAttention>();
        foreach (var change in batch)
        {
            if (change is AttentionChange.Raised(var notice) && options.Enabled && options.For(notice.Kind).Enabled)
                arrivals.Add(notice);
            else
            {
                Withdraw(change.SessionId);
                if (newlyViewed == change.SessionId) newlyViewed = null;
            }
        }
        if (newlyViewed is { } id) Withdraw(id);
        viewed = pane;
        foreach (var notice in arrivals)
        {
            newestFirst.RemoveAll(n => n.SessionId == notice.SessionId);
            newestFirst.Insert(0, notice);
        }
        return arrivals;
    }

    void Render(ImmutableArray<AgentAttention> announcements)
    {
        var visible = newestFirst.Where(n => n.SessionId != viewed).ToArray();
        var top = visible.FirstOrDefault(n => n.Kind == AttentionKind.NeedsInput) ?? visible.FirstOrDefault();
        renderPending = true;
        inApp.Render(top == null ? null : new(top, visible.Length - 1), announcements);
        renderPending = false;
    }

    void ShowToast(AgentAttention notice, NotificationSound sound)
    {
        var id = notice.SessionId;
        bool replacing = toasts.ContainsKey(id);
        toasts[id] = notice.Kind;
        try { system!.Show(SystemAgentNotice.From(notice), sound); }
        catch (Exception error) when (replacing)
        {
            // Failure may precede or follow display. Neither toast is safe to leave behind.
            (failures ??= []).Add(error);
            WithdrawToast(id);
        }
    }

    void Withdraw(TerminalSessionId id)
    {
        newestFirst.RemoveAll(n => n.SessionId == id);
        Attempt(() => WithdrawToast(id));
    }

    void WithdrawToast(TerminalSessionId id)
    {
        if (!toasts.ContainsKey(id)) return;
        system!.Withdraw(id);
        toasts.Remove(id);
    }

    void ClearToasts()
    {
        if (toasts.Count == 0) return;
        system!.WithdrawAll();
        toasts.Clear();
    }

    void Dismiss(AgentAttention notice) => Enqueue(() =>
    {
        if (!newestFirst.Any(n => ReferenceEquals(n, notice))) return;
        Withdraw(notice.SessionId);
        Render([]);
    });

    void ActivateInApp(TerminalSessionId id) => Activate(id, false);
    void ActivateBackground(TerminalSessionId id) => Activate(id, true);

    void Activate(TerminalSessionId id, bool fromBackground) => Enqueue(() =>
    {
        Withdraw(id);
        Attempt(() => Render([]));
        if (disposal != null) return;
        var snapshot = multiplexer.CurrentSnapshot;
        Activated?.Invoke(snapshot.Connection == ConnectionState.Connected && snapshot.FindPlacement(id) != null
            ? new NotificationActivation.Navigate(id, fromBackground)
            : new NotificationActivation.Unavailable(StaleSessionNotice, fromBackground));
    });

    void Attempt(Action action)
    {
        try { action(); }
        catch (Exception error) { (failures ??= []).Add(error); }
    }

    void Enqueue(Action action)
    {
        deliveries.Enqueue(action);
        if (draining) return;
        draining = true;
        try
        {
            while (deliveries.TryDequeue(out var next)) Attempt(next);
            if (failures is [var failure]) ExceptionDispatchInfo.Throw(failure);
            if (failures != null) throw new AggregateException(failures);
        }
        finally { draining = false; failures = null; }
    }

    public ValueTask DisposeAsync()
    {
        if (disposal == null)
        {
            // Publish one completion before any callback can reenter during cleanup.
            var cleanup = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = cleanup.Task.Unwrap();
            inApp.Activated -= ActivateInApp;
            inApp.Dismissed -= Dismiss;
            if (system != null) system.Activated -= ActivateBackground;
            if (!ended) Seal();
            deliveries.Clear();
            Enqueue(() => cleanup.SetResult(DisposeChannels()));
        }
        return new(disposal);
    }

    async Task DisposeChannels()
    {
        newestFirst.Clear();
        var closeCard = Close(inApp, () => Render([]));
        var closeSystem = system == null ? Task.CompletedTask : Close(system, ClearToasts);
        var both = Task.WhenAll(closeCard, closeSystem);
        try { await both; }
        catch when (both.Exception is { InnerExceptions.Count: > 1 } errors) { throw errors; }

        static async Task Close(IAsyncDisposable channel, Action clear)
        {
            try { clear(); }
            finally { await channel.DisposeAsync(); }
        }
    }
}
