using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    BackstagePicker? picker;
    BackstageTerminal? card;
    BackstageScope? cardScope;
    ViewerHost? cardView;
    Task releasingCard = Task.CompletedTask;

    void ShowSpaceBackstage(object sender, RoutedEventArgs args)
    {
        if (selection.Machine != null && selection.Space != null)
            ShowPicker(SpaceBackstage, new(selection.Machine.Id, selection.Space.Id), FlyoutPlacementMode.BottomEdgeAlignedRight);
    }

    void SwitchBackstage(object sender, RoutedEventArgs args)
    {
        if (cardScope != null) ShowPicker(CardSwitcher, cardScope);
    }

    void ShowPicker(FrameworkElement anchor, BackstageScope scope, FlyoutPlacementMode placement = FlyoutPlacementMode.BottomEdgeAlignedLeft)
    {
        if (closing || picker != null || session?.Directory is not { } directory || !directory.Backstage.Any(scope.Contains)) return;
        picker = new(scope, card?.Target, target =>
        {
            picker = null;
            if (closing) return;
            if (target != null) OpenCard(target, scope);
            else RestorePaneFocus((cardView ?? viewerHost)?.Mounted);
        });
        picker.Update(directory, requested);
        picker.Show(anchor, placement);
    }

    async void OpenCard(TerminalRef target, BackstageScope scope)
    {
        if (closing || session is not { } gateway) return;
        var directory = gateway.Directory;
        if (directory.Backstage.FirstOrDefault(t => t.Target == target) is not { } item) return;
        selection.CancelStartup();
        if (createIntent == selectionIntent) ++selectionIntent;
        bool same = card?.Target == target && ExitBanner.Visibility != Visibility.Visible;
        card = item;
        cardScope = scope;
        ExitBanner.Visibility = Visibility.Collapsed;
        BackstageLayer.Visibility = Visibility.Visible;
        RefreshBackstage(directory);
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
        string? failure = null;
        try
        {
            CardLoading.IsActive = true;
            SyncWatchAndSidebar();
            viewerHost?.SetInteractive(false);
            if (mainActive) DismissBackstage.Focus(FocusState.Programmatic);
            var loadingFocus = view.SafeFocusMarker();
            await previous;
            if (loadingSettings != null) await loadingSettings;
            if (!Current()) return;
            if (session != gateway || gateway.Directory.Backstage.FirstOrDefault(t => t.Target == target) is not { } live)
                throw new CoreException("That terminal or machine is no longer available.");
            view.Activate(mainActive);
            var bridge = MountViewer(view, gateway, target, live.Machine.IsLocal, AttachmentRole.Auxiliary);
            bool ready = await bridge.Ready;
            if (!Current()) return;
            CardLoading.IsActive = false;
            if (ready && mainActive && !bridge.Completion.IsCompleted && view.SafeFocusMarker() == loadingFocus) view.Focus();

            var end = await bridge.Completion;
            if (!Current()) return;
            if (end.Kind == EndKind.Exited)
            {
                ExitMessage.Text = end.Message;
                ExitBanner.Visibility = Visibility.Visible;
                return;
            }
        }
        catch (Exception ex) when (ex is CoreException || TerminalHost.IsNativeFailure(ex))
        {
            if (!Current()) return;
            failure = ex is CoreException ? ex.Message : "Could not host the Backstage terminal.";
        }
        DismissCard(automatic: true);
        // Dismissal restores the workspace status, which can be empty while browsing.
        if (failure != null) ShowStatus(failure);
    }

    void RefreshBackstage(MachineDirectory directory)
    {
        picker?.Update(directory, requested);
        if (card == null || cardScope == null) return;
        if (directory.FindMachine(card.Origin.Id) is not { Available: true } origin ||
            directory.FindMachine(card.Machine.Id) is not { Available: true } execution)
        {
            DismissCard(automatic: true);
            return;
        }
        // Catalog removal can precede final DATA and CLOSE. Retain the last
        // rendered session, but never preserve a dead link on its exit banner.
        var live = directory.Backstage.FirstOrDefault(t => t.Target == card.Target);
        var item = live ?? card;
        card = item;
        var root = live?.Root ?? directory.Terminals.FirstOrDefault(t => t.Target == item.Root?.Target);
        var space = root?.Space ?? directory.SpacesFor(origin).FirstOrDefault(s => s.Id == item.Space?.Id);
        if (cardScope.AgentTarget == null || root?.Target != cardScope.AgentTarget ||
            shownAgents?.Any(a => a.Target == cardScope.AgentTarget) != true)
            cardScope = new(item.Origin.Id, space?.Id);
        CardSwitcher.IsEnabled = directory.Backstage.Any(cardScope.Contains);
        CardTitle.Text = item.Title;
        bool remote = item.Machine.Id != item.Origin.Id;
        ExecutionHost.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        ExecutionHost.Text = execution.DisplayName;
        AutomationProperties.SetName(CardSwitcher, remote ? $"{execution.DisplayName} · {item.Title}" : item.Title);
        Breadcrumbs.Children.Clear();
        if (space == null || item.Origin.Id != selection.Machine?.Id || space.Id != selection.Space?.Id)
        {
            Crumb(origin.DisplayName);
            if (space != null) Crumb(space.DisplayName);
        }
        if (root != null) Crumb(root.Title, root.Target, root: true);
        foreach (var ancestor in BackstagePicker.Ancestors(item))
        {
            var link = live != null ? ancestor : directory.Backstage.FirstOrDefault(t => t.Target == ancestor.Target);
            if (link != null) Crumb(link.Title, link.Target);
        }
    }

    void Crumb(string label, TerminalRef? target = null, bool root = false)
    {
        var text = new TextBlock { Text = label, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 6, 0) };
        if (target == null) Breadcrumbs.Children.Add(text);
        else
        {
            var button = new Button {
                Content = text, Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Padding = new(2, 4, 2, 4)
            };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, $"Crumb-{AutomationKey(target)}");
            button.Click += (_, _) =>
            {
                if (root) JumpTo(target);
                else if (cardScope != null) OpenCard(target, cardScope);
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
        SyncWatchAndSidebar();
        SelectionStatus();
        if (!restore) return;
        if (ReadyPane != null) RestorePaneFocus(viewerHost?.Mounted);
        else if (requested != null) focusOnUncover = (revision, WorkspaceFocus());
    }
}
