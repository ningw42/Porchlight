using System.Collections.Immutable;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

abstract class FakeNotificationChannel : IAsyncDisposable
{
    public int Disposals { get; private set; }
    public Action? OnDispose { get; set; }
    public Task Cleanup { get; set; } = Task.CompletedTask;
    public ValueTask DisposeAsync() { Disposals++; OnDispose?.Invoke(); return new(Cleanup); }
}

sealed class FakeInAppChannel : FakeNotificationChannel, IInAppNotificationChannel
{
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

sealed class FakeSystemChannel : FakeNotificationChannel, ISystemNotificationChannel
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
