using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed class WindowsNotificationChannel(DispatcherQueue dispatcher) : INotificationChannel
{
    static readonly TimeSpan removalTimeout = TimeSpan.FromSeconds(2);
    readonly string instance = Guid.NewGuid().ToString("N");
    // UI-owned command tail. Keep COM off the UI/reader threads, and finish a withdrawal before
    // posting its replacement under the same tag. Only the worker accesses the manager.
    Task? pending;
    AppNotificationManager? manager;
    readonly List<(TerminalRef? Target, Task Completion)> lateRemovals = [];
    volatile bool closing;

    public ChannelScope Scope => ChannelScope.Background;
    public event Action<TerminalRef>? Activated;
    public event Action<TerminalRef>? Dismissed { add { } remove { } } // Action Center provides no dismissal callback.

    Task Queue(Func<Task> command)
    {
        var previous = pending;
        return pending = Task.Run(async () =>
        {
            if (previous != null) await previous;
            try { await command(); }
            catch (Exception) { /* Windows notifications are best effort; in-app routing stays live. */ }
        });
    }

    void EnsureRegistered()
    {
        if (manager != null || !AppNotificationManager.IsSupported()) return;
        var candidate = AppNotificationManager.Default;
        candidate.NotificationInvoked += OnInvoked;
        try { candidate.Register(); }
        catch { candidate.NotificationInvoked -= OnInvoked; throw; }
        manager = candidate;
    }

    static string Tag(TerminalRef target) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{target.MachineId.Length}:{target.MachineId}{target.Address}")));

    public void Show(AgentNotification notice) => Queue(() =>
    {
        if (closing || RemovalPending(notice.Target)) return Task.CompletedTask;
        EnsureRegistered();
        if (manager == null) return Task.CompletedTask;
        var toast = new AppNotificationBuilder().SetScenario(AppNotificationScenario.Default)
            .AddArgument("instance", instance).AddArgument("machineId", notice.Target.MachineId).AddArgument("address", notice.Target.Address)
            .AddText(notice.Heading()).AddText(notice.Context()).BuildNotification();
        toast.Group = instance;
        toast.Tag = Tag(notice.Target);
        toast.ExpiresOnReboot = true;
        manager.Show(toast);
        return Task.CompletedTask;
    });

    void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        try
        {
            if (closing) return;
            var values = args.Arguments;
            if (values.TryGetValue("instance", out var id) && id == instance &&
                values.TryGetValue("machineId", out var machine) && machine.Length != 0 &&
                values.TryGetValue("address", out var address) && address.Length != 0)
                dispatcher.TryEnqueue(() => { if (!closing) Activated?.Invoke(new(machine, address)); });
        }
        catch (Exception) { /* Ignore an unreadable activation or a dispatcher already shutting down. */ }
    }

    public void Withdraw(TerminalRef target) => QueueRemoval(target);
    public void WithdrawAll() => QueueRemoval(null);

    void QueueRemoval(TerminalRef? target)
    {
        if (pending != null) Queue(() => closing ? Task.CompletedTask : Remove(target));
    }

    // A timed-out removal can still erase a replacement. Only suppress that tag (or group),
    // and only until Windows finishes the outstanding operation.
    bool RemovalPending(TerminalRef? target)
    {
        lateRemovals.RemoveAll(r => r.Completion.IsCompleted);
        return lateRemovals.Any(r => r.Target == null || r.Target == target);
    }

    async Task Remove(TerminalRef? target)
    {
        if (manager == null || (!closing && RemovalPending(target))) return;
        var action = target == null ? manager.RemoveByGroupAsync(instance) : manager.RemoveByTagAndGroupAsync(Tag(target), instance);
        var completion = action.AsTask();
        try { await completion.WaitAsync(removalTimeout); }
        catch (TimeoutException) { if (!closing) lateRemovals.Add((target, completion)); }
    }

    public async ValueTask DisposeAsync()
    {
        closing = true;
        if (pending == null) return;
        var cleanup = Queue(async () =>
        {
            if (manager == null) return;
            try { await Remove(null); }
            finally
            {
                try { manager.NotificationInvoked -= OnInvoked; }
                finally { manager.Unregister(); }
            }
        });
        // Even a wedged synchronous COM call must not keep the window open.
        try { await cleanup.WaitAsync(removalTimeout + removalTimeout); }
        catch (TimeoutException) { }
    }
}
