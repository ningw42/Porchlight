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
    (BackstagePicker View, BackstagePickerRequest Request)? picker;
    BackstagePickerRequest? WindowUI.OpenPicker => picker?.Request;
    BackstageCardState? card;
    BackstageCardState? WindowUI.CurrentCard => card;
    TerminalViewHost? cardView;
    Task releasingCard = Task.CompletedTask;

    void ShowSpaceBackstage(object sender, RoutedEventArgs args) => operations.ShowSpaceBackstage();

    void SwitchBackstage(object sender, RoutedEventArgs args) => operations.ShowBackstageSwitcher();

    (FrameworkElement? Anchor, FlyoutPlacementMode Placement) PickerAnchor(BackstagePickerRequest request) => request switch
    {
        { SwitchFrom: not null } => (CardSwitcher, FlyoutPlacementMode.BottomEdgeAlignedLeft),
        { Scope.AgentTarget: { } agent } => (FindAgentRow(agent)?.Stack, FlyoutPlacementMode.RightEdgeAlignedTop),
        { Scope.SpaceId: not null } => (SpaceBackstage, FlyoutPlacementMode.BottomEdgeAlignedRight),
        _ => (MachineGroup(request.Scope.MachineId)?.Stack, FlyoutPlacementMode.BottomEdgeAlignedLeft)
    };

    bool WindowUI.TryShowBackstagePicker(BackstagePickerRequest request)
    {
        var (anchor, placement) = PickerAnchor(request);
        if (anchor == null) return false;
        var deck = anchor as BackstageStack;
        var view = new BackstagePicker(request.Scope, card?.Session.Id, target =>
        {
            if (!ReferenceEquals(picker?.Request, request)) return;
            try
            {
                if (target is { } id) operations.ChooseBackstage(id);
                else RestorePaneFocus((cardView ?? terminalViewHost)?.Mounted);
            }
            finally
            {
                picker = null;
                if (deck != null) deck.PickerOpen = false;
            }
        });
        picker = (view, request);
        if (deck != null) deck.PickerOpen = true;
        view.Update(shown, requested);
        view.Show(anchor, placement);
        return true;
    }

    void WindowUI.ShowBackstageCard(BackstageCardState next, bool reuseView) => ShowCard(next, reuseView);

    async void ShowCard(BackstageCardState next, bool reuseView = false)
    {
        var id = next.Session.Id;
        card = next;
        ExitBanner.Visibility = Visibility.Collapsed;
        BackstageLayer.Visibility = Visibility.Visible;
        UpdatePaneStatus();
        RenderCard(shown);
        if (reuseView)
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
            var snapshot = shown;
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
                card = card! with { Exited = true };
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
        if (picker is { View.IsOpen: true } open)
        {
            if (!open.Request.HasSource(snapshot, selection, card)) open.View.Hide();
            else open.View.Update(snapshot, requested);
        }
        if (card == null) return;
        card = card.Refresh(snapshot);
        RenderCard(snapshot);
    }

    void RenderCard(MultiplexerSnapshot snapshot)
    {
        var (entry, terminal, ancestors, scope, _) = card!;
        if (!card.IsAvailable(snapshot))
        {
            DismissCard(automatic: true);
            return;
        }
        var origin = snapshot.FindMachine(entry.OriginMachineId)!;
        var execution = snapshot.FindMachine(terminal.ExecutionMachineId)!;
        var pane = entry.OriginPaneSessionId is { } paneId ? snapshot.FindPlacement(paneId) : null;
        var space = scope.SpaceId is { } id ? snapshot.FindSpace(id) : null;
        bool paneIsAgent = pane != null && snapshot.Agents.Any(a => a.SessionId == pane.Session.Id);
        CardSwitcher.IsEnabled = operations.CanShowBackstageSwitcher;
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
                else operations.OpenBackstageAncestor(id);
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

    void BackdropTapped(object sender, TappedRoutedEventArgs args) => operations.DismissBackstageCard();
    void DismissClicked(object sender, RoutedEventArgs args) => operations.DismissBackstageCard();

    void DismissCard(bool automatic = false)
    {
        if (card == null) return;
        bool restore = mainActive && (!automatic || CardHasFocus());
        card = null;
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
