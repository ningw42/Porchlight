using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    BackstagePicker? picker;
    // Retain the last header through trailing DATA and the exit banner, not the entire catalog.
    sealed record CardState(BackstageEntry Entry, TerminalSessionSnapshot Session, TerminalSessionId[] Ancestors)
    {
        public static CardState From(MultiplexerSnapshot snapshot, BackstageEntry entry) =>
            new(entry, snapshot.Sessions[entry.SessionId], [.. BackstagePicker.Ancestors(snapshot, entry)]);
    }
    CardState? card;
    BackstageScope? cardScope;
    ViewerHost? cardView;
    Task releasingCard = Task.CompletedTask;

    void ShowSpaceBackstage(object sender, RoutedEventArgs args)
    {
        if (SelectedSpace is { } space)
            ShowPicker(SpaceBackstage, new(space.MachineId, space.Id), FlyoutPlacementMode.BottomEdgeAlignedRight);
    }

    void SwitchBackstage(object sender, RoutedEventArgs args)
    {
        if (cardScope != null) ShowPicker(CardSwitcher, cardScope);
    }

    void ShowPicker(FrameworkElement anchor, BackstageScope scope, FlyoutPlacementMode placement = FlyoutPlacementMode.BottomEdgeAlignedLeft)
    {
        var snapshot = shown.Snapshot;
        if (closing || picker != null || !snapshot.Backstage.Any(scope.Contains)) return;
        selection.CancelStartup();
        picker = new(scope, card?.Session.Id, target =>
        {
            picker = null;
            if (closing) return;
            if (target is { } id) OpenCard(id, scope.AgentTarget);
            else RestorePaneFocus((cardView ?? viewerHost)?.Mounted);
        });
        picker.Update(snapshot, requested);
        picker.Show(anchor, placement);
    }

    async void OpenCard(TerminalSessionId id, TerminalSessionId? agent = null)
    {
        if (closing || multiplexer is not { } mux || shown.Snapshot.Connection != ConnectionState.Connected) return;
        var snapshot = shown.Snapshot;
        if (snapshot.FindBackstage(id) is not { } item) return;
        selection.CancelStartup();
        if (createIntent == selectionIntent) ++selectionIntent;
        bool same = card?.Session.Id == id && ExitBanner.Visibility != Visibility.Visible;
        card = CardState.From(snapshot, item);
        cardScope = new(item.OriginMachineId, item.OriginSpaceId, agent);
        ExitBanner.Visibility = Visibility.Collapsed;
        BackstageLayer.Visibility = Visibility.Visible;
        RefreshBackstage(snapshot);
        if (same)
        {
            RestorePaneFocus(cardView?.Mounted);
            return;
        }

        // Cover before waiting for the previous renderer. Switching cards must
        // never briefly re-enable input or mark the workspace seen.
        var previous = RetireCardView();
        var view = cardView = new ViewerHost(BackstageHost, 0.88);
        bool Current() => !closing && view == cardView;
        string? failure;
        try
        {
            ShowStatus(); // A new card request supersedes the previous attachment notice.
            CardLoading.IsActive = true;
            SyncWatch();
            viewerHost?.SetInteractive(false);
            if (mainActive) DismissBackstage.Focus(FocusState.Programmatic);
            var loadingFocus = view.SafeFocusMarker();
            await previous;
            if (loadingSettings != null) await loadingSettings;
            if (!Current()) return;
            snapshot = shown.Snapshot;
            if (multiplexer != mux || snapshot.Connection != ConnectionState.Connected || snapshot.FindBackstage(id) == null)
            {
                DismissCard(automatic: true);
                ShowStatus("That terminal or machine is no longer available.", inWorkspace: true);
                return;
            }
            view.Activate(mainActive);
            var bridge = MountViewer(view, mux, snapshot.Sessions[id]);
            bool ready = await bridge.Ready;
            if (!Current()) return;
            CardLoading.IsActive = false;
            if (ready && mainActive && !bridge.Retiring && view.SafeFocusMarker() == loadingFocus) view.Focus();

            var end = await bridge.Completion;
            if (!Current()) return;
            if (end.Kind == AttachmentEndKind.Exited)
            {
                ExitMessage.Text = end.Message;
                ExitBanner.Visibility = Visibility.Visible;
                return;
            }
            failure = end.Message;
        }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex))
        {
            if (!Current()) return;
            failure = "Could not host the Backstage terminal.";
        }
        DismissCard(automatic: true);
        // Dismissal restores the workspace status, which can be empty while browsing.
        if (failure != null) ShowStatus(failure, inWorkspace: true);
    }

    void RefreshBackstage(MultiplexerSnapshot snapshot)
    {
        picker?.Update(snapshot, requested);
        if (card == null || cardScope == null) return;
        if (snapshot.FindBackstage(card.Session.Id) is { } live) card = CardState.From(snapshot, live);
        var (entry, terminal, ancestors) = card;
        if (snapshot.FindMachine(entry.OriginMachineId) is not { State: MachineState.Connected } origin ||
            snapshot.FindMachine(terminal.ExecutionMachineId) is not { State: MachineState.Connected } execution)
        {
            DismissCard(automatic: true);
            return;
        }
        var root = entry.OriginPaneSessionId is { } pane ? snapshot.FindPlacement(pane) : null;
        var space = root?.Space ?? (entry.OriginSpaceId is { } id ? snapshot.FindSpace(id) : null);
        if (cardScope.AgentTarget == null || root?.Session.Id != cardScope.AgentTarget ||
            !snapshot.Agents.Any(a => a.SessionId == cardScope.AgentTarget))
            cardScope = new(origin.Id, space?.Id);
        CardSwitcher.IsEnabled = snapshot.Backstage.Any(cardScope.Contains);
        CardTitle.Text = terminal.Title;
        bool remote = execution.Id != origin.Id;
        ExecutionHost.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        ExecutionHost.Text = execution.DisplayName;
        AutomationProperties.SetName(CardSwitcher, remote ? $"{execution.DisplayName} · {terminal.Title}" : terminal.Title);
        Breadcrumbs.Children.Clear();
        if (space == null || space.Id != SelectedSpace?.Id)
        {
            Crumb(origin.DisplayName);
            if (space != null) Crumb(space.DisplayName);
        }
        if (root != null) Crumb(root.Tab.Title, root.Session.Id, root: true);
        foreach (var ancestor in ancestors)
            if (snapshot.FindBackstage(ancestor) != null) Crumb(snapshot.Sessions[ancestor].Title, ancestor);
    }

    void Crumb(string label, TerminalSessionId? target = null, bool root = false)
    {
        var text = new TextBlock { Text = label, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 6, 0) };
        if (target is not { } id) Breadcrumbs.Children.Add(text);
        else
        {
            var button = new Button {
                Content = text, Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Padding = new(2, 4, 2, 4)
            };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, $"Crumb-{id.Value}");
            button.Click += (_, _) =>
            {
                if (root) JumpTo(id);
                else if (cardScope != null) OpenCard(id, cardScope.AgentTarget);
            };
            Breadcrumbs.Children.Add(button);
        }
        Breadcrumbs.Children.Add(new FontIcon { Glyph = "\uE76C", FontSize = 10 });
    }

    Task RetireCardView()
    {
        var view = cardView;
        cardView = null;
        if (view?.Mounted != null) releasingCard = view.DismissAsync();
        return releasingCard;
    }

    bool CardHasFocus()
    {
        // The native focus marker stands in for TermControl without projecting it.
        for (var node = cardView?.SafeFocusMarker() as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (node == BackstageCard) return true;
        return false;
    }

    void BackdropTapped(object sender, TappedRoutedEventArgs args) => DismissCard();
    void DismissClicked(object sender, RoutedEventArgs args) => DismissCard();

    void DismissCard(bool automatic = false)
    {
        if (card == null) return;
        bool restore = mainActive && (!automatic || CardHasFocus());
        card = null;
        cardScope = null;
        BackstageLayer.Visibility = Visibility.Collapsed;
        CardLoading.IsActive = false;
        _ = RetireCardView();
        viewerHost?.SetInteractive(true);
        SyncWatch();
        SelectionStatus();
        if (!restore) return;
        if (ReadyPane != null) RestorePaneFocus(viewerHost?.Mounted);
        else if (requested != null) focusOnUncover = (revision, WorkspaceFocus());
    }
}
