using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using static Porchlight.Multiplexer.SnapshotValue;

namespace Porchlight.Multiplexer;

file static class SnapshotValue
{
    public static T Required<T>(T value, [CallerArgumentExpression(nameof(value))] string? name = null) where T : class =>
        value ?? throw new ArgumentNullException(name);
}

public readonly record struct MultiplexerCapabilities(bool CanCreateSpace, bool CanCreateTab, bool CanCloseTab);

public sealed record LaunchTarget(MachineId? Machine, TerminalSessionId? Session = null, bool Exact = false, bool Settling = false);

public enum MachineState { Connected, Connecting, NeedsAttention, Unavailable }
public sealed record MachineSnapshot(MachineId Id, string DisplayName, bool IsLocal, MachineState State,
    string StatusLabel, string? OfflineGuidance, ImmutableArray<SpaceSnapshot> Spaces, bool Settling = false)
{
    public string DisplayName { get; init => field = Required(value); } = Required(DisplayName);
    public string StatusLabel { get; init => field = Required(value); } = Required(StatusLabel);
    public bool IsReconnectEligible => State is MachineState.NeedsAttention or MachineState.Unavailable;
    public long AddedRevision { get; internal init; }
    public long DroppedRevision { get; internal init; }
}

public sealed record SpaceSnapshot(SpaceId Id, MachineId MachineId, string DisplayName, ImmutableArray<TabSnapshot> Tabs,
    bool Settling = false)
{
    public string DisplayName { get; init => field = Required(value); } = Required(DisplayName);
}

public sealed record TabSnapshot(TabId Id, SpaceId SpaceId, string Title, string AccessibleLabel, LayoutNode Layout)
{
    public string Title { get; init => field = Required(value); } = Required(Title);
    public string AccessibleLabel { get; init => field = Required(value); } = Required(AccessibleLabel);
    public LayoutNode Layout { get; init => field = Required(value); } = Required(Layout);
}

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
        ArgumentNullException.ThrowIfNull(survivingLayout);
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

    IEnumerable<LayoutNode> Nodes()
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
    public TerminalSessionId SessionId { get; } = sessionId != default ? sessionId : throw new ArgumentException(nameof(sessionId));
}

// Horizontal divides width (left/right); Vertical divides height (top/bottom).
public enum SplitDirection { Horizontal, Vertical }
public sealed class SplitNode(SplitDirection direction, double ratio, LayoutNode first, LayoutNode second) : LayoutNode
{
    public SplitDirection Direction { get; } = Enum.IsDefined(direction)
        ? direction : throw new ArgumentOutOfRangeException(nameof(direction));
    // First child's share.
    public double Ratio { get; } = ratio is > 0 and < 1 ? ratio : throw new ArgumentOutOfRangeException(nameof(ratio));
    public LayoutNode First { get; } = first ?? throw new ArgumentNullException(nameof(first));
    public LayoutNode Second { get; } = second ?? throw new ArgumentNullException(nameof(second));
}

public sealed record ProgramIdentity(string DisplayName, string? Id = null)
{
    public string DisplayName { get; init => field = Required(value); } = Required(DisplayName);
    public string? Id { get; init => field = ValidateId(value); } = ValidateId(Id);

    static string? ValidateId(string? id)
    {
        if (id != null) ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return id;
    }
}

public sealed record TerminalSessionSnapshot(TerminalSessionId Id, MachineId ExecutionMachineId, string Title,
    ProgramIdentity? Program = null, string? Folder = null, string? DisplayLocator = null)
{
    public string Title { get; init => field = Required(value); } = Required(Title);
}

public sealed record PanePlacement(MachineSnapshot Machine, SpaceSnapshot Space, TabSnapshot Tab, TerminalSessionSnapshot Session)
{
    public MachineSnapshot Machine { get; init => field = Required(value); } = Required(Machine);
    public SpaceSnapshot Space { get; init => field = Required(value); } = Required(Space);
    public TabSnapshot Tab { get; init => field = Required(value); } = Required(Tab);
    public TerminalSessionSnapshot Session { get; init => field = Required(value); } = Required(Session);
}

public sealed record BackstageEntry(TerminalSessionId SessionId, MachineId OriginMachineId, SpaceId? OriginSpaceId = null,
    TerminalSessionId? OriginPaneSessionId = null, TerminalSessionId? ParentSessionId = null);

public enum AgentStatus { NeedsInput, Done, Working, Idle }
public enum InputRequest { Permission, Question, Auth }
public sealed record AgentSnapshot(TerminalSessionId SessionId, ProgramIdentity Program, AgentStatus Status, InputRequest? RequestedInput = null)
{
    public ProgramIdentity Program { get; init => field = Required(value); } = Required(Program);
    public AttentionKind? AttentionKind => Status switch {
        AgentStatus.NeedsInput => Multiplexer.AttentionKind.NeedsInput,
        AgentStatus.Done => Multiplexer.AttentionKind.Done,
        _ => null
    };
    public bool NeedsAttention => AttentionKind != null;
}
