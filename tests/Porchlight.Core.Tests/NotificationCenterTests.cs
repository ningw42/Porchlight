using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class NotificationCenterTests
{
    static readonly AgentNotification Local = new(new("local", "t1"), NotificationKind.Done, null, "Agent", "Local", "Work", "Terminal");
    static readonly AgentNotification Remote = Local with { Target = new("remote", "t1") };
    static NotificationChange Arrival(AgentNotification n) => new(n.Target, n);
    readonly Card card = new();
    readonly SystemChannel system = new();
    readonly NotificationCenter center;

    public NotificationCenterTests() => center = new(card, system);

    [TestMethod]
    public void SilentPromptsStayVisibleAndLetAnAudibleCompletionChime()
    {
        var prompt = Remote with { Kind = NotificationKind.NeedsInput };
        center.SetOptions(new(true, new(true, NotificationSound.None), new(true, NotificationSound.Mail)));
        center.SetPresence(true, null, [Arrival(prompt)]);
        Assert.IsEmpty(system.Chimes);
        Assert.AreEqual((prompt, true), card.Shown.Single());
        center.SetPresence(true, null, [Arrival(Local), Arrival(prompt)]);
        Assert.AreEqual(NotificationSound.Mail, system.Chimes.Single());
        center.SetPresence(false, null, [Arrival(prompt), Arrival(Local)]);
        CollectionAssert.AreEqual(new[] { NotificationSound.None, NotificationSound.Mail }, system.Sounds);
        CollectionAssert.AreEqual(new[] { prompt, Local }, system.Shown);
    }

    [TestMethod]
    [DataRow(true, true, false, false)]
    [DataRow(true, false, true, false)]
    [DataRow(false, true, false, true)]
    [DataRow(false, false, true, true)]
    public void ArrivalRoutesByForegroundAndExactViewedTerminal(bool foreground, bool viewed, bool showCard, bool showToast)
    {
        var pane = viewed ? Local.Target : Remote.Target;
        center.SetPresence(foreground, pane, [Arrival(Local)]);
        if (showCard) Assert.AreEqual((Local, foreground), card.Shown.Single()); else Assert.IsEmpty(card.Shown);
        if (showToast) Assert.AreEqual(Local, system.Shown.Single()); else Assert.IsEmpty(system.Shown);

        center.SetPresence(foreground, pane); // A repaint is not navigation to the already rendered pane.
        Assert.AreEqual(showToast, system.Visible.Contains(Local.Target));
        center.SetPresence(true, pane);
        Assert.IsEmpty(system.Visible);
        Assert.AreEqual(showToast ? 1 : 0, system.Clears);
        Assert.HasCount(showCard ? 1 : 0, card.Shown);
        if (foreground && showCard) Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
        else Assert.IsEmpty(system.Chimes);
    }

    [TestMethod]
    [DataRow(NotificationKind.Done, NotificationKind.Done, NotificationSound.Default)]
    [DataRow(NotificationKind.Done, NotificationKind.NeedsInput, NotificationSound.Reminder)]
    [DataRow(NotificationKind.NeedsInput, NotificationKind.Done, NotificationSound.Reminder)]
    [DataRow(NotificationKind.NeedsInput, NotificationKind.NeedsInput, NotificationSound.Reminder)]
    public void ForegroundBatchChimesOnceWithPromptsFirst(NotificationKind first, NotificationKind second, NotificationSound expected)
    {
        center.SetPresence(true, null, [Arrival(Local with { Kind = first }), Arrival(Remote with { Kind = second })]);
        Assert.AreEqual(expected, system.Chimes.Single());
        Assert.IsEmpty(system.Shown);
    }

    [TestMethod]
    public void ViewedPromptDoesNotUpgradeACompletionOrChimeWhenRevealed()
    {
        var prompt = Remote with { Kind = NotificationKind.NeedsInput };
        center.SetPresence(true, Remote.Target, [Arrival(Local), Arrival(prompt)]);
        Assert.AreEqual((Local, true), card.Shown.Single());
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());

        center.SetPresence(true, null, [new(Local.Target, null)]);
        Assert.AreEqual((prompt, false), card.Shown.Last());
        card.Dismiss(prompt.Target);
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
    }

    [TestMethod]
    public void ReturningLeavesTheLiveCardAloneAndOnlyClearsActiveToastsOnce()
    {
        var prompt = Local with { Kind = NotificationKind.NeedsInput };
        center.SetPresence(true, null, [Arrival(Local)]);
        center.SetPresence(false, null);
        center.SetPresence(false, null, [Arrival(Remote), Arrival(prompt)]);
        center.SetPresence(true, null);
        center.SetPresence(false, null);
        center.SetPresence(true, null);

        CollectionAssert.AreEqual(new[] { (Local, true), (Remote, false), (prompt, false) }, card.Shown);
        Assert.IsEmpty(card.Withdrawals);
        CollectionAssert.AreEqual(new[] { Remote, prompt }, system.Shown);
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
        Assert.IsEmpty(system.Withdrawals);
        Assert.AreEqual(1, system.Clears);
    }

    [TestMethod]
    public void AnArrivalAlreadyWaitingWhenActivationOvertakesTheCatalogRefreshStaysSilent()
    {
        center.SetPresence(false, null);
        center.SetPresence(true, null, [Arrival(Local)]);
        Assert.AreEqual((Local, false), card.Shown.Single());
        Assert.IsEmpty(system.Shown);
        Assert.IsEmpty(system.Chimes);
        center.SetPresence(true, null, [Arrival(Remote)]);
        Assert.AreEqual((Remote, true), card.Shown.Last());
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FailedCardViewIsRetriedWithoutWithdrawingTheViewedPanesNewToast(bool retryFromCallback)
    {
        card.OnSetViewed = () =>
        {
            card.OnSetViewed = null;
            if (retryFromCallback) center.SetPresence(false, Local.Target);
            throw new InvalidOperationException("card busy");
        };
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(false, Local.Target, [Arrival(Local)]));
        if (retryFromCallback) Assert.IsEmpty(card.Visible);
        center.SetPresence(false, Local.Target);
        center.SetPresence(false, Local.Target);
        Assert.IsEmpty(card.Visible);
        CollectionAssert.AreEqual(new[] { Local.Target, Local.Target }, card.Views);
        Assert.AreEqual(Local.Target, system.Visible.Single());
    }

    [TestMethod]
    public void LeavingAReadyPaneRevealsItsHiddenAlertSilentlyUnlessRetractedInTheSameBatch()
    {
        center.SetPresence(false, Local.Target, [Arrival(Local)]);
        center.SetPresence(false, Local.Target);
        Assert.IsEmpty(card.Shown);
        center.SetPresence(false, Remote.Target);
        Assert.AreEqual((Local, false), card.Shown.Single());
        center.SetPresence(false, Remote.Target, [Arrival(Remote)]);
        center.SetPresence(false, null, [new(Remote.Target, null)]);
        center.SetPresence(false, null);
        Assert.AreEqual((Local, false), card.Shown.Single()); // Remote must never have been visible, even transiently.
        CollectionAssert.AreEqual(new TerminalRef?[] { Local.Target, Remote.Target, null }, card.Views);
        Assert.AreEqual(Local.Target, system.Visible.Single());
    }

    [TestMethod]
    public void BecomingViewedInTheBackgroundRetractsOnlyThatTerminalFromBothChannels()
    {
        center.SetPresence(false, null, [Arrival(Local), Arrival(Remote)]);
        center.SetPresence(false, Remote.Target);
        center.SetPresence(false, Remote.Target);
        Assert.AreEqual(Local.Target, card.Visible.Single());
        Assert.AreEqual(Local.Target, system.Visible.Single());
        Assert.AreEqual(Remote.Target, system.Withdrawals.Single());
        Assert.AreEqual(0, system.Clears);
    }

    [TestMethod]
    public void DismissalAndRetractionDoNotNavigateOrWithdrawAnInactiveToast()
    {
        center.Activated += (_, _) => Assert.Fail("Only a click navigates.");
        center.SetPresence(false, null, [Arrival(Local), Arrival(Remote)]);
        card.Dismiss(Local.Target);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.AreEqual(Remote.Target, system.Visible.Single());
        center.SetPresence(false, null, [new(Local.Target, null), new(Remote.Target, null)]);
        center.SetPresence(true, null);
        center.Clear();
        CollectionAssert.AreEqual(new[] { Local.Target, Remote.Target }, system.Withdrawals);
        Assert.IsEmpty(system.Chimes);
        Assert.AreEqual(0, system.Clears);
        Assert.IsEmpty(card.Visible);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ClickWithdrawsBeforeNavigatingToTheExactTerminal(bool fromBackground)
    {
        center.SetPresence(false, null, [Arrival(Local), Arrival(Remote)]);
        List<(TerminalRef, bool)> clicks = [];
        center.Activated += (target, source) =>
        {
            Assert.AreEqual(Local.Target, card.Visible.Single());
            Assert.AreEqual(Local.Target, system.Visible.Single());
            clicks.Add((target, source));
        };
        (fromBackground ? (Channel)system : card).Activate(Remote.Target);
        Assert.AreEqual((Remote.Target, fromBackground), clicks.Single());
        Assert.IsEmpty(system.Chimes);
    }

    [TestMethod]
    public void ForegroundCardClickNavigatesWithoutAnotherChimeOrToastWithdrawal()
    {
        List<(TerminalRef, bool)> clicks = [];
        center.Activated += (target, fromBackground) => clicks.Add((target, fromBackground));
        center.SetPresence(true, Local.Target, [Arrival(Remote)]);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());

        card.Activate(Remote.Target);

        Assert.AreEqual((Remote.Target, false), clicks.Single());
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(system.Withdrawals);
        Assert.AreEqual(0, system.Clears);
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
    }

    [TestMethod]
    public void DelayedToastClickAfterReturningStillNavigatesWithoutAnotherOsWithdrawal()
    {
        center.SetPresence(false, null, [Arrival(Local)]);
        center.SetPresence(true, null);
        List<(TerminalRef, bool)> clicks = [];
        center.Activated += (target, source) => clicks.Add((target, source));
        system.Activate(Local.Target);
        Assert.AreEqual((Local.Target, true), clicks.Single());
        Assert.IsEmpty(system.Chimes);
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(system.Withdrawals);
    }

    [TestMethod]
    public void DisconnectClearsBothChannelsAndReconnectDoesNotReplay()
    {
        center.SetPresence(false, null, [Arrival(Local)]);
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
        await using var cardsOnly = new NotificationCenter(onlyCard);
        cardsOnly.SetPresence(false, null, [Arrival(Local)]);
        cardsOnly.SetPresence(true, null);
        cardsOnly.SetPresence(true, null, [Arrival(Remote)]);
        CollectionAssert.AreEqual(new[] { (Local, false), (Remote, true) }, onlyCard.Shown);
    }

    [TestMethod]
    public void ReentrantPresenceAndDismissalFollowTheWholeCatalogBatch()
    {
        card.OnShow = notice =>
        {
            if (notice != Local) return;
            center.SetPresence(true, null);
            center.SetPresence(true, null, [Arrival(Remote)]);
            card.Dismiss(Local.Target);
        };
        center.SetPresence(false, null, [Arrival(Local), Arrival(Remote)]);
        CollectionAssert.AreEqual(new[] { (Local, false), (Remote, false), (Remote, true) }, card.Shown);
        CollectionAssert.AreEqual(new[] { Local, Remote }, system.Shown);
        Assert.AreEqual(Remote.Target, card.Visible.Single());
        Assert.IsEmpty(system.Visible);
        Assert.IsEmpty(system.Withdrawals);
    }

    [TestMethod]
    public void ChimeFollowsAllCardsAndPrecedesReentrantDelivery()
    {
        var prompt = Local with { Kind = NotificationKind.NeedsInput };
        List<(int CardsShown, NotificationSound Sound)> chimes = [];
        card.OnShow = notice =>
        {
            if (notice == Local) center.SetPresence(true, null, [Arrival(prompt)]);
        };
        system.OnChime = sound => chimes.Add((card.Shown.Count, sound));
        center.SetPresence(true, null, [Arrival(Local), Arrival(Remote)]);
        CollectionAssert.AreEqual(new[] { (Local, true), (Remote, true), (prompt, true) }, card.Shown);
        CollectionAssert.AreEqual(new[] { (2, NotificationSound.Default), (3, NotificationSound.Reminder) }, chimes);
    }

    [TestMethod]
    public void CardAndChimeFailuresStillDrainReentrantWork()
    {
        var cardError = new InvalidOperationException("card failed");
        var chimeError = new InvalidOperationException("chime failed");
        card.OnShow = notice =>
        {
            if (notice != Local) return;
            center.SetPresence(true, null, [Arrival(Remote)]);
            throw cardError;
        };
        system.OnChime = _ => { system.OnChime = null; throw chimeError; };
        var errors = Assert.ThrowsExactly<AggregateException>(() => center.SetPresence(true, null, [Arrival(Local)]));
        CollectionAssert.AreEqual(new[] { cardError, chimeError }, errors.InnerExceptions);
        Assert.AreEqual((Remote, true), card.Shown.Last());
        Assert.HasCount(2, system.Chimes);
    }

    [TestMethod]
    public void ChannelFailuresDoNotSkipTheMirrorOrLaterEdges()
    {
        var first = new InvalidOperationException("card failed");
        var second = new InvalidOperationException("toast failed");
        var resolved = Local with { Target = new("local", "resolved") };
        center.SetPresence(false, null, [Arrival(resolved)]);
        card.OnShow = n => { if (n == Local) throw first; };
        system.OnShow = n => { if (n == Local) throw second; };
        var errors = Assert.ThrowsExactly<AggregateException>(() => center.SetPresence(false, null,
            [Arrival(Local), new(resolved.Target, null), Arrival(Remote)]));
        CollectionAssert.AreEqual(new[] { first, second }, errors.InnerExceptions);
        CollectionAssert.AreEquivalent(new[] { Local.Target, Remote.Target }, card.Visible.ToArray());
        CollectionAssert.AreEquivalent(new[] { Local.Target, Remote.Target }, system.Visible.ToArray());
    }

    [TestMethod]
    public async Task AFailedWithdrawalRemainsEligibleForReturnAndShutdownCleanup()
    {
        center.SetPresence(false, null, [Arrival(Local)]);
        system.OnWithdraw = () => throw new InvalidOperationException("toast busy");
        Assert.ThrowsExactly<InvalidOperationException>(() => card.Dismiss(Local.Target));
        Assert.IsEmpty(card.Visible);
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(true, null));
        Assert.AreEqual(Local.Target, system.Visible.Single());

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
        center.SetPresence(false, null, [Arrival(Local)]);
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
            [Arrival(Local), Arrival(Remote)])));
        var completion = center.DisposeAsync().AsTask();
        Assert.AreSame(completion, fromShow);
        Assert.AreSame(completion, fromCleanup);
        Assert.IsFalse(completion.IsCompleted);
        system.Activate(Local.Target);
        release.SetResult();
        await completion;
        await center.DisposeAsync();
        Assert.AreEqual(Local, system.Shown.Single());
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
        center.SetPresence(true, null, [Arrival(Local)]);
        Assert.IsNotNull(closing);
        await closing;
        center.SetPresence(true, null, [Arrival(Remote)]);
        Assert.IsEmpty(system.Chimes);
        Assert.AreEqual((Local, true), card.Shown.Single());
    }

    [TestMethod]
    public async Task NoBackgroundDeliveryMeansNoBackgroundWithdrawalEvenOnShutdown()
    {
        center.SetPresence(true, null, [Arrival(Local)]);
        center.SetPresence(true, Local.Target);
        center.Clear();
        await center.DisposeAsync();
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
        Assert.IsEmpty(system.Shown);
        Assert.IsEmpty(system.Withdrawals);
        Assert.AreEqual(0, system.Clears);
        Assert.AreEqual(1, system.Disposals);
    }

    [TestMethod]
    [DataRow(false, true, true)]
    [DataRow(true, false, true)]
    [DataRow(true, true, false)]
    public async Task InitialRulesSuppressOnlyDisabledArrivalsAcrossChannels(bool master, bool prompts, bool completions)
    {
        var prompt = Remote with { Kind = NotificationKind.NeedsInput };
        var options = new NotificationOptions(master, new(prompts, NotificationSound.IM), new(completions, NotificationSound.SMS));
        var cards = new Card();
        var os = new SystemChannel();
        await using var filtered = new NotificationCenter(cards, os, options);
        filtered.SetPresence(true, null, [Arrival(Local), Arrival(prompt)]);
        filtered.SetPresence(false, null, [Arrival(Local), Arrival(prompt)]);
        filtered.SetOptions(NotificationOptions.Default);
        filtered.SetPresence(true, null);
        if (!master)
        {
            Assert.IsEmpty(cards.Shown);
            Assert.IsEmpty(os.Shown);
            Assert.IsEmpty(os.Chimes);
            Assert.IsEmpty(cards.Withdrawals);
            return;
        }
        var expected = prompts ? prompt : Local;
        var sound = prompts ? NotificationSound.IM : NotificationSound.SMS;
        CollectionAssert.AreEqual(new[] { (expected, true), (expected, false) }, cards.Shown);
        Assert.AreEqual(expected, os.Shown.Single());
        Assert.AreEqual(sound, os.Sounds.Single());
        Assert.AreEqual(sound, os.Chimes.Single());
    }

    [TestMethod]
    public void DisallowedCompletionRetractsTheSupersededPromptBeforeItCanBeRevealed()
    {
        center.SetOptions(NotificationOptions.Default with { Done = new(false, NotificationSound.Mail) });
        center.SetPresence(false, Local.Target, [Arrival(Local with { Kind = NotificationKind.NeedsInput })]);
        center.SetPresence(false, null, [Arrival(Local)]);
        Assert.IsEmpty(card.Shown);
        Assert.AreEqual(Local.Target, card.Withdrawals.Single());
        Assert.AreEqual(Local.Target, system.Withdrawals.Single());
        Assert.IsEmpty(system.Visible);
    }

    [TestMethod]
    public void TighteningWhileAwayClearsHiddenCardsAndToastsButSoundChangesAndReenablingAreProspective()
    {
        var prompt = Remote with { Kind = NotificationKind.NeedsInput };
        center.SetPresence(false, Local.Target, [Arrival(Local), Arrival(prompt)]);
        center.SetOptions(NotificationOptions.Default with { NeedsInput = new(true, NotificationSound.Mail) });
        center.SetOptions(NotificationOptions.Default with { Done = new(false, NotificationSound.Default) });
        foreach (var channel in new Channel[] { card, system })
        {
            Assert.AreEqual(Local.Target, channel.Withdrawals.Single());
            Assert.AreEqual(prompt.Target, channel.Visible.Single());
        }
        center.SetPresence(false, null);
        center.SetOptions(NotificationOptions.Default with { Enabled = false });
        center.SetOptions(NotificationOptions.Default);
        center.SetPresence(true, null);
        foreach (var channel in new Channel[] { card, system })
        {
            Assert.AreEqual(1, channel.Clears);
            Assert.IsEmpty(channel.Visible);
        }
        Assert.AreEqual((prompt, false), card.Shown.Single());
        Assert.HasCount(2, system.Shown);
        Assert.IsEmpty(system.Chimes);
        center.SetPresence(true, null, [Arrival(Local)]);
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
    }

    [TestMethod]
    public void ReentrantTighteningSeesTheWholeBatchAndOneFailedWithdrawalDoesNotSkipTheOthers()
    {
        card.OnShow = _ => center.SetOptions(NotificationOptions.Default with { Done = new(false, NotificationSound.Default) });
        system.OnWithdraw = () => { system.OnWithdraw = null; throw new InvalidOperationException("busy"); };
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(false, null, [Arrival(Local), Arrival(Remote)]));
        Assert.IsEmpty(card.Visible);
        Assert.HasCount(2, card.Withdrawals);
        Assert.HasCount(1, system.Withdrawals);
        Assert.HasCount(1, system.Visible);
        center.SetPresence(true, null);
        Assert.IsEmpty(system.Visible);
    }

    [TestMethod]
    public async Task PreviewFollowsQueuedChimesButIgnoresPresenceAndRulesUntilDisposal()
    {
        card.OnShow = _ => center.PreviewSound(NotificationSound.IM);
        center.SetPresence(true, null, [Arrival(Local)]);
        center.SetPresence(false, null);
        center.SetOptions(new(false, new(false, NotificationSound.None), new(false, NotificationSound.None)));
        center.PreviewSound(NotificationSound.None);
        center.PreviewSound(NotificationSound.SMS);
        await center.DisposeAsync();
        center.PreviewSound(NotificationSound.Mail);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => center.PreviewSound((NotificationSound)99));
        CollectionAssert.AreEqual(new[] { NotificationSound.Default, NotificationSound.IM, NotificationSound.SMS }, system.Chimes);
        Assert.IsEmpty(system.Shown);
    }

    [TestMethod]
    public void FailedReplacementCannotLeaveThePreviousKindActive()
    {
        center.SetPresence(false, null, [Arrival(Local with { Kind = NotificationKind.NeedsInput })]);
        card.OnShow = _ => throw new InvalidOperationException("card busy");
        system.OnShow = _ => throw new InvalidOperationException("toast busy");
        Assert.ThrowsExactly<AggregateException>(() => center.SetPresence(false, null, [Arrival(Local)]));
        center.SetOptions(NotificationOptions.Default with { NeedsInput = new(false, NotificationSound.Reminder) });
        Assert.IsEmpty(card.Visible);
        Assert.IsEmpty(system.Visible);
    }

    [TestMethod]
    public void FirstDrainAnnouncesOnlyArrivalsNotAlreadyWaitingInTheBackground()
    {
        var waiting = Local with { Kind = NotificationKind.NeedsInput };
        var backlog = new HashSet<(TerminalRef, NotificationKind)> {
            (Local.Target, NotificationKind.NeedsInput), (Remote.Target, NotificationKind.NeedsInput)
        };
        center.SetPresence(true, null, [Arrival(waiting), Arrival(Remote)], backlog);
        CollectionAssert.AreEqual(new[] { (waiting, false), (Remote, true) }, card.Shown);
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Single());
        Assert.IsEmpty(system.Shown);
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
        public List<NotificationSound> Chimes { get; } = [];
        public Action<NotificationSound>? OnChime { get; set; }
        public void Chime(NotificationSound sound) { Chimes.Add(sound); OnChime?.Invoke(sound); }
        public List<NotificationSound> Sounds { get; } = [];
        public void Show(AgentNotification n, NotificationSound sound) { Sounds.Add(sound); Shown.Add(n); Visible.Add(n.Target); OnShow?.Invoke(n); }
    }
}
