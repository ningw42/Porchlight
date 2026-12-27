using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum BackstageDetailKind { Folder, Program, Origin, Parent, Ancestor }

public readonly record struct BackstageDetail(BackstageDetailKind Kind, string? Value)
{
    public string Cue => Kind switch
    {
        BackstageDetailKind.Parent => "From ",
        BackstageDetailKind.Ancestor => "Under ",
        _ => ""
    };

    public override string ToString() => string.IsNullOrWhiteSpace(Value) ? "" : Cue + Value;
}

public sealed record BackstageRow(TerminalSessionSnapshot Session, TerminalSessionId? OriginPane,
    string? Header, MachineSnapshot ExecutionMachine, bool ShowExecution, string? ParentTitle, int Depth,
    bool HasElbow, BackstageDetail Detail)
{
    public bool StartsBranch { get; internal set; }
    public bool EndsBranch => HasElbow && !(Depth == 1 ? OuterRail : InnerRail);
    public bool OuterRail { get; internal set; }
    public bool InnerRail { get; internal set; }
    public string Locator => string.IsNullOrWhiteSpace(Session.DisplayLocator) ? "" : Session.DisplayLocator;
    public string? MatchContext => Detail.Kind is BackstageDetailKind.Origin or BackstageDetailKind.Ancestor ? Detail.ToString() : null;
}

public sealed record BackstageResults(IReadOnlyList<BackstageRow> Rows, int SelectedIndex, string Search);

public sealed class BackstageProjection
{
    readonly record struct Node(TerminalSessionSnapshot Session, TerminalSessionId? OriginPane,
        string? PaneTitle, MachineSnapshot ExecutionMachine, bool ShowExecution, int Parent);

    readonly List<Node> ordered = [];
    readonly bool grouped;

    internal BackstageProjection(MultiplexerSnapshot snapshot, IEnumerable<BackstageEntry> entries,
        TerminalSessionId[]? origins, TerminalSessionId? selected)
    {
        // Snapshot validation guarantees acyclic links within a single origin. Index all
        // siblings before walking any roots: a child can precede its parent.
        var children = entries.ToLookup(entry => entry.ParentSessionId);
        grouped = origins != null;
        IEnumerable<BackstageEntry> Roots()
        {
            if (origins == null) return children[null];
            var roots = children[null].ToLookup(entry => entry.OriginPaneSessionId);
            var rest = origins.Where(id => id != selected).SelectMany(id => roots[id]);
            return (selected == null ? rest : roots[selected].Concat(rest)).Concat(roots[null]);
        }

        var pending = new Stack<(BackstageEntry Entry, int Parent)>();
        foreach (var root in Roots())
        {
            var paneTitle = BackstageCardState.OriginPane(snapshot, root)?.Tab.Title;
            pending.Push((root, -1));
            while (pending.TryPop(out var item))
            {
                var (entry, parent) = item;
                var session = snapshot.Sessions[entry.SessionId];
                var machine = snapshot.FindMachine(session.ExecutionMachineId)!;
                int index = ordered.Count;
                ordered.Add(new(session, entry.OriginPaneSessionId, paneTitle, machine, machine.Id != entry.OriginMachineId, parent));
                foreach (var child in children[entry.SessionId].Reverse()) pending.Push((child, index));
            }
        }
    }

    public bool IsEmpty => ordered.Count == 0;

    public BackstageResults Filter(string query = "", TerminalSessionId? previous = null)
    {
        var search = query.Trim();
        bool Matches(string? text) => search.Length > 0 && text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

        var rows = new List<BackstageRow>();
        int selectedIndex = 0;
        var visible = new Stack<int>();
        var nearestMatch = new string?[ordered.Count];
        // A query can cross a separator in the searchable trail. Only that case
        // needs text from earlier nodes, and only a query-sized suffix can overlap.
        var tails = search.Contains('›') ? new string[ordered.Count] : null;
        for (int i = 0; i < ordered.Count; ++i)
        {
            var (session, pane, tab, machine, showExecution, parent) = ordered[i];
            var ancestor = parent < 0 ? null : nearestMatch[parent];
            bool titleMatch = Matches(session.Title);
            nearestMatch[i] = titleMatch ? session.Title : ancestor;
            if (tails != null)
            {
                var trail = parent < 0 ? session.Title : tails[parent] + " › " + session.Title;
                int match = trail.IndexOf(search, StringComparison.OrdinalIgnoreCase);
                if (match >= 0 && !titleMatch) nearestMatch[i] = trail.Substring(match, search.Length);
                tails[i] = trail.Length < search.Length ? trail : trail[^(search.Length - 1)..];
            }
            string? parentTitle = parent < 0 ? null : ordered[parent].Session.Title;
            BackstageDetail? matchDetail = null;
            if (search.Length > 0 && !titleMatch && !Matches(session.DisplayLocator))
            {
                if (Matches(session.Folder)) matchDetail = new(BackstageDetailKind.Folder, session.Folder);
                else if (Matches(session.Program?.DisplayName)) matchDetail = new(BackstageDetailKind.Program, session.Program!.DisplayName);
                else if (ancestor != null)
                    matchDetail = new(Matches(parentTitle) ? BackstageDetailKind.Parent : BackstageDetailKind.Ancestor, ancestor);
                else if (Matches(tab)) matchDetail = grouped ? null : new(BackstageDetailKind.Origin, tab);
                else continue;
            }

            // A visible subtree can start below a hidden parent. Don't run a connector
            // through that subtree to a different, earlier branch.
            while (visible.TryPeek(out int last) && last != parent) visible.Pop();
            int depth = visible.Count;
            visible.Push(i);
            bool branch = depth is 1 or 2;
            var detail = !branch && !string.IsNullOrWhiteSpace(parentTitle)
                ? new BackstageDetail(BackstageDetailKind.Parent, parentTitle)
                : new BackstageDetail(BackstageDetailKind.Folder, session.Folder);
            if (session.Id == previous) selectedIndex = rows.Count;
            rows.Add(new(session, pane, grouped ? tab ?? "Orphans" : null, machine, showExecution, parentTitle,
                Math.Min(2, depth), branch, matchDetail ?? detail));
        }
        ConnectBranches(rows);
        return new(rows, rows.Count == 0 ? -1 : selectedIndex, search);
    }

    static void ConnectBranches(List<BackstageRow> rows)
    {
        // Carry a rail back from the next visible elbow to its parent. Every recycled
        // item draws its own slice, even if the rest of the family is off screen.
        bool outer = false, inner = false;
        for (int i = rows.Count - 1; i >= 0; --i)
        {
            var row = rows[i];
            row.StartsBranch = row.Depth == 0 ? outer : row.Depth == 1 && inner;
            if (row.Depth < 2) inner = false;
            if (row.Depth == 0) outer = false;
            row.OuterRail = outer;
            row.InnerRail = inner;
            if (row.Depth == 1) outer = true;
            if (row.Depth == 2 && row.HasElbow) inner = true;
        }
    }
}
