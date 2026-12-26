using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed record BackstageScope(MachineId MachineId, SpaceId? SpaceId = null, TerminalSessionId? AgentTarget = null)
{
    public bool Contains(BackstageEntry item) => item.OriginMachineId == MachineId &&
        (AgentTarget != null ? item.OriginPaneSessionId == AgentTarget : item.OriginSpaceId == SpaceId);
}

public sealed record BackstagePickerRequest(BackstageScope Scope, TerminalSessionId? SwitchFrom = null)
{
    // A space deck is reused across selections. A switcher belongs to the card, not the sidebar.
    public bool HasSource(MultiplexerSnapshot snapshot, WindowSelection selection, BackstageCardState? card)
    {
        if (SwitchFrom is { } source)
            return card?.Session.Id == source && card.CanNavigateFrom(snapshot) &&
                (snapshot.FindBackstage(source) is not { } live || Scope.Contains(live));
        return Scope switch
        {
            { AgentTarget: { } agent } => snapshot.Agents.Any(a => a.SessionId == agent),
            { SpaceId: { } space } => selection.StillInSpace(space, snapshot),
            _ => true
        };
    }
}

public sealed partial class WindowOperations
{
    public void ShowMachineBackstage(MachineId machine) => ShowPicker(new(new(machine)));

    public void ShowSpaceBackstage()
    {
        if (ActiveSelection is { Machine: { } machine, Space: { } space }) ShowPicker(new(new(machine, space)));
    }

    public void ShowAgentBackstage(TerminalSessionId agent)
    {
        if (ActiveSelection?.Snapshot.FindPlacement(agent) is { } pane)
            ShowPicker(new(new(pane.Machine.Id, AgentTarget: agent)));
    }

    public bool CanShowBackstageSwitcher => ConnectedSelection is { } selection && ui.CurrentCard is { } card &&
        PickerAvailable(new(card.Scope, card.Session.Id), selection, selection.Snapshot);

    public void ShowBackstageSwitcher()
    {
        if (ActiveSelection is not { PublishedSnapshot: { } latest } selection || ui.OpenPicker != null ||
            ui.CurrentCard is not { } card) return;
        var scope = latest == selection.Snapshot ? card.Scope : card.Refresh(latest).Scope;
        if (scope != card.Scope)
        {
            // A fallback can move every choice to another deck. Render that revision before
            // opening the switcher, without entering the card again or uncovering the pane.
            if (!PickerAvailable(new(scope, card.Session.Id), selection, latest)) return;
            rendering = true;
            try { Apply(selection, selection.Refresh()); }
            finally { rendering = false; }
            if (ui.CurrentCard is not { } refreshed || refreshed.Session.Id != card.Session.Id) return;
            card = refreshed;
        }
        ShowPicker(new(card.Scope, card.Session.Id));
    }

    public void ChooseBackstage(TerminalSessionId target)
    {
        if (ActiveSelection is not { } selection || ui.OpenPicker is not { } picker) return;
        var agent = picker.Scope.AgentTarget;
        if (picker.SwitchFrom != null && ui.CurrentCard?.Scope.AgentTarget != agent) agent = null;
        OpenBackstageCard(selection, agent, snapshot =>
            picker.HasSource(snapshot, selection, ui.CurrentCard) &&
            snapshot.FindBackstage(target) is { } entry && picker.Scope.Contains(entry) ? entry : null);
    }

    public void DismissBackstageCard()
    {
        if (ui.IsClosing || rendering) return;
        rendering = true;
        try { ui.CaptureCardDismissal()?.Invoke(ui.IsActive); }
        finally { rendering = false; }
    }

    public void OpenBackstageAncestor(TerminalSessionId target)
    {
        if (ActiveSelection is not { } selection || ui.CurrentCard is not { } card) return;
        OpenBackstageCard(selection, card.Scope.AgentTarget, snapshot => card.ResolveAncestor(snapshot, target));
    }

    void OpenBackstageCard(WindowSelection selection, TerminalSessionId? agent,
        Func<MultiplexerSnapshot, BackstageEntry?> resolve)
    {
        // A click may overtake the next repaint. Check the displayed choice and its live origin
        // without folding a pending launch ahead of this explicit navigation.
        var snapshot = selection.Snapshot;
        if (resolve(snapshot) is not { } entry || selection.PublishedSnapshot is not { } latest ||
            latest != snapshot && resolve(latest) == null) return;
        ++navigationVersion;
        rendering = true;
        try
        {
            Apply(selection, selection.EnterBackstage());
            if (ui.IsClosing || selection.PublishedSnapshot is not { } now || now != latest && resolve(now) == null) return;
            var card = BackstageCardState.From(snapshot, entry, agent);
            if (ui.OpenPicker != null) ui.CloseBackstagePicker();
            ui.ShowBackstageCard(card, ui.CurrentCard is { Exited: false } current && current.Session.Id == entry.SessionId);
        }
        finally { rendering = false; }
    }

    bool PickerAvailable(BackstagePickerRequest request, WindowSelection selection, MultiplexerSnapshot snapshot) =>
        request.HasSource(snapshot, selection, ui.CurrentCard) && snapshot.Backstage.Any(request.Scope.Contains);

    void ShowPicker(BackstagePickerRequest request)
    {
        if (ActiveSelection is not { PublishedSnapshot: { } latest } selection || ui.OpenPicker != null ||
            !PickerAvailable(request, selection, selection.Snapshot) ||
            latest != selection.Snapshot && !PickerAvailable(request, selection, latest)) return;
        rendering = true;
        try
        {
            ui.ShowBackstagePicker(request);
            selection.CancelStartup();
        }
        finally { rendering = false; }
    }
}
