using System.Collections.Immutable;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed record InAppNoticeView(AgentAttention Top, int OverflowCount)
{
    public AgentAttention Top { get; } = Top ?? throw new ArgumentNullException(nameof(Top));
    public int OverflowCount { get; } = OverflowCount >= 0 ? OverflowCount : throw new ArgumentOutOfRangeException(nameof(OverflowCount));
}

/// <summary>Renders one card on the notification center's owner thread.</summary>
public interface IInAppNotificationChannel : IAsyncDisposable
{
    void Render(InAppNoticeView? view, ImmutableArray<AgentAttention> announcements);
}
