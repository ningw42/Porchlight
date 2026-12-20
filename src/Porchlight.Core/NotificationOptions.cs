using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum NotificationSound { None, Default, IM, Mail, Reminder, SMS }

public readonly record struct NotificationRule(bool Enabled, NotificationSound Sound);

public sealed record NotificationOptions(bool Enabled, NotificationRule NeedsInput, NotificationRule Done)
{
    public static NotificationOptions Default { get; } = new(true,
        new(true, NotificationSound.Reminder), new(true, NotificationSound.Default));

    internal NotificationOptions WithRule(AttentionKind kind, Func<NotificationRule, NotificationRule> update) => kind switch {
        AttentionKind.NeedsInput => this with { NeedsInput = update(NeedsInput) },
        AttentionKind.Done => this with { Done = update(Done) },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public NotificationRule For(AttentionKind kind) => kind switch {
        AttentionKind.NeedsInput => NeedsInput,
        AttentionKind.Done => Done,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
