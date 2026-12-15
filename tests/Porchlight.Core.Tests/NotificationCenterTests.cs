using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class NotificationCenterTests
{
    static readonly AgentNotification Done = new(new("local", "t1"), NotificationKind.Done, null, "Agent", "Local", "Work", "Terminal");
    static readonly AgentNotification Remote = Done with { Target = new("remote", "t1") };
    static NotificationChange Arrival(AgentNotification n) => new(n.Target, n);
    readonly Card card = new();
    readonly SystemChannel system = new();
    readonly NotificationCenter center;

    public NotificationCenterTests() => center = new(card, system);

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
        if (showToast) Assert.AreEqual(Done, system.Shown.Single()); else Assert.IsEmpty(system.Shown);

        center.SetPresence(foreground, pane); // A repaint is not navigation to the already rendered pane.
        Assert.AreEqual(showToast, system.Visible.Contains(Done.Target));
        center.SetPresence(true, pane);
        Assert.IsEmpty(system.Visible);
        Assert.AreEqual(showToast ? 1 : 0, system.Clears);
        Assert.HasCount(showCard ? 1 : 0, card.Shown);
        if (foreground && showCard) Assert.AreEqual(NotificationKind.Done, system.Chimes.Single());
        else Assert.IsEmpty(system.Chimes);
    }

    [TestMethod]
    [DataRow(NotificationKind.Done, NotificationKind.Done, NotificationKind.Done)]
    [DataRow(NotificationKind.Done, NotificationKind.NeedsInput, NotificationKind.NeedsInput)]
    [DataRow(NotificationKind.NeedsInput, NotificationKind.Done, NotificationKind.NeedsInput)]
    [DataRow(NotificationKind.NeedsInput, NotificationKind.NeedsInput, NotificationKind.NeedsInput)]
    public void ForegroundBatchChimesOnceWithPromptsFirst(NotificationKind first, NotificationKind second, NotificationKind expected)
    {
        center.SetPresence(true, null, [Arrival(Done with { Kind = first }), Arrival(Remote with { Kind = second })]);
        Assert.AreEqual(expected, system.Chimes.Single());
        Assert.IsEmpty(system.Shown);
    }

    [TestMethod]
    public void ViewedPromptDoesNotUpgradeACompletionOrChimeWhenRevealed()
    {
        var prompt = Remote with { Kind = NotificationKind.NeedsInput };
        center.SetPresence(true, Remote.Target, [Arrival(Done), Arrival(prompt)]);
        Assert.AreEqual((Done, true), card.Shown.Single());
        Assert.AreEqual(NotificationKind.Done, system.Chimes.Single());

        center.SetPresence(true, null, [new(Done.Target, null)]);
        Assert.AreEqual((prompt, false), card.Shown.Last());
        card.Dismiss(prompt.Target);
        Assert.AreEqual(NotificationKind.Done, system.Chimes.Single());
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
        CollectionAssert.AreEqual(new[] { Remote, prompt }, system.Shown);
        Assert.AreEqual(NotificationKind.Done, system.Chimes.Single());
        Assert.IsEmpty(system.Withdrawals);
        Assert.AreEqual(1, system.Clears);
    }

    [TestMethod]
    public void AnArrivalAlreadyWaitingWhenActivationOvertakesTheCatalogRefreshStaysSilent()
    {
        center.SetPresence(false, null);
        center.SetPresence(true, null, [Arrival(Done)]);
        Assert.AreEqual((Done, false), card.Shown.Single());
        Assert.IsEmpty(system.Shown);
        Assert.IsEmpty(system.Chimes);
        center.SetPresence(true, null, [Arrival(Remote)]);
        Assert.AreEqual((Remote, true), card.Shown.Last());
        Assert.AreEqual(NotificationKind.Done, system.Chimes.Single());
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
        Assert.AreEqual(Done.Target, system.Visible.Single());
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
        Assert.AreEqual(Done.Target, system.Visible.Single());
    }

    [TestMethod]
    public void BecomingViewedInTheBackgroundRetractsOnlyThatTerminalFromBothChannels()
    {
        center.SetPresence(false, null, [Arrival(Done), Arrival(Remote)]);
        center.SetPresence(false, Remote.Target);
        center.SetPresence(false, Remote.Target);
        Assert.AreEqual(Done.Target, card.Visible.Single());
        Assert.AreEqual(Done.Target, system.Visible.Single());
        Assert.AreEqual(Remote.Target, system.Withdrawals.Single());
        Assert.AreEqual(0, system.Clears);
    }

    [TestMethod]
    public void DismissalAndRetractionDoNotNavigateOrWithdrawAnInactiveToast()
    {
        center.Activated += (_, _) => Assert.Fail("Only a click navigates.");
        center.SetPresence(false, null, [Arrival(Done), Arrival(Remote)]);
        card.Dismiss(Done.Target);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.AreEqual(Remote.Target, system.Visible.Single());
        center.SetPresence(false, null, [new(Done.Target, null), new(Remote.Target, null)]);
        center.SetPresence(true, null);
        center.Clear();
        CollectionAssert.AreEqual(new[] { Done.Target, Remote.Target }, system.Withdrawals);
        Assert.IsEmpty(system.Chimes);
        Assert.AreEqual(0, system.Clears);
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
            Assert.AreEqual(Done.Target, system.Visible.Single());
            clicks.Add((target, source));
        };
        (fromBackground ? (Channel)system : card).Activate(Remote.Target);
        Assert.AreEqual((Remote.Target, fromBackground), clicks.Single());
        Assert.IsEmpty(system.Chimes);
    }

    [TestMethod]
    public void DelayedToastClickAfterReturningStillNavigatesWithoutAnotherOsWithdrawal()
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        center.SetPresence(true, null);
        List<(TerminalRef, bool)> clicks = [];
        center.Activated += (target, source) => clicks.Add((target, source));
        system.Activate(Done.Target);
        Assert.AreEqual((Done.Target, true), clicks.Single());
        Assert.IsEmpty(system.Chimes);
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(system.Withdrawals);
    }

    [TestMethod]
    public void DisconnectClearsBothChannelsAndReconnectDoesNotReplay()
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        center.Clear();
        center.SetPresence(true, null);
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(system.Visible);
        Assert.HasCount(1, card.Shown);
        Assert.AreEqual(1, system.Clears);
    }

    [TestMethod]
    public async Task CardsWorkWithoutASystemChannel()
    {
        var onlyCard = new Card();
        await using var local = new NotificationCenter(onlyCard);
        local.SetPresence(false, null, [Arrival(Done)]);
        local.SetPresence(true, null);
        local.SetPresence(true, null, [Arrival(Remote)]);
        CollectionAssert.AreEqual(new[] { (Done, false), (Remote, true) }, onlyCard.Shown);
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
        CollectionAssert.AreEqual(new[] { Done, Remote }, system.Shown);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.IsEmpty(system.Visible);
        Assert.IsEmpty(system.Withdrawals);
    }

    [TestMethod]
    public void ChimeFollowsAllCardsAndPrecedesReentrantDelivery()
    {
        var prompt = Done with { Kind = NotificationKind.NeedsInput };
        List<(int CardsShown, NotificationKind Kind)> chimes = [];
        card.OnShow = notice =>
        {
            if (notice == Done) center.SetPresence(true, null, [Arrival(prompt)]);
        };
        system.OnChime = kind => chimes.Add((card.Shown.Count, kind));
        center.SetPresence(true, null, [Arrival(Done), Arrival(Remote)]);
        CollectionAssert.AreEqual(new[] { (Done, true), (Remote, true), (prompt, true) }, card.Shown);
        CollectionAssert.AreEqual(new[] { (2, NotificationKind.Done), (3, NotificationKind.NeedsInput) }, chimes);
    }

    [TestMethod]
    public void CardAndChimeFailuresStillDrainReentrantWork()
    {
        var cardError = new InvalidOperationException("card failed");
        var chimeError = new InvalidOperationException("chime failed");
        card.OnShow = notice =>
        {
            if (notice != Done) return;
            center.SetPresence(true, null, [Arrival(Remote)]);
            throw cardError;
        };
        system.OnChime = _ => { system.OnChime = null; throw chimeError; };
        var errors = Assert.ThrowsExactly<AggregateException>(() => center.SetPresence(true, null, [Arrival(Done)]));
        CollectionAssert.AreEqual(new[] { cardError, chimeError }, errors.InnerExceptions);
        Assert.AreEqual((Remote, true), card.Shown.Last());
        Assert.HasCount(2, system.Chimes);
    }

    [TestMethod]
    public void ChannelFailuresDoNotSkipTheMirrorOrLaterEdges()
    {
        var first = new InvalidOperationException("card failed");
        var second = new InvalidOperationException("toast failed");
        var resolved = Done with { Target = new("local", "resolved") };
        center.SetPresence(false, null, [Arrival(resolved)]);
        card.OnShow = n => { if (n == Done) throw first; };
        system.OnShow = n => { if (n == Done) throw second; };
        var errors = Assert.ThrowsExactly<AggregateException>(() => center.SetPresence(false, null,
            [Arrival(Done), new(resolved.Target, null), Arrival(Remote)]));
        CollectionAssert.AreEqual(new[] { first, second }, errors.InnerExceptions);
        CollectionAssert.AreEquivalent(new[] { Done.Target, Remote.Target }, card.Visible.ToArray());
        CollectionAssert.AreEquivalent(new[] { Done.Target, Remote.Target }, system.Visible.ToArray());
    }

    [TestMethod]
    public async Task AFailedWithdrawalRemainsEligibleForReturnAndShutdownCleanup()
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        system.OnWithdraw = () => throw new InvalidOperationException("toast busy");
        Assert.ThrowsExactly<InvalidOperationException>(() => card.Dismiss(Done.Target));
        Assert.IsEmpty(card.Visible);
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(true, null));
        Assert.AreEqual(Done.Target, system.Visible.Single());

        system.OnWithdraw = null;
        await center.DisposeAsync();
        Assert.IsEmpty(system.Visible);
        Assert.AreEqual(1, system.Disposals);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FailedShutdownWithdrawalStillDisposesBothChannels(bool cardFails)
    {
        center.SetPresence(false, null, [Arrival(Done)]);
        var error = new InvalidOperationException("failed to clear");
        (cardFails ? (Channel)card : system).OnWithdraw = () => throw error;
        var first = center.DisposeAsync().AsTask();
        Assert.AreSame(first, center.DisposeAsync().AsTask());
        Assert.AreSame(error, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first));
        Assert.AreEqual(1, card.Disposals);
        Assert.AreEqual(1, system.Disposals);
        Assert.IsEmpty((cardFails ? (Channel)system : card).Visible);
    }

    [TestMethod]
    public async Task ReentrantShutdownDiscardsQueuedWorkAndSharesOneCompletionEvenAfterAFailure()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new InvalidOperationException("toast failed");
        Task? fromShow = null, fromCleanup = null;
        center.Activated += (_, _) => Assert.Fail("A closing center must not navigate.");
        system.OnShow = n =>
        {
            card.Activate(n.Target);
            fromShow = center.DisposeAsync().AsTask();
            throw error;
        };
        card.OnDispose = () => fromCleanup = center.DisposeAsync().AsTask();
        system.Cleanup = release.Task;
        Assert.AreSame(error, Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(false, null,
            [Arrival(Done), Arrival(Remote)])));
        var completion = center.DisposeAsync().AsTask();
        Assert.AreSame(completion, fromShow);
        Assert.AreSame(completion, fromCleanup);
        Assert.IsFalse(completion.IsCompleted);
        system.Activate(Done.Target);
        release.SetResult();
        await completion;
        await center.DisposeAsync();
        Assert.AreEqual(Done, system.Shown.Single());
        foreach (var channel in new Channel[] { card, system })
        {
            Assert.IsEmpty(channel.Visible);
            Assert.IsEmpty(channel.Withdrawals);
            Assert.AreEqual(1, channel.Clears);
            Assert.AreEqual(1, channel.Disposals);
        }
    }

    [TestMethod]
    public async Task ShutdownDuringCardDeliveryDiscardsThePendingChimeAndLaterArrivals()
    {
        Task? closing = null;
        card.OnShow = _ => closing = center.DisposeAsync().AsTask();
        center.SetPresence(true, null, [Arrival(Done)]);
        Assert.IsNotNull(closing);
        await closing;
        center.SetPresence(true, null, [Arrival(Remote)]);
        Assert.IsEmpty(system.Chimes);
        Assert.AreEqual((Done, true), card.Shown.Single());
    }

    [TestMethod]
    public async Task NoBackgroundDeliveryMeansNoBackgroundWithdrawalEvenOnShutdown()
    {
        center.SetPresence(true, null, [Arrival(Done)]);
        center.SetPresence(true, Done.Target);
        center.Clear();
        await center.DisposeAsync();
        Assert.AreEqual(NotificationKind.Done, system.Chimes.Single());
        Assert.IsEmpty(system.Shown);
        Assert.IsEmpty(system.Withdrawals);
        Assert.AreEqual(0, system.Clears);
        Assert.AreEqual(1, system.Disposals);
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

    sealed class SystemChannel : Channel, ISystemNotificationChannel
    {
        public List<AgentNotification> Shown { get; } = [];
        public List<NotificationKind> Chimes { get; } = [];
        public Action<NotificationKind>? OnChime { get; set; }
        public void Chime(NotificationKind kind) { Chimes.Add(kind); OnChime?.Invoke(kind); }
        public void Show(AgentNotification n) { Shown.Add(n); Visible.Add(n.Target); OnShow?.Invoke(n); }
    }
}
