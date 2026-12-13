using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class NotificationCenterTests
{
    static readonly AgentNotification Done = new(new("local", "t1"), NotificationKind.Done, null, "Agent", "Local", "Work", "Terminal");
    static readonly AgentNotification Remote = Done with { Target = new("remote", "t1") };
    static NotificationChange Arrival(AgentNotification n) => new(n.Target, n);
    readonly Card card = new();
    readonly Toasts toasts = new();
    readonly NotificationCenter center;

    public NotificationCenterTests() => center = new(card, toasts);

    [TestMethod]
    [DataRow(true, true, false, false)]
    [DataRow(true, false, true, false)]
    [DataRow(false, true, false, true)]
    [DataRow(false, false, true, true)]
    public void ArrivalRoutesByForegroundAndExactViewedTerminal(bool foreground, bool viewed, bool showCard, bool showToast)
    {
        var pane = viewed ? Done.Target : Remote.Target;
        center.SetPresence(foreground, pane, [Arrival(Done)]);
        if (showCard) Assert.AreEqual((Done, foreground), card.Shown.Single()); else Assert.IsEmpty(card.Shown);
        if (showToast) Assert.AreEqual(Done, toasts.Shown.Single()); else Assert.IsEmpty(toasts.Shown);

        center.SetPresence(foreground, pane); // A repaint is not navigation to the already rendered pane.
        Assert.AreEqual(showToast, toasts.Visible.Contains(Done.Target));
        center.SetPresence(true, pane);
        Assert.IsEmpty(toasts.Visible);
        Assert.AreEqual(showToast ? 1 : 0, toasts.Clears);
        Assert.HasCount(showCard ? 1 : 0, card.Shown);
    }

    [TestMethod]
    public void ReturningLeavesTheLiveCardAloneAndOnlyClearsActiveToastsOnce()
    {
        var prompt = Done with { Kind = NotificationKind.NeedsInput };
        center.SetPresence(true, null, [Arrival(Done)]);
        center.SetPresence(false, null);
        center.SetPresence(false, null, [Arrival(Remote), Arrival(prompt)]);
        center.SetPresence(true, null);
        center.SetPresence(false, null);
        center.SetPresence(true, null);

        CollectionAssert.AreEqual(new[] { (Done, true), (Remote, false), (prompt, false) }, card.Shown);
        Assert.IsEmpty(card.Withdrawals);
        CollectionAssert.AreEqual(new[] { Remote, prompt }, toasts.Shown);
        Assert.IsEmpty(toasts.Withdrawals);
        Assert.AreEqual(1, toasts.Clears);
    }

    [TestMethod]
    public void AnArrivalAlreadyWaitingWhenActivationOvertakesTheCatalogRefreshStaysSilent()
    {
        center.SetPresence(false, null);
        center.SetPresence(true, null, [Arrival(Done)]);
        Assert.AreEqual((Done, false), card.Shown.Single());
        Assert.IsEmpty(toasts.Visible);
        center.SetPresence(true, null, [Arrival(Remote)]);
        Assert.AreEqual((Remote, true), card.Shown.Last());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FailedCardViewIsRetriedWithoutWithdrawingTheViewedPanesNewToast(bool retryFromCallback)
    {
        card.OnSetViewed = () =>
        {
            card.OnSetViewed = null;
            if (retryFromCallback) center.SetPresence(false, Done.Target);
            throw new InvalidOperationException("card busy");
        };
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(false, Done.Target, [Arrival(Done)]));
        if (retryFromCallback) Assert.IsEmpty(card.Visible);
        center.SetPresence(false, Done.Target);
        center.SetPresence(false, Done.Target);
        Assert.IsEmpty(card.Visible);
        CollectionAssert.AreEqual(new[] { Done.Target, Done.Target }, card.Views);
        Assert.AreEqual(Done.Target, toasts.Visible.Single());
    }

    [TestMethod]
    public void LeavingAReadyPaneRevealsItsHiddenAlertSilentlyUnlessRetractedInTheSameBatch()
    {
        center.SetPresence(false, Done.Target, [Arrival(Done)]);
        center.SetPresence(false, Done.Target);
        Assert.IsEmpty(card.Shown);
        center.SetPresence(false, Remote.Target);
        Assert.AreEqual((Done, false), card.Shown.Single());
        center.SetPresence(false, Remote.Target, [Arrival(Remote)]);
        center.SetPresence(false, null, [new(Remote.Target, null)]);
        center.SetPresence(false, null);
        Assert.AreEqual((Done, false), card.Shown.Single()); // Remote must never have been visible, even transiently.
        CollectionAssert.AreEqual(new TerminalRef?[] { Done.Target, Remote.Target, null }, card.Views);
        Assert.AreEqual(Done.Target, toasts.Visible.Single());
    }

    [TestMethod]
    public void BecomingViewedInTheBackgroundRetractsOnlyThatTerminalFromBothChannels()
    {
        center.SetPresence(false, null, [Arrival(Done), Arrival(Remote)]);
        center.SetPresence(false, Remote.Target);
        center.SetPresence(false, Remote.Target);
        Assert.AreEqual(Done.Target, card.Visible.Single());
        Assert.AreEqual(Done.Target, toasts.Visible.Single());
        Assert.AreEqual(Remote.Target, toasts.Withdrawals.Single());
        Assert.AreEqual(0, toasts.Clears);
    }

    [TestMethod]
    public void DismissalAndRetractionDoNotNavigateOrWithdrawAnInactiveToast()
    {
        center.Activated += (_, _) => Assert.Fail("Only a click navigates.");
        center.SetPresence(false, null, [Arrival(Done), Arrival(Remote)]);
        card.Dismiss(Done.Target);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.AreEqual(Remote.Target, toasts.Visible.Single());
        center.SetPresence(false, null, [new(Done.Target, null), new(Remote.Target, null)]);
        center.SetPresence(true, null);
        center.Clear();
        CollectionAssert.AreEqual(new[] { Done.Target, Remote.Target }, toasts.Withdrawals);
        Assert.AreEqual(0, toasts.Clears);
        Assert.IsEmpty(card.Visible);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ClickWithdrawsBeforeNavigatingToTheExactTerminal(bool fromBackground)
    {
        center.SetPresence(false, null, [Arrival(Done), Arrival(Remote)]);
        List<(TerminalRef, bool)> clicks = [];
        center.Activated += (target, source) =>
        {
            Assert.AreEqual(Done.Target, card.Visible.Single());
            Assert.AreEqual(Done.Target, toasts.Visible.Single());
            clicks.Add((target, source));
        };
        (fromBackground ? (Channel)toasts : card).Activate(Remote.Target);
        Assert.AreEqual((Remote.Target, fromBackground), clicks.Single());
    }

    [TestMethod]
    public void DelayedToastClickAfterReturningStillNavigatesWithoutAnotherOsWithdrawal()
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        center.SetPresence(true, null);
        List<(TerminalRef, bool)> clicks = [];
        center.Activated += (target, source) => clicks.Add((target, source));
        toasts.Activate(Done.Target);
        Assert.AreEqual((Done.Target, true), clicks.Single());
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(toasts.Withdrawals);
    }

    [TestMethod]
    public void DisconnectClearsBothChannelsAndReconnectDoesNotReplay()
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        center.Clear();
        center.SetPresence(true, null);
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(toasts.Visible);
        Assert.HasCount(1, card.Shown);
        Assert.AreEqual(1, toasts.Clears);
    }

    [TestMethod]
    public async Task SilentCardsWorkWithoutABackgroundChannel()
    {
        var onlyCard = new Card();
        await using var local = new NotificationCenter(onlyCard);
        local.SetPresence(false, null, [Arrival(Done)]);
        local.SetPresence(true, null);
        Assert.AreEqual((Done, false), onlyCard.Shown.Single());
    }

    [TestMethod]
    public void ReentrantPresenceAndDismissalFollowTheWholeCatalogBatch()
    {
        card.OnShow = notice =>
        {
            if (notice != Done) return;
            center.SetPresence(true, null);
            center.SetPresence(true, null, [Arrival(Remote)]);
            card.Dismiss(Done.Target);
        };
        center.SetPresence(false, null, [Arrival(Done), Arrival(Remote)]);
        CollectionAssert.AreEqual(new[] { (Done, false), (Remote, false), (Remote, true) }, card.Shown);
        CollectionAssert.AreEqual(new[] { Done, Remote }, toasts.Shown);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.IsEmpty(toasts.Visible);
        Assert.IsEmpty(toasts.Withdrawals);
    }

    [TestMethod]
    public void ChannelFailuresDoNotSkipTheMirrorOrLaterEdges()
    {
        var first = new InvalidOperationException("card failed");
        var second = new InvalidOperationException("toast failed");
        var resolved = Done with { Target = new("local", "resolved") };
        center.SetPresence(false, null, [Arrival(resolved)]);
        card.OnShow = n => { if (n == Done) throw first; };
        toasts.OnShow = n => { if (n == Done) throw second; };
        var errors = Assert.ThrowsExactly<AggregateException>(() => center.SetPresence(false, null,
            [Arrival(Done), new(resolved.Target, null), Arrival(Remote)]));
        CollectionAssert.AreEqual(new[] { first, second }, errors.InnerExceptions);
        CollectionAssert.AreEquivalent(new[] { Done.Target, Remote.Target }, card.Visible.ToArray());
        CollectionAssert.AreEquivalent(new[] { Done.Target, Remote.Target }, toasts.Visible.ToArray());
    }

    [TestMethod]
    public async Task AFailedWithdrawalRemainsEligibleForReturnAndShutdownCleanup()
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        toasts.OnWithdraw = () => throw new InvalidOperationException("toast busy");
        Assert.ThrowsExactly<InvalidOperationException>(() => card.Dismiss(Done.Target));
        Assert.IsEmpty(card.Visible);
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(true, null));
        Assert.AreEqual(Done.Target, toasts.Visible.Single());

        toasts.OnWithdraw = null;
        await center.DisposeAsync();
        Assert.IsEmpty(toasts.Visible);
        Assert.AreEqual(1, toasts.Disposals);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FailedShutdownWithdrawalStillDisposesBothChannels(bool cardFails)
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        var error = new InvalidOperationException("failed to clear");
        (cardFails ? (Channel)card : toasts).OnWithdraw = () => throw error;
        var first = center.DisposeAsync().AsTask();
        Assert.AreSame(first, center.DisposeAsync().AsTask());
        Assert.AreSame(error, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first));
        Assert.AreEqual(1, card.Disposals);
        Assert.AreEqual(1, toasts.Disposals);
        Assert.IsEmpty((cardFails ? (Channel)toasts : card).Visible);
    }

    [TestMethod]
    public async Task ReentrantShutdownDiscardsQueuedWorkAndSharesOneCompletionEvenAfterAFailure()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new InvalidOperationException("toast failed");
        Task? fromShow = null, fromCleanup = null;
        center.Activated += (_, _) => Assert.Fail("A closing center must not navigate.");
        toasts.OnShow = n =>
        {
            card.Activate(n.Target);
            fromShow = center.DisposeAsync().AsTask();
            throw error;
        };
        card.OnDispose = () => fromCleanup = center.DisposeAsync().AsTask();
        toasts.Cleanup = release.Task;
        Assert.AreSame(error, Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(false, null,
            [Arrival(Done), Arrival(Remote)])));
        var completion = center.DisposeAsync().AsTask();
        Assert.AreSame(completion, fromShow);
        Assert.AreSame(completion, fromCleanup);
        Assert.IsFalse(completion.IsCompleted);
        toasts.Activate(Done.Target);
        release.SetResult();
        await completion;
        await center.DisposeAsync();
        Assert.AreEqual(Done, toasts.Shown.Single());
        foreach (var channel in new Channel[] { card, toasts })
        {
            Assert.IsEmpty(channel.Visible);
            Assert.IsEmpty(channel.Withdrawals);
            Assert.AreEqual(1, channel.Clears);
            Assert.AreEqual(1, channel.Disposals);
        }
    }

    [TestMethod]
    public async Task NoBackgroundDeliveryMeansNoBackgroundWithdrawalEvenOnShutdown()
    {
        center.SetPresence(true, null, [Arrival(Done)]);
        center.SetPresence(true, Done.Target);
        center.Clear();
        await center.DisposeAsync();
        Assert.IsEmpty(toasts.Shown);
        Assert.IsEmpty(toasts.Withdrawals);
        Assert.AreEqual(0, toasts.Clears);
        Assert.AreEqual(1, toasts.Disposals);
    }

    abstract class Channel
    {
        public event Action<TerminalRef>? Activated;
        public void Activate(TerminalRef target) => Activated?.Invoke(target);
        public HashSet<TerminalRef> Visible { get; } = [];
        public List<TerminalRef> Withdrawals { get; } = [];
        public Action<AgentNotification>? OnShow { get; set; }
        public Action? OnWithdraw { get; set; }
        public virtual void Withdraw(TerminalRef target) { OnWithdraw?.Invoke(); Withdrawals.Add(target); Visible.Remove(target); }
        public int Clears { get; private set; }
        public virtual void WithdrawAll() { OnWithdraw?.Invoke(); Clears++; Visible.Clear(); }
        public int Disposals { get; private set; }
        public Action? OnDispose { get; set; }
        public Task Cleanup { get; set; } = Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposals++; OnDispose?.Invoke(); return new(Cleanup); }
    }

    sealed class Card : Channel, IInAppNotificationChannel
    {
        public event Action<TerminalRef>? Dismissed;
        public void Dismiss(TerminalRef target) => Dismissed?.Invoke(target);
        public List<(AgentNotification, bool)> Shown { get; } = [];
        TerminalRef? viewed;
        AgentNotification? hidden;
        public List<TerminalRef?> Views { get; } = [];
        public Action? OnSetViewed { get; set; }
        public void SetViewed(TerminalRef? target)
        {
            Views.Add(target); OnSetViewed?.Invoke();
            viewed = target;
            if (target != null) Visible.Remove(target);
            if (hidden != null && hidden.Target != target)
            {
                Shown.Add((hidden, false)); Visible.Add(hidden.Target); hidden = null;
            }
        }
        public void Show(AgentNotification n, bool announce)
        {
            if (n.Target == viewed) { Assert.IsFalse(announce); hidden = n; return; }
            Shown.Add((n, announce)); Visible.Add(n.Target); OnShow?.Invoke(n);
        }
        public override void Withdraw(TerminalRef target) { base.Withdraw(target); if (hidden?.Target == target) hidden = null; }
        public override void WithdrawAll() { base.WithdrawAll(); hidden = null; }
    }

    sealed class Toasts : Channel, IBackgroundNotificationChannel
    {
        public List<AgentNotification> Shown { get; } = [];
        public void Show(AgentNotification n) { Shown.Add(n); Visible.Add(n.Target); OnShow?.Invoke(n); }
    }
}
