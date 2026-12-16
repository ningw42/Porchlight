using Porchlight.Core;
using Porchlight.Core.Configuration;

namespace Porchlight.App;

internal sealed class NotificationPreferences(SettingsCoordinator coordinator, NotificationCenter center)
{
    public NotificationOptions Options => coordinator.NotificationOptions;

    public void SetEnabled(bool enabled)
    {
        if (coordinator.SetNotificationsEnabled(enabled)) center.SetOptions(Options);
    }

    public void SetEnabled(NotificationKind kind, bool enabled)
    {
        if (coordinator.SetNotificationKindEnabled(kind, enabled)) center.SetOptions(Options);
    }

    public void SetSound(NotificationKind kind, NotificationSound sound)
    {
        if (!coordinator.SetNotificationKindSound(kind, sound)) return;
        center.SetOptions(Options);
        center.PreviewSound(sound);
    }

    public void Preview(NotificationKind kind) => center.PreviewSound(Options.For(kind).Sound);
}
