namespace Porchlight.Core;

public enum NotificationSound { None, Default, IM, Mail, Reminder, SMS }

public readonly record struct NotificationKindRule(bool Enabled, NotificationSound Sound);

public sealed record NotificationOptions(bool Enabled, NotificationKindRule NeedsInput, NotificationKindRule Done)
{
    public static NotificationOptions Default { get; } = new(true,
        new(true, NotificationSound.Reminder), new(true, NotificationSound.Default));

    public NotificationKindRule For(NotificationKind kind) => kind switch {
        NotificationKind.NeedsInput => NeedsInput,
        NotificationKind.Done => Done,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
