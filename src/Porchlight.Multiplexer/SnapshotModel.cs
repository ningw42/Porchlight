using System.Collections.Immutable;

namespace Porchlight.Multiplexer;

public readonly record struct MultiplexerCapabilities(bool CanCreateSpace, bool CanCreateTab, bool CanCloseTab);

public sealed record LaunchTarget(MachineId? Machine, TerminalSessionId? Session = null, bool Exact = false, bool Settling = false);

public enum MachineState { Connected, Connecting, NeedsAttention, Unavailable }
public sealed record MachineSnapshot(MachineId Id, string DisplayName, bool IsLocal, MachineState State,
    string StatusLabel, string? OfflineGuidance, ImmutableArray<SpaceSnapshot> Spaces, bool Settling = false)
{
    public long AddedRevision { get; internal init; }
    public long DroppedRevision { get; internal init; }
}

public sealed record SpaceSnapshot(SpaceId Id, MachineId MachineId, string DisplayName, ImmutableArray<TabSnapshot> Tabs,
    bool Settling = false);
public sealed record TabSnapshot(TabId Id, SpaceId SpaceId, string Title, string AccessibleLabel, LayoutNode Layout);

public abstract class LayoutNode
{
    private protected LayoutNode() { }
}

public sealed class PaneNode(TerminalSessionId sessionId) : LayoutNode
{
    public TerminalSessionId SessionId { get; } = sessionId;
}

// Horizontal divides width (left/right); Vertical divides height (top/bottom).
public enum SplitDirection { Horizontal, Vertical }
public sealed class SplitNode(SplitDirection direction, double ratio, LayoutNode first, LayoutNode second) : LayoutNode
{
    public SplitDirection Direction { get; } = direction;
    public double Ratio { get; } = ratio; // First child's share.
    public LayoutNode First { get; } = first;
    public LayoutNode Second { get; } = second;
}

public sealed record TerminalSessionSnapshot(TerminalSessionId Id, MachineId ExecutionMachineId, string Title,
    string? Program = null, string? Folder = null, string? DisplayLocator = null);
public sealed record PanePlacement(MachineSnapshot Machine, SpaceSnapshot Space, TabSnapshot Tab, TerminalSessionSnapshot Session);
public sealed record BackstageEntry(TerminalSessionId SessionId, MachineId OriginMachineId, SpaceId? OriginSpaceId = null,
    TerminalSessionId? OriginPaneSessionId = null, TerminalSessionId? ParentSessionId = null);

public enum AgentStatus { NeedsInput, Done, Working, Idle }
public enum InputRequest { Permission, Question, Auth }
public sealed record AgentSnapshot(TerminalSessionId SessionId, string App, AgentStatus Status, InputRequest? RequestedInput = null)
{
    public bool NeedsAttention => Status is AgentStatus.NeedsInput or AgentStatus.Done;
}
