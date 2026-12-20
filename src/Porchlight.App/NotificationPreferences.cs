using Porchlight.Core;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.App;

internal sealed class NotificationPreferences(SettingsCoordinator coordinator, NotificationCenter center)
{
    public NotificationOptions Options => coordinator.NotificationOptions;

    public void SetEnabled(bool enabled)
    {
        if (coordinator.SetNotificationsEnabled(enabled)) center.SetOptions(Options);
    }

    public void SetEnabled(AttentionKind kind, bool enabled)
    {
        if (coordinator.SetNotificationKindEnabled(kind, enabled)) center.SetOptions(Options);
    }

    public void SetSound(AttentionKind kind, NotificationSound sound)
    {
        if (!coordinator.SetNotificationKindSound(kind, sound)) return;
        center.SetOptions(Options);
        center.PreviewSound(sound);
    }

    public void Preview(AttentionKind kind) => center.PreviewSound(Options.For(kind).Sound);
}
