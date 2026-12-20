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

    public TerminalSessionId FirstPane()
    {
        LayoutNode node = this;
        while (node is SplitNode split) node = split.First;
        return ((PaneNode)node).SessionId;
    }

    public bool Contains(TerminalSessionId id) => Panes().Contains(id);

    public IEnumerable<TerminalSessionId> Panes()
    {
        foreach (var node in Nodes())
            if (node is PaneNode pane) yield return pane.SessionId;
    }

    public TerminalSessionId? FindSurvivingSibling(TerminalSessionId departed, LayoutNode survivingLayout)
    {
        var parents = new Dictionary<LayoutNode, SplitNode>();
        foreach (var node in Nodes())
        {
            if (node is SplitNode split)
            {
                parents[split.First] = parents[split.Second] = split;
                continue;
            }
            if (node is not PaneNode pane || pane.SessionId != departed) continue;

            // Opposite branches are disjoint. Search each at most once, nearest first.
            var survivors = survivingLayout.Panes().ToHashSet();
            var child = node;
            while (parents.TryGetValue(child, out var parent))
            {
                var sibling = child == parent.First ? parent.Second : parent.First;
                foreach (var id in sibling.Panes())
                    if (survivors.Contains(id)) return id;
                child = parent;
            }
            break;
        }
        return null;
    }

    internal IEnumerable<LayoutNode> Nodes()
    {
        var pending = new Stack<LayoutNode>();
        pending.Push(this);
        while (pending.TryPop(out var node))
        {
            yield return node;
            if (node is SplitNode split)
            {
                pending.Push(split.Second);
                pending.Push(split.First);
            }
        }
    }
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
    public AttentionKind? AttentionKind => Status switch {
        AgentStatus.NeedsInput => Multiplexer.AttentionKind.NeedsInput,
        AgentStatus.Done => Multiplexer.AttentionKind.Done,
        _ => null
    };
    public bool NeedsAttention => AttentionKind != null;
}
