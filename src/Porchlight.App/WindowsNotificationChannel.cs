using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed class WindowsNotificationChannel(DispatcherQueue dispatcher) : IBackgroundNotificationChannel
{
    static readonly TimeSpan removalTimeout = TimeSpan.FromSeconds(2);
    readonly string instance = Guid.NewGuid().ToString("N");
    // UI-owned command tail. Order best-effort OS calls off the UI/reader threads.
    Task? pending;
    AppNotificationManager? manager;
    volatile bool closing;
    bool removalFailed; // OS-command queue only.

    public event Action<TerminalRef>? Activated;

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
        if (closing) return Task.CompletedTask;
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
        if (pending != null) Queue(() => Remove(target));
    }

    async Task Remove(TerminalRef? target)
    {
        if (manager == null) return;
        try
        {
            var action = target == null ? manager.RemoveByGroupAsync(instance) : manager.RemoveByTagAndGroupAsync(Tag(target), instance);
            await action.AsTask().WaitAsync(removalTimeout);
            if (target == null) removalFailed = false;
        }
        catch { removalFailed = true; throw; }
    }

    public async ValueTask DisposeAsync()
    {
        closing = true;
        if (pending == null) return;
        // The center has already queued removal of any active toasts. Unregister after those commands.
        var cleanup = Queue(async () =>
        {
            if (manager == null) return;
            try { if (removalFailed) await Remove(null); }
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
