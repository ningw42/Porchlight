using System.Collections.Immutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class NotificationCenterTests
{
    static readonly TerminalSessionId Left = new("amber"), Right = new("violet");
    static readonly AgentAttention Done = Notice(Left, AttentionKind.Done);
    static readonly AgentAttention Prompt = Notice(Right, AttentionKind.NeedsInput);
    static AgentAttention Notice(TerminalSessionId id, AttentionKind kind) =>
        new(id, kind, kind == AttentionKind.NeedsInput ? InputRequest.Auth : null,
            new("Agent", "company/tool"), "Home", "Work", "Private");
    static readonly WindowPresence Main = new(true, false, false, false, null);
    static readonly WindowPresence Settings = new(false, true, false, false, Left);
    static readonly WindowPresence Away = new(false, false, true, false, null);
    readonly FakeMultiplexer mux = new(Split());
    readonly FakeInAppChannel card = new();
    readonly FakeSystemChannel system = new();

    static MultiplexerSnapshot Split()
    {
        MachineId machine = new("oak");
        SpaceId space = new("grove");
        var layout = new SplitNode(SplitDirection.Horizontal, .5, new PaneNode(Left), new PaneNode(Right));
        TabSnapshot tab = new(new("workbench"), space, "Edit", "Edit", layout);
        return MultiplexerSnapshot.Connecting(1).Next(default,
            [new(machine, "Home", true, MachineState.Connected, "", null, [new(space, machine, "Work", [tab])])],
            [new(Left, machine, "Left"), new(Right, machine, "Right")], [], []);
    }

    void Raise(params AgentAttention[] arrivals)
    {
        foreach (var notice in arrivals) mux.Queue(new AttentionChange.Raised(notice));
    }

    [TestMethod]
    public void WatchSuppressesPendingAttentionBeforeDrainAndNeverTargetsTheSplitSibling()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done, Prompt);
        center.Sync(new(true, false, false, false, Left));
        Assert.AreEqual(Left, mux.Watched);
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);
        Assert.AreSame(Prompt, card.Announcements.Single());
        Assert.AreEqual(NotificationSound.Reminder, system.Chimes.Single());
        center.Sync(new(true, false, false, false, Right));
        Assert.AreEqual(Right, mux.Watched);
        Assert.IsNull(card.View);
        Assert.IsEmpty(system.Shown);
    }

    [TestMethod]
    [DataRow(NotificationSound.Reminder, NotificationSound.Default, NotificationSound.Reminder)]
    [DataRow(NotificationSound.None, NotificationSound.Mail, NotificationSound.Mail)]
    [DataRow(NotificationSound.None, NotificationSound.None, NotificationSound.None)]
    public void AForegroundBatchRendersOnePriorityCardAndChimesAtMostOnce(NotificationSound input,
        NotificationSound done, NotificationSound expected)
    {
        var center = new NotificationCenter(mux, card, system, new(true, new(true, input), new(true, done)));
        Raise(Prompt, Done);
        center.Sync(Main);
        Assert.AreEqual(new InAppNoticeView(Prompt, 1), card.Views.Single());
        CollectionAssert.AreEqual(new[] { Prompt, Done }, card.Announcements);
        if (expected == NotificationSound.None) Assert.IsEmpty(system.Chimes);
        else Assert.AreEqual(expected, system.Chimes.Single());

        var newer = Notice(Left, AttentionKind.NeedsInput);
        Raise(newer);
        center.Sync(Main);
        Assert.AreSame(newer, card.View!.Top);
        Assert.AreEqual(1, card.View.OverflowCount);
        mux.Queue(new AttentionChange.Retracted(Left));
        center.Sync(Main);
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);
    }

    [TestMethod]
    public void SettingsKeepsTheReadyPaneViewedButOnlyMinimizingMirrorsItsAlert()
    {
        var center = new NotificationCenter(mux, card, system);
        center.Sync(new(true, false, false, false, Left));
        Raise(Done);
        center.Sync(Settings);
        Assert.IsNull(mux.Watched);
        Assert.IsNull(card.View);
        Assert.IsEmpty(system.Shown);
        Assert.IsEmpty(system.Chimes);

        Raise(Done, Prompt);
        center.Sync(Settings with { MainMinimized = true });
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);
        Assert.IsEmpty(card.Announcements);
        CollectionAssert.AreEqual(new[] {
            (new SystemAgentNotice(Left, AttentionKind.Done, null, "Agent", "Home", "Work"), NotificationSound.Default),
            (SystemAgentNotice.From(Prompt), NotificationSound.Reminder)
        }, system.Shown);
        Assert.IsNull(typeof(SystemAgentNotice).GetProperty("Title"));
        center.Sync(Settings);
        center.Sync(Settings with { CoveredByBackstage = true });
        Assert.AreEqual(1, system.Clears);
        Assert.AreEqual(new InAppNoticeView(Prompt, 1), card.View);
        Assert.IsEmpty(card.Announcements);
        Assert.IsEmpty(system.Chimes);
    }

    [TestMethod]
    public void WarmSwitchSuspendsOnlyTheWatchAndRetractsBeforeRevealingHiddenCards()
    {
        var center = new NotificationCenter(mux, card, system);
        var ready = new WindowPresence(true, false, false, false, Left);
        center.Sync(ready);
        int renders = card.Views.Count;
        center.SuspendWatch();
        Assert.IsNull(mux.Watched);
        Assert.HasCount(renders, card.Views);
        center.Sync(ready with { CoveredByBackstage = true });
        Assert.IsNull(mux.Watched);
        Raise(Done, Prompt);
        center.Sync(Away);
        center.Sync(Settings with { MainMinimized = true });
        Assert.AreEqual(Left, system.Withdrawals.Single());
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);

        Raise(Done);
        center.Sync(Settings with { MainMinimized = true });
        renders = card.Views.Count;
        center.SuspendWatch();
        Assert.HasCount(renders, card.Views);
        mux.Queue(new AttentionChange.Retracted(Left));
        center.Sync(new(false, false, false, false, Right));
        Assert.IsTrue(card.Views.Skip(renders).All(v => v == null));
        CollectionAssert.AreEqual(new[] { Left, Left, Right }, system.Withdrawals);
        center.Sync(Away);
        Assert.IsNull(card.View);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void DeactivationStopsWatchingImmediatelyButWaitsOneTurnForSettings(bool handoff)
    {
        Queue<Action> turns = [];
        var center = new NotificationCenter(mux, card, system, postTurn: turns.Enqueue);
        center.Sync(new(true, false, false, false, Left));
        Raise(Prompt);
        center.Sync(Away);
        center.Sync(Away);
        Assert.IsNull(mux.Watched);
        Assert.AreEqual(1, mux.Drains);
        Assert.IsEmpty(system.Shown);
        if (handoff) center.Sync(Settings);
        turns.Dequeue()();
        Assert.IsEmpty(turns);
        Assert.AreEqual(2, mux.Drains);
        Assert.AreSame(Prompt, card.View!.Top);
        Assert.HasCount(handoff ? 0 : 1, system.Shown);
        Assert.HasCount(handoff ? 1 : 0, card.Announcements);
        if (handoff)
        {
            Raise(Done);
            center.Sync(Settings with { MainMinimized = true });
            Assert.IsEmpty(turns);
            Assert.AreEqual(Left, system.Shown.Single().Notice.SessionId);
        }
        Raise(Done);
        center.Sync(Main); // Activation overtook the queued refresh.
        Assert.AreEqual(1, system.Clears);
        Assert.HasCount(handoff ? 1 : 0, system.Chimes);
        Assert.HasCount(handoff ? 1 : 0, card.Announcements);
        Raise(Done);
        center.Sync(Main);
        Assert.AreEqual(NotificationSound.Default, system.Chimes.Last());
    }

    void Roster(params AgentAttention[] attention)
    {
        var current = mux.CurrentSnapshot;
        mux.Publish(current.Next(default, current.Machines, current.Sessions.Values, [], attention.Select(n =>
            new AgentSnapshot(n.SessionId, n.Program, n.Kind == AttentionKind.Done ? AgentStatus.Done : AgentStatus.NeedsInput))));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void MachineReconnectDoesNotReplayTheAttentionRosterButDeliversFreshArrivals(bool foreground)
    {
        var center = new NotificationCenter(mux, card, system);
        Roster(Done, Prompt);
        Raise(Done, Prompt);
        center.Sync(Away);
        Assert.AreEqual(new InAppNoticeView(Prompt, 1), card.View);
        Assert.HasCount(2, system.Shown);

        var online = mux.CurrentSnapshot;
        var machine = online.Machines.Single();
        var offline = online.Next(default, [machine with { State = MachineState.Unavailable, Spaces = [] }], [], [], []);
        mux.Publish(offline);
        mux.Queue(new AttentionChange.Retracted(Left));
        mux.Queue(new AttentionChange.Retracted(Right));
        center.Sync(Away);
        Assert.IsNull(card.View);
        CollectionAssert.AreEquivalent(new[] { Left, Right }, system.Withdrawals);

        int renders = card.Views.Count;
        var presence = foreground ? Main : Away;
        center.Sync(presence);
        mux.Publish(offline.Next(default, online.Machines, online.Sessions.Values, [], online.Agents));
        center.Sync(presence);
        Assert.IsTrue(card.Views.Skip(renders).All(view => view == null));
        Assert.IsEmpty(card.Announcements);
        Assert.IsEmpty(system.Chimes);
        Assert.HasCount(2, system.Shown);

        var fresh = Notice(Left, AttentionKind.NeedsInput);
        Roster(fresh, Prompt);
        Raise(fresh);
        center.Sync(presence);
        Assert.AreEqual(new InAppNoticeView(fresh, 0), card.View);
        if (foreground)
        {
            Assert.AreSame(fresh, card.Announcements.Single());
            Assert.AreEqual(NotificationSound.Reminder, system.Chimes.Single());
            Assert.HasCount(2, system.Shown);
        }
        else
        {
            Assert.IsEmpty(card.Announcements);
            Assert.IsEmpty(system.Chimes);
            Assert.HasCount(3, system.Shown);
            Assert.AreEqual((SystemAgentNotice.From(fresh), NotificationSound.Reminder), system.Shown.Last());
        }
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    public void SavedRulesDrainOnlyAfterLoadingAndSilenceOnlyUninterruptedBackgroundAttention(
        bool enabled, bool afterReturn, bool blockedBaseline)
    {
        Queue<Action> turns = [];
        var center = NotificationCenter.Deferred(mux, card, system, turns.Enqueue);
        if (blockedBaseline) Roster(Prompt);
        center.Sync(new(true, false, false, false, Left));
        Assert.AreEqual(Left, mux.Watched);
        center.Sync(Away);
        turns.Dequeue()();
        if (afterReturn) center.Sync(Main);
        if (blockedBaseline) Roster(); // Resolved then re-raised between two UI repaints.
        Roster(Prompt);
        Raise(Prompt);
        center.Sync(Main); // No intervening refresh for an arrival while away.
        Assert.AreEqual(0, mux.Drains);
        Assert.IsEmpty(card.Views);
        Assert.IsEmpty(system.Shown);
        center.SetOptions(NotificationOptions.Default with { Enabled = enabled });
        Assert.AreEqual(1, mux.Drains);
        Assert.AreEqual(enabled ? Prompt : null, card.View?.Top);
        Assert.HasCount(afterReturn ? 1 : 0, card.Announcements);
        Assert.HasCount(afterReturn ? 1 : 0, system.Chimes);
        Assert.IsEmpty(system.Shown);
        GC.Collect();
        Assert.IsFalse(mux.LastCursor!.IsAlive);
        GC.KeepAlive(center);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SettingsLoadedMidSettleWaitForTheHandoffAndReleaseTheCursor(bool handoff)
    {
        Queue<Action> turns = [];
        var center = NotificationCenter.Deferred(mux, card, system, turns.Enqueue);
        center.Sync(Main);
        center.Sync(Away);
        Raise(Done, Prompt);
        center.SetOptions(NotificationOptions.Default with { Done = new(false, NotificationSound.Default) });
        Assert.AreEqual(0, mux.Drains);
        GC.Collect();
        Assert.IsFalse(mux.LastCursor!.IsAlive);
        if (handoff) center.Sync(Settings);
        turns.Dequeue()();
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);
        Assert.HasCount(handoff ? 0 : 1, system.Shown);
        Assert.HasCount(handoff ? 1 : 0, system.Chimes);
    }

    [TestMethod]
    public void TighteningClearsHiddenAndVisibleNoticesWithoutReplayingOnEnableOrSoundEdits()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done, Prompt);
        center.Sync(Settings with { MainMinimized = true });
        center.SetOptions(NotificationOptions.Default with { Done = new(false, NotificationSound.Mail) });
        Assert.AreEqual(Left, system.Withdrawals.Single());
        center.Sync(Away);
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);
        center.SetOptions(NotificationOptions.Default with { NeedsInput = new(true, NotificationSound.IM) });
        Assert.HasCount(2, system.Shown);
        center.SetOptions(NotificationOptions.Default with { Enabled = false });
        Assert.AreEqual(1, system.Clears);
        Assert.IsNull(card.View);
        Raise(Done);
        center.Sync(Away);
        center.SetOptions(NotificationOptions.Default);
        center.Sync(Main);
        Assert.IsNull(card.View);
        Assert.IsEmpty(system.Chimes);
        Assert.HasCount(2, system.Shown);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AClickWithdrawsTheExactSplitPaneEvenAfterForegroundReturn(bool delayedToast)
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done, Prompt);
        center.Sync(Away);
        List<NotificationActivation> clicks = [];
        center.Activated += click =>
        {
            Assert.AreSame(Done, card.View!.Top);
            clicks.Add(click);
        };
        if (delayedToast)
        {
            center.Sync(Main);
            system.Activate(Right);
            Assert.AreEqual(1, system.Clears);
            Assert.IsEmpty(system.Withdrawals);
        }
        else
        {
            card.Activate(Right);
            Assert.AreEqual(Right, system.Withdrawals.Single());
        }
        Assert.AreEqual(new NotificationActivation.Navigate(Right, delayedToast), clicks.Single());
    }

    [TestMethod]
    [DataRow("exited")]
    [DataRow("backstage")]
    [DataRow("offline")]
    [DataRow("ended")]
    [DataRow("foreign")]
    public void AStaleClickCannotTargetTheSurvivingSiblingOrAnUnplacedSession(string cause)
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Prompt);
        center.Sync(Away);
        var current = mux.CurrentSnapshot;
        var machine = current.Machines.Single();
        var space = machine.Spaces.Single();
        var sibling = space.Tabs.Single() with { Layout = new PaneNode(Left) };
        var owner = machine with { Spaces = [space with { Tabs = [sibling] }] };
        mux.Publish(cause switch {
            "ended" => MultiplexerSnapshot.Ended("Disconnected"),
            "offline" => current.Next(default, [machine with { State = MachineState.Unavailable, Spaces = [] }], [], [], []),
            "backstage" => current.Next(default, [owner], current.Sessions.Values, [new(Right, machine.Id)], []),
            _ => current.Next(default, [owner], [current.Sessions[Left]], [], [])
        });
        // The activation can overtake Sync. Neither channel may rely on the rendered snapshot.
        List<NotificationActivation> clicks = [];
        center.Activated += clicks.Add;
        var target = cause == "foreign" ? new TerminalSessionId("another-window") : Right;
        system.Activate(target);
        card.Activate(target);
        CollectionAssert.AreEqual(new[] {
            new NotificationActivation.Unavailable("That terminal is no longer available.", true),
            new NotificationActivation.Unavailable("That terminal is no longer available.", false)
        }, clicks);
        if (cause != "foreign") Assert.IsNull(card.View);
    }

    [TestMethod]
    public void StaleDismissalCannotWithdrawAnEqualReplacement()
    {
        var center = new NotificationCenter(mux, card, system);
        center.Activated += _ => Assert.Fail("Dismissal must not navigate.");
        Raise(Done, Prompt);
        center.Sync(Away);
        var replacement = Prompt with { };
        Raise(replacement);
        center.Sync(Away);
        card.Dismiss(Prompt);
        Assert.AreSame(replacement, card.View!.Top);
        Assert.IsEmpty(system.Withdrawals);
        card.Dismiss(replacement);
        Assert.AreSame(Done, card.View!.Top);
        Assert.AreEqual(Right, system.Withdrawals.Single());
    }

    [TestMethod]
    public void FailedRenderAndChimeDoNotInterruptFifoDeliveryOfNestedBatchesOrPreviews()
    {
        var center = new NotificationCenter(mux, card, system);
        var renderError = new InvalidOperationException("render");
        var soundError = new InvalidOperationException("chime");
        card.OnRender = () =>
        {
            card.OnRender = null;
            center.PreviewSound(NotificationSound.IM);
            Raise(Prompt);
            center.Sync(Main);
            throw renderError;
        };
        system.OnChime = () => { system.OnChime = null; throw soundError; };
        Raise(Done);
        var errors = Assert.ThrowsExactly<AggregateException>(() => center.Sync(Main));
        CollectionAssert.AreEqual(new[] { renderError, soundError }, errors.InnerExceptions);
        CollectionAssert.AreEqual(new[] { NotificationSound.Default, NotificationSound.IM, NotificationSound.Reminder }, system.Chimes);
        Assert.AreEqual(new InAppNoticeView(Prompt, 1), card.View);
        Assert.AreSame(Prompt, card.Announcements.Single());
        center.SetOptions(NotificationOptions.Default with { Enabled = false });
        center.Sync(Away);
        center.PreviewSound(NotificationSound.None);
        center.PreviewSound(NotificationSound.Mail);
        Assert.HasCount(4, system.Chimes);
        Assert.AreEqual(NotificationSound.Mail, system.Chimes.Last());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => center.PreviewSound((NotificationSound)99));
    }

    [TestMethod]
    public void FailedToastReplacementRollsBackAndAReentrantRuleEditStillSeesLaterArrivals()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Notice(Left, AttentionKind.NeedsInput));
        center.Sync(Away);
        var failure = new InvalidOperationException("toast");
        system.OnShow = () =>
        {
            system.OnShow = null;
            center.SetOptions(NotificationOptions.Default with { NeedsInput = new(false, NotificationSound.IM) });
            throw failure;
        };
        Raise(Done, Prompt);
        Assert.AreSame(failure, Assert.ThrowsExactly<InvalidOperationException>(() => center.Sync(Away)));
        Assert.HasCount(3, system.Shown);
        CollectionAssert.AreEqual(new[] { Left, Right }, system.Withdrawals);
        Assert.AreEqual(new InAppNoticeView(Done, 0), card.View);
    }

    [TestMethod]
    public void FailedRenderRetriesWithoutWithdrawingANewToastForTheViewedPane()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Prompt, Done);
        center.Sync(Away);
        var away = Settings with { MainMinimized = true };
        card.OnRender = () => { card.OnRender = null; throw new InvalidOperationException(); };
        Raise(Done);
        Assert.ThrowsExactly<InvalidOperationException>(() => center.Sync(away));
        center.Sync(away);
        Assert.AreEqual(new InAppNoticeView(Prompt, 0), card.View);
        Assert.AreEqual(Left, system.Withdrawals.Single());
        Assert.HasCount(3, system.Shown);
        center.Sync(Away);
        Assert.AreEqual(new InAppNoticeView(Prompt, 1), card.View);
        Assert.IsEmpty(card.Announcements);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EndedSealsAgainstLateSettingsAndSettlingCallbacksButKeepsSoundPreviews(bool deferred)
    {
        Queue<Action> turns = [];
        var center = deferred ? NotificationCenter.Deferred(mux, card, system, turns.Enqueue)
            : new NotificationCenter(mux, card, system, postTurn: turns.Enqueue);
        Raise(Prompt);
        center.Sync(Away);
        center.Sync(Main);
        center.Sync(Away);
        int drains = mux.Drains;
        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        center.Sync(new(true, false, false, false, Left));
        turns.Dequeue()();
        center.SetOptions(NotificationOptions.Default);
        center.Sync(Main);
        center.PreviewSound(NotificationSound.SMS);
        Assert.AreEqual(NotificationSound.SMS, system.Chimes.Single());
        Assert.IsNull(mux.Watched);
        Assert.AreEqual(drains, mux.Drains);
        Assert.IsNull(card.View);
        Assert.AreEqual(deferred ? 0 : 1, system.Clears);
        GC.Collect();
        Assert.IsFalse(mux.LastCursor?.IsAlive == true);
        GC.KeepAlive(center);
    }

    [TestMethod]
    public async Task ReentrantDisposalDiscardsLaterWorkAndJoinsBothChannelsOnce()
    {
        var center = new NotificationCenter(mux, card, system);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? fromShow = null, fromCleanup = null;
        center.Activated += _ => Assert.Fail("A closing center must not navigate.");
        system.OnShow = () =>
        {
            card.Activate(Left);
            fromShow = center.DisposeAsync().AsTask();
            throw new InvalidOperationException("toast");
        };
        card.OnDispose = () => fromCleanup = center.DisposeAsync().AsTask();
        system.Cleanup = release.Task;
        Raise(Done, Prompt);
        Assert.ThrowsExactly<InvalidOperationException>(() => center.Sync(Away));
        var completion = center.DisposeAsync().AsTask();
        Assert.AreSame(completion, fromShow);
        Assert.AreSame(completion, fromCleanup);
        Assert.IsFalse(completion.IsCompleted);
        system.Activate(Left);
        release.SetResult();
        await completion;
        await center.DisposeAsync();
        center.PreviewSound(NotificationSound.IM);
        Assert.IsEmpty(system.Chimes);
        Assert.HasCount(1, system.Shown);
        Assert.AreEqual(1, system.Clears);
        Assert.IsNull(card.View);
        Assert.AreEqual(1, card.Disposals);
        Assert.AreEqual(1, system.Disposals);
    }

    [TestMethod]
    public async Task FailedToastRemovalRetriesOnReturnAndShutdown()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done);
        center.Sync(Away);
        var error = new InvalidOperationException("withdraw");
        system.OnWithdraw = () => throw error;
        Assert.AreSame(error, Assert.ThrowsExactly<InvalidOperationException>(() => card.Dismiss(Done)));
        Assert.IsNull(card.View);
        Assert.AreSame(error, Assert.ThrowsExactly<InvalidOperationException>(() => center.Sync(Main)));
        system.OnWithdraw = null;
        await center.DisposeAsync();
        Assert.AreEqual(1, system.Clears);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ShutdownStillDisposesBothChannelsWhenClearingFails(bool cardFails)
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done);
        center.Sync(Away);
        var error = new InvalidOperationException("clear");
        if (cardFails) card.OnRender = () => throw error;
        else system.OnWithdraw = () => throw error;
        var completion = center.DisposeAsync().AsTask();
        Assert.AreSame(completion, center.DisposeAsync().AsTask());
        Assert.AreSame(error, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => completion));
        Assert.AreEqual(1, card.Disposals);
        Assert.AreEqual(1, system.Disposals);
        if (cardFails) Assert.AreEqual(1, system.Clears);
        else Assert.IsNull(card.View);
    }

    [TestMethod]
    public async Task ClosingDuringStartupReleasesTheCursorAndNeverDrainsLateSettings()
    {
        var center = NotificationCenter.Deferred(mux, card, system, action => action());
        center.Sync(new(true, false, false, false, Left));
        Raise(Prompt);
        await center.DisposeAsync();
        center.SetOptions(NotificationOptions.Default);
        center.Sync(Main);
        Assert.AreEqual(0, mux.Drains);
        Assert.IsNull(mux.Watched);
        Assert.AreEqual(0, system.Clears);
        GC.Collect();
        Assert.IsFalse(mux.LastCursor!.IsAlive);
        GC.KeepAlive(center);
    }

    [TestMethod]
    public void NoticeValuesRejectInvalidTargetsKindsAndPresentations()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new WindowPresence(true, false, false, false, default(TerminalSessionId)));
        Assert.ThrowsExactly<ArgumentException>(() => new NotificationActivation.Navigate(default, true));
        Assert.ThrowsExactly<ArgumentException>(() => new NotificationActivation.Unavailable(" ", false));
        Assert.ThrowsExactly<ArgumentNullException>(() => new InAppNoticeView(null!, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new InAppNoticeView(Done, -1));
        Assert.ThrowsExactly<ArgumentException>(() => new SystemAgentNotice(default, AttentionKind.Done, null, "", "", ""));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SystemAgentNotice(Left, (AttentionKind)99, null, "", "", ""));
        Assert.ThrowsExactly<ArgumentException>(() => new SystemAgentNotice(Left, AttentionKind.Done, InputRequest.Auth, "", "", ""));
        Assert.ThrowsExactly<ArgumentException>(() => new SystemAgentNotice(Left, AttentionKind.NeedsInput, (InputRequest)99, "", "", ""));
        Assert.ThrowsExactly<ArgumentNullException>(() => new SystemAgentNotice(Left, AttentionKind.Done, null, "", null!, ""));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void DisconnectDuringDeliverySealsBothTheCurrentBatchAndQueuedBatches(bool foreground)
    {
        var center = new NotificationCenter(mux, card, system);
        void Disconnect()
        {
            card.OnRender = null;
            system.OnShow = null;
            Raise(Prompt);
            center.Sync(Main);
            mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
            center.Sync(Main);
        }
        if (foreground) card.OnRender = Disconnect;
        else system.OnShow = Disconnect;
        Raise(Done, Prompt);
        center.Sync(foreground ? Main : Away);
        Assert.IsEmpty(system.Chimes);
        Assert.HasCount(foreground ? 0 : 1, system.Shown);
        Assert.AreEqual(foreground ? 0 : 1, system.Clears);
        Assert.IsNull(card.View);
        Assert.HasCount(2, card.Views);
    }

    [TestMethod]
    public void ForegroundAfterDisconnectRetriesFailedCleanupWithoutDrainingOrReplaying()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done);
        center.Sync(Away);
        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        card.OnRender = () => throw new InvalidOperationException("render");
        system.OnWithdraw = () => throw new InvalidOperationException("withdraw");
        Assert.ThrowsExactly<AggregateException>(() => center.Sync(Away));
        card.OnRender = system.OnWithdraw = null;
        center.Sync(Main);
        center.Sync(Main);
        Assert.IsNull(card.View);
        Assert.HasCount(2, card.Views);
        Assert.AreEqual(1, system.Clears);
        Assert.AreEqual(1, mux.Drains);
        Assert.IsEmpty(system.Chimes);
    }

    [TestMethod]
    public void AFailedSameKindReplacementRetractsThePossiblyObsoleteToast()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Prompt);
        center.Sync(Away);
        var newer = Prompt with { };
        mux.Queue(new AttentionChange.Retracted(Right));
        Raise(newer);
        system.OnShow = () => throw new InvalidOperationException();
        Assert.ThrowsExactly<InvalidOperationException>(() => center.Sync(Away));
        Assert.AreEqual(Right, system.Withdrawals.Single());
        Assert.AreSame(newer, card.View!.Top);
        center.Sync(Main);
        Assert.AreEqual(0, system.Clears);
    }

    [TestMethod]
    public void SimultaneousNavigationAndRetractionAttemptOnlyOneWithdrawalEvenOnFailure()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done);
        center.Sync(Away);
        mux.Queue(new AttentionChange.Retracted(Left));
        var failure = new InvalidOperationException("toast busy");
        system.OnWithdraw = () => throw failure;
        var viewed = Settings with { MainMinimized = true };
        Assert.AreSame(failure, Assert.ThrowsExactly<InvalidOperationException>(() => center.Sync(viewed)));
        Assert.IsNull(card.View);
        center.Sync(viewed);
        system.OnWithdraw = null;
        center.Sync(Main);
        Assert.AreEqual(1, system.Clears);
    }

    [TestMethod]
    public async Task ShutdownReportsBothCleanupFailuresAfterJoiningBothChannels()
    {
        var center = new NotificationCenter(mux, card, system);
        Raise(Done);
        center.Sync(Away);
        var renderError = new InvalidOperationException("card");
        var toastError = new InvalidOperationException("toast");
        card.OnRender = () => throw renderError;
        system.OnWithdraw = () => throw toastError;
        var errors = await Assert.ThrowsExactlyAsync<AggregateException>(() => center.DisposeAsync().AsTask());
        CollectionAssert.AreEqual(new[] { renderError, toastError }, errors.InnerExceptions);
        Assert.AreEqual(1, card.Disposals);
        Assert.AreEqual(1, system.Disposals);
    }

    abstract class Channel : IAsyncDisposable
    {
        public event Action<TerminalSessionId>? Activated;
        public void Activate(TerminalSessionId id) => Activated?.Invoke(id);
        public int Disposals { get; private set; }
        public Action? OnDispose { get; set; }
        public Task Cleanup { get; set; } = Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposals++; OnDispose?.Invoke(); return new(Cleanup); }
    }

    sealed class FakeInAppChannel : Channel, IInAppNotificationChannel
    {
        public event Action<AgentAttention>? Dismissed;
        public void Dismiss(AgentAttention notice) => Dismissed?.Invoke(notice);
        public List<InAppNoticeView?> Views { get; } = [];
        public InAppNoticeView? View => Views.LastOrDefault();
        public List<AgentAttention> Announcements { get; } = [];
        public Action? OnRender { get; set; }
        public void Render(InAppNoticeView? view, ImmutableArray<AgentAttention> announcements)
        {
            OnRender?.Invoke();
            Views.Add(view);
            Announcements.AddRange(announcements);
        }
    }

    sealed class FakeSystemChannel : Channel, ISystemNotificationChannel
    {
        public List<(SystemAgentNotice Notice, NotificationSound Sound)> Shown { get; } = [];
        public List<NotificationSound> Chimes { get; } = [];
        public List<TerminalSessionId> Withdrawals { get; } = [];
        public int Clears { get; private set; }
        public Action? OnShow { get; set; }
        public void Show(SystemAgentNotice notice, NotificationSound sound) { Shown.Add((notice, sound)); OnShow?.Invoke(); }
        public Action? OnChime { get; set; }
        public void Chime(NotificationSound sound) { Chimes.Add(sound); OnChime?.Invoke(); }
        public Action? OnWithdraw { get; set; }
        public void Withdraw(TerminalSessionId sessionId) { OnWithdraw?.Invoke(); Withdrawals.Add(sessionId); }
        public void WithdrawAll() { OnWithdraw?.Invoke(); Clears++; }
    }
}
