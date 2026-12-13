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
    public void WatchingAnActiveNoticeWithdrawsItEverywhereWithoutShowingItAgain(bool initiallyActive)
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
    [DataRow(false)]
    [DataRow(true)]
    public void RetractingOrDismissingWithdrawsOnlyThatTargetWithoutActivatingIt(bool dismiss)
    {
        var other = Done with { Target = new("remote", "t1") };
        center.Activated += _ => Assert.Fail("Hiding a notice must not navigate to or mark its terminal seen.");
        center.SetPresence(false, null);
        center.Notify(Done);
        center.Notify(other);
        if (dismiss) always.Dismiss(Done.Target); else center.Retract(Done.Target);
        AssertWithdrawnEverywhere(Done.Target);

        center.SetPresence(true, null);
        Assert.AreEqual(other, foreground.Shown.Single());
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
        center.Activated += target =>
        {
            AssertWithdrawnEverywhere(Done.Target);
            activations.Add(target);
            center.SetPresence(true, target);
        };

        channels.Single(channel => channel.Scope == source).Activate(Done.Target);
        Assert.AreEqual(Done.Target, activations.Single());
        Assert.HasCount(source == ChannelScope.Foreground ? 1 : 0, foreground.Shown);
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
        center.Activated += _ => Assert.Fail("A closing center must not navigate.");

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
        center.Activated += activations.Add;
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
