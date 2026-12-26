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
    (BackstagePicker View, BackstageScope? DeckScope)? picker;
    // Retain the last header through trailing output and the exit banner, not the entire catalog.
    sealed record CardState(BackstageEntry Entry, TerminalSessionSnapshot Session, TerminalSessionId[] Ancestors)
    {
        public static CardState From(MultiplexerSnapshot snapshot, BackstageEntry entry) =>
            new(entry, snapshot.Sessions[entry.SessionId], [.. BackstagePicker.Ancestors(snapshot, entry)]);
    }
    CardState? card;
    BackstageScope? cardScope;
    TerminalViewHost? cardView;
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
        var snapshot = shown;
        if (closing || picker != null || !snapshot.Backstage.Any(scope.Contains)) return;
        selection.CancelStartup();
        var deck = anchor as BackstageStack;
        var view = new BackstagePicker(scope, card?.Session.Id, target =>
        {
            picker = null;
            if (deck != null) deck.PickerOpen = false;
            if (closing) return;
            if (target is { } id) OpenCard(id, scope.AgentTarget);
            else RestorePaneFocus((cardView ?? terminalViewHost)?.Mounted);
        });
        picker = (view, deck == null ? null : scope);
        if (deck != null) deck.PickerOpen = true;
        view.Update(snapshot, requested);
        view.Show(anchor, placement);
    }

    async void OpenCard(TerminalSessionId id, TerminalSessionId? agent = null)
    {
        if (closing || !Connected) return;
        var snapshot = shown;
        if (snapshot.FindBackstage(id) is not { } item) return;
        Apply(selection.EnterBackstage());
        bool same = card?.Session.Id == id && ExitBanner.Visibility != Visibility.Visible;
        card = CardState.From(snapshot, item);
        cardScope = new(item.OriginMachineId, item.OriginSpaceId, agent);
        ExitBanner.Visibility = Visibility.Collapsed;
        BackstageLayer.Visibility = Visibility.Visible;
        UpdatePaneStatus();
        RefreshBackstage(snapshot);
        if (same)
        {
            RestorePaneFocus(cardView?.Mounted);
            return;
        }

        // Cover before waiting for the previous renderer. Switching cards must
        // never briefly re-enable input or mark the covered pane seen.
        var previous = RetireCardView();
        var view = cardView = new TerminalViewHost(BackstageHost, 0.88);
        bool Current() => !closing && view == cardView;
        string? failure;
        try
        {
            if (statusScope == StatusScope.Backstage) ShowStatus();
            CardLoading.IsActive = true;
            SyncNotifications();
            terminalViewHost?.SetInteractive(false);
            if (mainActive) DismissBackstage.Focus(FocusState.Programmatic);
            var loadingFocus = view.SafeFocusMarker();
            await previous;
            if (loadingSettings != null) await loadingSettings;
            if (!Current()) return;
            snapshot = shown;
            if (snapshot.FindBackstage(id) == null)
            {
                DismissCard(automatic: true);
                ShowStatus("That terminal or machine is no longer available.", StatusScope.Backstage);
                return;
            }
            view.Activate(mainActive);
            var bridge = MountTerminalView(view, snapshot.Sessions[id]);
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
        // Dismissal restores the pane status, which can be empty while browsing.
        if (failure != null) ShowStatus(failure, StatusScope.Backstage);
    }

    void RefreshBackstage(MultiplexerSnapshot snapshot)
    {
        if (picker is { } open)
        {
            // The space deck is reused across selections. Card switchers follow the card, not the sidebar.
            bool lostDeck = open.DeckScope switch
            {
                { AgentTarget: { } agent } => !snapshot.Agents.Any(a => a.SessionId == agent),
                { SpaceId: { } spaceId } => spaceId != selection.Space,
                _ => false
            };
            if (lostDeck) open.View.Hide();
            else open.View.Update(snapshot, requested);
        }
        if (card == null || cardScope == null) return;
        if (snapshot.FindBackstage(card.Session.Id) is { } live) card = CardState.From(snapshot, live);
        var (entry, terminal, ancestors) = card;
        if (snapshot.FindMachine(entry.OriginMachineId) is not { State: MachineState.Connected } origin ||
            snapshot.FindMachine(terminal.ExecutionMachineId) is not { State: MachineState.Connected } execution)
        {
            DismissCard(automatic: true);
            return;
        }
        var pane = entry.OriginPaneSessionId is { } paneId ? snapshot.FindPlacement(paneId) : null;
        var space = pane?.Space ?? (entry.OriginSpaceId is { } id ? snapshot.FindSpace(id) : null);
        bool paneIsAgent = pane != null && snapshot.Agents.Any(a => a.SessionId == pane.Session.Id);
        if (!paneIsAgent || pane?.Session.Id != cardScope.AgentTarget)
            cardScope = new(origin.Id, space?.Id);
        CardSwitcher.IsEnabled = snapshot.Backstage.Any(cardScope.Contains);
        ProgramIcon.SetSession(CardIcon, terminal);
        CardTitle.Text = terminal.Title;
        bool remote = execution.Id != origin.Id;
        ExecutionMachine.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        ExecutionMachine.Text = execution.DisplayName;
        AutomationProperties.SetName(CardSwitcher, remote ? $"{execution.DisplayName} · {terminal.Title}" : terminal.Title);
        Breadcrumbs.Children.Clear();
        if (space == null || space.Id != selection.Space)
        {
            Crumb(origin.DisplayName);
            if (space != null) Crumb(space.DisplayName);
        }
        if (pane != null) Crumb(pane.Tab.Title, pane.Session, isPane: true, isAgent: paneIsAgent);
        foreach (var ancestor in ancestors)
        {
            if (snapshot.FindBackstage(ancestor) == null) continue;
            var session = snapshot.Sessions[ancestor];
            Crumb(session.Title, session);
        }
    }

    void Crumb(string label, TerminalSessionSnapshot? target = null, bool isPane = false, bool isAgent = false)
    {
        var text = new TextBlock { Text = label, FontSize = 12, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 6, 0) };
        if (target == null) Breadcrumbs.Children.Add(text);
        else
        {
            var id = target.Id;
            var icon = new FontIcon { FontSize = 14, Margin = new(6, 0, 0, 0) };
            ProgramIcon.SetSession(icon, target, isAgent);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, text } };
            var button = new Button {
                Content = content, Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Padding = new(2, 4, 2, 4)
            };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, $"Crumb-{id.Value}");
            button.Click += (_, _) =>
            {
                if (isPane) operations.SelectPane(id);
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
        UpdatePaneStatus();
        CardLoading.IsActive = false;
        _ = RetireCardView();
        terminalViewHost?.SetInteractive(true);
        SyncNotifications();
        SelectionStatus();
        if (!restore) return;
        if (ReadyPane != null) RestorePaneFocus(terminalViewHost?.Mounted);
        else if (requested != null) focusOnReady = (activeToken, WindowFocusMarker());
    }
}
