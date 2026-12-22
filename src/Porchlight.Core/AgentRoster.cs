using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed record AgentGroup(AgentStatus Status, string Label, bool IsExpanded, IReadOnlyList<AgentSnapshot> Members)
{
    public int Count => Members.Count;
}

public sealed class AgentRoster
{
    static readonly (AgentStatus Status, string Label)[] priority = [
        (AgentStatus.NeedsInput, "Needs input"),
        (AgentStatus.Done, "Done"),
        (AgentStatus.Working, "Working"),
        (AgentStatus.Idle, "Idle")
    ];

    readonly HashSet<AgentStatus> collapsed = [];

    public void Toggle(AgentStatus status) => SetExpanded(status, collapsed.Contains(status));

    public void SetExpanded(AgentStatus status, bool expanded)
    {
        if (expanded) collapsed.Remove(status);
        else collapsed.Add(status);
    }

    public IReadOnlyList<AgentGroup> Project(IReadOnlyList<AgentSnapshot> agents)
    {
        var groups = new List<AgentGroup>();
        foreach (var (status, label) in priority)
        {
            var members = agents.Where(a => a.Status == status).ToArray();
            if (members.Length > 0) groups.Add(new(status, label, !collapsed.Contains(status), members));
        }
        return groups;
    }
}
