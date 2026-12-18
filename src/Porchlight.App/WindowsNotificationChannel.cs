using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Porchlight.Core;
using Porchlight.Multiplexer.HerdrCore;
using Windows.Win32;
using Windows.Win32.Media.Audio;

namespace Porchlight.App;

internal sealed class WindowsNotificationChannel(DispatcherQueue dispatcher) : ISystemNotificationChannel
{
    static readonly TimeSpan removalTimeout = TimeSpan.FromSeconds(2);
    readonly string instance = Guid.NewGuid().ToString("N");
    // UI-owned command tail. Order best-effort OS calls off the UI/reader threads.
    Task? pending;
    AppNotificationManager? manager;
    volatile bool closing;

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
        Encoding.UTF8.GetBytes(HerdrCoreMultiplexer.SessionIdOf(target).Value)));

    static (string Alias, AppNotificationSoundEvent Event) Sound(NotificationSound sound) => sound switch
    {
        NotificationSound.Default => ("Notification.Default", AppNotificationSoundEvent.Default),
        NotificationSound.IM => ("Notification.IM", AppNotificationSoundEvent.IM),
        NotificationSound.Mail => ("Notification.Mail", AppNotificationSoundEvent.Mail),
        NotificationSound.Reminder => ("Notification.Reminder", AppNotificationSoundEvent.Reminder),
        NotificationSound.SMS => ("Notification.SMS", AppNotificationSoundEvent.SMS),
        _ => throw new ArgumentOutOfRangeException(nameof(sound))
    };

    public void Chime(NotificationSound sound)
    {
        if (sound == NotificationSound.None) return;
        var alias = Sound(sound).Alias;
        if (closing) return;
        // Play asynchronously without waiting for toast removals or registering for activation.
        PInvoke.PlaySound(alias, default, SND_FLAGS.SND_ALIAS | SND_FLAGS.SND_ASYNC |
            SND_FLAGS.SND_NODEFAULT | SND_FLAGS.SND_SYSTEM | SND_FLAGS.SND_SENTRY);
    }

    public void Show(AgentNotification notice, NotificationSound sound) => Queue(() =>
    {
        if (closing) return Task.CompletedTask;
        EnsureRegistered();
        if (manager == null) return Task.CompletedTask;
        var builder = new AppNotificationBuilder().SetScenario(AppNotificationScenario.Default);
        var toast = (sound == NotificationSound.None ? builder.MuteAudio() : builder.SetAudioEvent(Sound(sound).Event))
            .AddArgument("instance", instance).AddArgument("machineId", notice.Target.MachineId).AddArgument("localId", notice.Target.LocalId)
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
                values.TryGetValue("machineId", out var machine) &&
                values.TryGetValue("localId", out var localId))
            {
                var target = new TerminalRef(machine, localId);
                dispatcher.TryEnqueue(() => { if (!closing) Activated?.Invoke(target); });
            }
        }
        catch (Exception) { /* Ignore an unreadable activation or a dispatcher already shutting down. */ }
    }

    public void Withdraw(TerminalRef target) => QueueRemoval(target);
    public void WithdrawAll() => QueueRemoval(null);

    void QueueRemoval(TerminalRef? target)
    {
        if (pending != null) Queue(() => closing ? Task.CompletedTask : Remove(target));
    }

    async Task Remove(TerminalRef? target)
    {
        if (manager == null) return;
        var action = target == null ? manager.RemoveByGroupAsync(instance) : manager.RemoveByTagAndGroupAsync(Tag(target), instance);
        await action.AsTask().WaitAsync(removalTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        closing = true;
        if (pending == null) return;
        // Supersede queued per-toast removals with one group cleanup before unregistering.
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
