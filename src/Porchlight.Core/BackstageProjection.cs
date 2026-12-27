using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed record BackstageRow(TerminalSessionSnapshot Session, TerminalSessionId? OriginPane,
    string? Header, MachineSnapshot ExecutionMachine, bool ShowExecution, string? ParentTitle, int Depth,
    bool HasBranch, string? Detail)
{
    public string Caption => string.Join(" · ", new[] { Session.DisplayLocator, Detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public sealed record BackstageResults(IReadOnlyList<BackstageRow> Rows, int SelectedIndex);

public sealed class BackstageProjection
{
    readonly record struct Node(TerminalSessionSnapshot Session, TerminalSessionId? OriginPane,
        string? PaneTitle, MachineSnapshot ExecutionMachine, int Parent);

    readonly List<Node> ordered = [];
    readonly bool grouped;
    readonly MachineId origin;

    public BackstageProjection(MultiplexerSnapshot snapshot, BackstageScope scope, TerminalSessionId? selected = null)
    {
        // Snapshot validation guarantees acyclic links within a single origin. Index all
        // siblings before walking any roots: a child can precede its parent.
        origin = scope.MachineId;
        var children = snapshot.Backstage.Where(scope.Contains).ToLookup(entry => entry.ParentSessionId);
        var roots = children[null].ToLookup(entry => entry.OriginPaneSessionId);
        grouped = scope.SpaceId != null && scope.AgentTarget == null && roots.Any(g => g.Key != null);
        IEnumerable<BackstageEntry> Roots()
        {
            if (grouped)
            {
                if (selected != null)
                    foreach (var entry in roots[selected]) yield return entry;
                foreach (var tab in snapshot.FindSpace(scope.SpaceId!.Value)!.Tabs)
                    foreach (var pane in tab.Layout.Panes())
                        if (pane != selected)
                            foreach (var entry in roots[pane]) yield return entry;
            }
            foreach (var entry in roots[scope.AgentTarget]) yield return entry;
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
                ordered.Add(new(session, entry.OriginPaneSessionId, paneTitle, machine, parent));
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
        var nearestMatch = new int[ordered.Count];
        for (int i = 0; i < ordered.Count; ++i)
        {
            var (session, pane, tab, machine, parent) = ordered[i];
            int ancestor = parent < 0 ? -1 : nearestMatch[parent];
            bool titleMatch = Matches(session.Title);
            nearestMatch[i] = titleMatch ? i : ancestor;
            string? matchDetail = null;
            if (search.Length > 0 && !titleMatch && !Matches(session.DisplayLocator))
            {
                if (Matches(session.Folder)) matchDetail = session.Folder;
                else if (Matches(session.Program?.DisplayName)) matchDetail = session.Program!.DisplayName;
                else if (ancestor >= 0) matchDetail = (ancestor == parent ? "From " : "Under ") + ordered[ancestor].Session.Title;
                else if (Matches(tab)) matchDetail = grouped ? null : tab;
                else continue;
            }

            // A visible subtree can start below a hidden parent. Don't run a connector
            // through that subtree to a different, earlier branch.
            while (visible.TryPeek(out int last) && last != parent) visible.Pop();
            int depth = visible.Count;
            visible.Push(i);
            string? parentTitle = parent < 0 ? null : ordered[parent].Session.Title;
            bool branch = depth is 1 or 2;
            var detail = !branch && !string.IsNullOrWhiteSpace(parentTitle) ? $"From {parentTitle}" : session.Folder;
            if (session.Id == previous) selectedIndex = rows.Count;
            rows.Add(new(session, pane, grouped ? tab ?? "Orphans" : null, machine, machine.Id != origin, parentTitle,
                Math.Min(2, depth), branch, matchDetail ?? detail));
        }
        return new(rows, rows.Count == 0 ? -1 : selectedIndex);
    }
}
