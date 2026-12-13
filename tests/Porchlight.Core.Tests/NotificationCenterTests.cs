using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class NotificationCenterTests
{
    static readonly AgentNotification Done = new(new("local", "t1"), NotificationKind.Done, null, "Agent", "Local", "Work", "Terminal");
    readonly FakeNotificationChannel foreground = new(ChannelScope.Foreground);
    readonly FakeNotificationChannel background = new(ChannelScope.Background);
    readonly FakeNotificationChannel always = new(ChannelScope.Always);
    readonly FakeNotificationChannel[] channels;
    readonly NotificationCenter center;

    public NotificationCenterTests()
    {
        channels = [foreground, background, always];
        center = new(channels);
    }

    void AssertWithdrawnEverywhere(TerminalRef target)
    {
        foreach (var channel in channels) Assert.AreEqual(target, channel.Withdrawn.Single());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void NotifyImmediatelyShowsOnTheCurrentScopeAndAlways(bool windowActive)
    {
        center.SetPresence(windowActive, null);
        center.Notify(Done);

        Assert.AreEqual(Done, (windowActive ? foreground : background).Shown.Single());
        Assert.IsEmpty((windowActive ? background : foreground).Shown);
        Assert.AreEqual(Done, always.Shown.Single());
    }

    [TestMethod]
    public void OnlyTheWatchedMachineAndAddressAreSuppressedWhileActive()
    {
        var remote = Done with { Target = new("remote", "t1") };
        center.SetPresence(true, Done.Target);
        center.Notify(Done);
        center.Notify(remote);
        Assert.AreEqual(remote, foreground.Shown.Single());
        Assert.AreEqual(remote, always.Shown.Single());
        Assert.IsEmpty(background.Shown);

        center.SetPresence(false, Done.Target);
        center.Notify(Done);
        Assert.AreEqual(Done, background.Shown.Single());
        CollectionAssert.AreEqual(new[] { remote, Done }, always.Shown);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void WatchingAnUnresolvedNoticeWithdrawsItEverywhereWithoutShowingItAgain(bool initiallyActive)
    {
        center.SetPresence(initiallyActive, null);
        center.Notify(Done);
        center.SetPresence(true, Done.Target);
        center.SetPresence(true, Done.Target);

        AssertWithdrawnEverywhere(Done.Target);
        Assert.HasCount(initiallyActive ? 1 : 0, foreground.Shown);
    }

    [TestMethod]
    public void SwitchingAwayKeepsForegroundNoticesAndReturningPromotesOnlyBackgroundNoticesOnce()
    {
        var other = Done with { Target = new("remote", "t2") };
        center.SetPresence(true, null);
        center.Notify(Done);
        center.SetPresence(false, null);
        Assert.IsEmpty(foreground.Withdrawn);
        Assert.IsEmpty(background.Shown);

        center.Notify(other);
        center.SetPresence(true, null);
        center.SetPresence(false, null);
        center.SetPresence(true, null);

        CollectionAssert.AreEqual(new[] { Done, other }, foreground.Shown);
        Assert.IsEmpty(foreground.Withdrawn);
        Assert.AreEqual(other, background.Shown.Single());
        Assert.AreEqual(other.Target, background.Withdrawn.Single());
        CollectionAssert.AreEqual(new[] { Done, other }, always.Shown);
        Assert.IsEmpty(always.Withdrawn);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ReplacementWhileInactiveRoutesTheNewUrgencyAndPromotesOnlyItsLatestContent(bool initiallyActive)
    {
        var needsInput = Done with { Kind = NotificationKind.NeedsInput, RequestedInput = InputRequest.Permission };
        center.SetPresence(initiallyActive, null);
        center.Notify(Done);
        center.SetPresence(false, null);
        center.Notify(needsInput);

        CollectionAssert.AreEqual(initiallyActive ? new[] { Done.Target } : Array.Empty<TerminalRef>(), foreground.Withdrawn);
        CollectionAssert.AreEqual(initiallyActive ? new[] { needsInput } : [Done, needsInput], background.Shown);
        Assert.IsEmpty(background.Withdrawn);
        center.SetPresence(true, null);
        CollectionAssert.AreEqual(initiallyActive ? new[] { Done, needsInput } : [needsInput], foreground.Shown);
        Assert.AreEqual(Done.Target, background.Withdrawn.Single());
        CollectionAssert.AreEqual(new[] { Done, needsInput }, always.Shown);
        Assert.IsEmpty(always.Withdrawn);
    }

    [TestMethod]
    public void ForegroundReplacementUpdatesUrgencyInPlaceWithoutTouchingBackground()
    {
        var needsInput = Done with { Kind = NotificationKind.NeedsInput, RequestedInput = InputRequest.Permission };
        center.SetPresence(true, null);
        center.Notify(Done);
        center.Notify(needsInput);

        CollectionAssert.AreEqual(new[] { Done, needsInput }, foreground.Shown);
        CollectionAssert.AreEqual(new[] { Done, needsInput }, always.Shown);
        Assert.IsEmpty(background.Shown);
        foreach (var channel in channels) Assert.IsEmpty(channel.Withdrawn);
    }

    [TestMethod]
    public void RetractingWithdrawsOnlyThatTargetWithoutActivatingIt()
    {
        var other = Done with { Target = new("remote", "t1") };
        center.Activated += (_, _) => Assert.Fail("Hiding a notice must not navigate to or mark its terminal seen.");
        center.SetPresence(false, null);
        center.Notify(Done);
        center.Notify(other);
        center.Retract(Done.Target);
        AssertWithdrawnEverywhere(Done.Target);

        center.SetPresence(true, null);
        Assert.AreEqual(other, foreground.Shown.Single());
    }

    [TestMethod]
    [DataRow(ChannelScope.Foreground)]
    [DataRow(ChannelScope.Background)]
    [DataRow(ChannelScope.Always)]
    public void DismissingFromAnyChannelWithdrawsEverywhereWithoutActivating(ChannelScope source)
    {
        center.Activated += (_, _) => Assert.Fail("Dismissing a notice must not activate it.");
        center.SetPresence(source == ChannelScope.Foreground, null);
        center.Notify(Done);
        channels.Single(channel => channel.Scope == source).Dismiss(Done.Target);

        AssertWithdrawnEverywhere(Done.Target);
        center.SetPresence(true, null);
        foreach (var channel in channels) Assert.IsEmpty(channel.Visible);
    }

    [TestMethod]
    [DataRow(ChannelScope.Foreground)]
    [DataRow(ChannelScope.Background)]
    [DataRow(ChannelScope.Always)]
    public void ClickingAnyChannelWithdrawsBeforeForwardingTheExactTarget(ChannelScope source)
    {
        center.SetPresence(source == ChannelScope.Foreground, null);
        center.Notify(Done);
        List<TerminalRef> activations = [];
        center.Activated += (target, scope) =>
        {
            Assert.AreEqual(source, scope);
            AssertWithdrawnEverywhere(Done.Target);
            activations.Add(target);
            center.SetPresence(true, target);
        };

        channels.Single(channel => channel.Scope == source).Activate(Done.Target);
        Assert.AreEqual(Done.Target, activations.Single());
        Assert.HasCount(source == ChannelScope.Foreground ? 1 : 0, foreground.Shown);
    }

    [TestMethod]
    public void ClickingAnAlreadyPromotedToastStillIdentifiesTheBackgroundSource()
    {
        center.Notify(Done);
        center.SetPresence(true, null);
        ChannelScope? source = null;
        center.Activated += (_, scope) => source = scope;
        background.Activate(Done.Target);
        Assert.AreEqual(ChannelScope.Background, source);
        Assert.IsEmpty(foreground.Visible);
    }

    [TestMethod]
    public void ClearingOnDisconnectWithdrawsEverythingWithoutReplayingOldNoticesOnReconnect()
    {
        center.SetPresence(false, null);
        center.Notify(Done);
        center.Clear();
        foreach (var channel in channels) Assert.AreEqual(1, channel.Clears);
        center.SetPresence(true, null);
        Assert.IsEmpty(foreground.Shown);

        center.Notify(Done);
        Assert.AreEqual(Done, foreground.Shown.Single());
    }

    [TestMethod]
    public async Task DisposalWithdrawsAllStopsCallbacksAndWaitsForChannelCleanupOnlyOnce()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        background.Cleanup = release.Task;
        center.SetPresence(false, null);
        center.Notify(Done);
        center.Activated += (_, _) => Assert.Fail("A closing center must not navigate.");

        var first = center.DisposeAsync().AsTask();
        var second = center.DisposeAsync().AsTask();
        background.Activate(Done.Target);
        Assert.IsFalse(first.IsCompleted);
        Assert.IsFalse(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second);
        await center.DisposeAsync();

        foreach (var channel in channels)
        {
            Assert.AreEqual(1, channel.Clears);
            Assert.AreEqual(1, channel.Disposals);
        }
    }

    [TestMethod]
    public void ReturningWithPendingEdgesPromotesOnlyUnchangedUnwatchedNotices()
    {
        var replaced = Done with { Target = new("local", "t2") };
        var resolved = Done with { Target = new("local", "t3") };
        var watched = Done with { Target = new("local", "t4") };
        foreach (var notice in new[] { Done, replaced, resolved, watched }) center.Notify(notice);
        var prompt = replaced with { Kind = NotificationKind.NeedsInput };
        center.SetPresence(true, watched.Target, [new(resolved.Target, null), new(prompt.Target, prompt)]);
        CollectionAssert.AreEqual(new[] { Done, prompt }, foreground.Shown);
        Assert.IsEmpty(background.Visible);
    }

    [TestMethod]
    public void AQueuedReturnAndItsCatalogDrainCompleteBeforeTheNextPresenceChange()
    {
        var next = Done with { Target = new("local", "t2") };
        background.OnShow = notice =>
        {
            if (notice != Done) return;
            center.SetPresence(true, Done.Target, [new(next.Target, next)]);
            center.SetPresence(false, null);
        };
        center.Notify(Done);
        CollectionAssert.AreEqual(new[] { next }, foreground.Shown);
        CollectionAssert.AreEqual(new[] { Done }, background.Shown);
    }

    [TestMethod]
    public void FailedDeliveryCannotDropTheRestOfADrainedBatch()
    {
        var resolved = Done with { Target = new("local", "t2") };
        center.SetPresence(true, null);
        center.Notify(resolved);
        foreground.OnShow = _ => throw new InvalidOperationException("show failed");
        Assert.ThrowsExactly<InvalidOperationException>(() => center.SetPresence(true, null,
            [new(Done.Target, Done), new(resolved.Target, null)]));
        AssertWithdrawnEverywhere(resolved.Target);
    }

    [TestMethod]
    public void PromotionPreservesRecencyWhenAnOlderBackgroundNoticeIsReplaced()
    {
        var other = Done with { Target = new("remote", "t2") };
        var updated = Done with { Title = "Updated" };
        center.SetPresence(false, null);
        center.Notify(Done);
        center.Notify(other);
        center.Notify(updated);
        center.SetPresence(true, null);

        CollectionAssert.AreEqual(new[] { other, updated }, foreground.Shown);
    }

    [TestMethod]
    public void ActivationDuringShowDoesNotLeaveALaterChannelDisplayingARetractedNotice()
    {
        List<TerminalRef> activations = [];
        center.Activated += (target, _) => activations.Add(target);
        foreground.OnShow = notice => foreground.Activate(notice.Target);
        center.SetPresence(true, null);
        center.Notify(Done);

        Assert.AreEqual(Done.Target, activations.Single());
        AssertWithdrawnEverywhere(Done.Target);
        foreach (var channel in channels) Assert.IsEmpty(channel.Visible);
    }

    [TestMethod]
    public async Task ClosingDuringDeliveryAndAgainFromCleanupDoesNotRepeatOrUndoShutdown()
    {
        Task? fromShow = null, fromCleanup = null;
        foreground.OnShow = _ => fromShow = center.DisposeAsync().AsTask();
        background.OnDispose = () =>
        {
            background.OnDispose = null;
            fromCleanup = center.DisposeAsync().AsTask();
        };
        center.SetPresence(true, null);
        center.Notify(Done);
        await Task.WhenAll(fromShow!, fromCleanup!);

        foreach (var channel in channels)
        {
            Assert.AreEqual(1, channel.Disposals);
            Assert.AreEqual(1, channel.Clears);
            Assert.IsEmpty(channel.Visible);
        }
    }

    [TestMethod]
    public async Task ShutdownDiscardsPendingPresenceChangesAndDismissals()
    {
        Task? shutdown = null;
        background.OnShow = notice =>
        {
            center.SetPresence(true, null);
            background.Dismiss(notice.Target);
        };
        always.OnShow = _ => shutdown = center.DisposeAsync().AsTask();
        center.SetPresence(false, null);
        center.Notify(Done);
        await shutdown!;

        Assert.IsEmpty(foreground.Shown);
        foreach (var channel in channels)
        {
            Assert.IsEmpty(channel.Withdrawn);
            Assert.AreEqual(1, channel.Clears);
        }
    }

    [TestMethod]
    public async Task FailingShowStillDrainsShutdownBeforeReportingTheError()
    {
        var error = new InvalidOperationException("Show failed");
        Task? shutdown = null;
        foreground.OnShow = _ => shutdown = center.DisposeAsync().AsTask();
        always.OnShow = _ => throw error;
        center.SetPresence(true, null);

        Assert.AreSame(error, Assert.ThrowsExactly<InvalidOperationException>(() => center.Notify(Done)));
        foreach (var channel in channels)
        {
            Assert.AreEqual(1, channel.Disposals);
            Assert.IsEmpty(channel.Visible);
        }
        await shutdown!.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    public void FailingChangesDoNotStrandALaterRetractionOrHideEarlierErrors()
    {
        var other = Done with { Target = new("local", "t2") };
        var firstError = new InvalidOperationException("First show failed");
        var secondError = new InvalidOperationException("Second show failed");
        foreground.OnShow = notice =>
        {
            if (notice != Done) return;
            center.Notify(other);
            center.Retract(Done.Target);
        };
        always.OnShow = notice => throw (notice == Done ? firstError : secondError);
        center.SetPresence(true, null);

        var errors = Assert.ThrowsExactly<AggregateException>(() => center.Notify(Done));
        CollectionAssert.AreEqual(new[] { firstError, secondError }, errors.InnerExceptions);
        AssertWithdrawnEverywhere(Done.Target);
    }

    sealed class FakeNotificationChannel(ChannelScope scope) : INotificationChannel
    {
        public ChannelScope Scope => scope;
        public event Action<TerminalRef>? Activated;
        public event Action<TerminalRef>? Dismissed;
        public List<AgentNotification> Shown { get; } = [];
        public Action<AgentNotification>? OnShow { get; set; }
        public HashSet<TerminalRef> Visible { get; } = [];
        public void Show(AgentNotification notification)
        {
            Shown.Add(notification);
            Visible.Add(notification.Target);
            OnShow?.Invoke(notification);
        }
        public List<TerminalRef> Withdrawn { get; } = [];
        public void Withdraw(TerminalRef target)
        {
            Withdrawn.Add(target);
            Visible.Remove(target);
        }
        public int Clears { get; private set; }
        public void WithdrawAll()
        {
            Clears++;
            Visible.Clear();
        }
        public int Disposals { get; private set; }
        public Task Cleanup { get; set; } = Task.CompletedTask;
        public Action? OnDispose { get; set; }
        public ValueTask DisposeAsync()
        {
            Disposals++;
            OnDispose?.Invoke();
            return new(Cleanup);
        }
        public void Activate(TerminalRef target) => Activated?.Invoke(target);
        public void Dismiss(TerminalRef target) => Dismissed?.Invoke(target);
    }
}
