using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    BackstagePicker? picker;
    BackstageTerminal? card;
    BackstageScope? cardScope;

    void ShowSpaceBackstage(object sender, RoutedEventArgs args)
    {
        if (selectedMachine != null && selectedSpace != null)
            ShowPicker(SpaceBackstage, new(selectedMachine.Id, selectedSpace.Id), FlyoutPlacementMode.BottomEdgeAlignedRight);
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
            else RestorePaneFocus((auxiliary ?? viewerHost).Mounted);
        });
        picker.Update(directory, requested);
        picker.Show(anchor, placement);
    }

    async void OpenCard(TerminalRef target, BackstageScope scope)
    {
        if (closing || session?.Directory is not { } directory ||
            directory.Backstage.FirstOrDefault(t => t.Target == target) is not { } item) return;
        startupPending = false;
        if (createIntent == selectionIntent) ++selectionIntent;
        bool same = card?.Target == target && ExitBanner.Visibility != Visibility.Visible;
        card = item;
        cardScope = scope;
        ExitBanner.Visibility = Visibility.Collapsed;
        BackstageLayer.Visibility = Visibility.Visible;
        RefreshBackstage(directory);
        if (same)
        {
            RestorePaneFocus(auxiliary?.Mounted);
            return;
        }
        // Retiring the previous stream must not uncover or mark the workspace seen.
        _ = CloseAuxiliaryAsync();
        CardLoading.IsActive = true;
        try
        {
            if (await OpenAuxiliaryAsync(BackstageHost, target, 0.88)) CardLoading.IsActive = false;
        }
        catch (Exception ex) when (ex is CoreException || TerminalHost.IsNativeFailure(ex))
        {
            if (!closing) ShowStatus(ex is CoreException ? ex.Message : "Could not host the Backstage terminal.");
        }
    }

    void RefreshBackstage(MachineDirectory directory)
    {
        picker?.Update(directory, requested);
        if (card == null || cardScope == null) return;
        if (!directory.Machines.Contains(card.Origin) || !directory.Machines.Contains(card.Machine))
        {
            DismissCard();
            return;
        }
        // Catalog removal can precede final DATA and CLOSE. Retain the last
        // rendered session, but never preserve a dead link on its exit banner.
        var live = directory.Backstage.FirstOrDefault(t => t.Target == card.Target);
        var item = live ?? card;
        card = item;
        var root = live?.Root ?? directory.Terminals.FirstOrDefault(t => t.Address == item.Root?.Address);
        var space = root?.Space ?? directory.SpacesFor(item.Origin).FirstOrDefault(s => s.Id == item.Space?.Id);
        if (cardScope.AgentAddress == null || root?.Address != cardScope.AgentAddress ||
            shownAgents?.Any(a => a.Target.Address == cardScope.AgentAddress) != true)
            cardScope = new(item.Origin.Id, space?.Id);
        CardSwitcher.IsEnabled = directory.Backstage.Any(cardScope.Contains);
        CardTitle.Text = item.Title;
        bool remote = item.Machine.Id != item.Origin.Id;
        ExecutionHost.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        ExecutionHost.Text = item.Machine.DisplayName;
        AutomationProperties.SetName(CardSwitcher, remote ? $"{item.Machine.DisplayName} · {item.Title}" : item.Title);
        Breadcrumbs.Children.Clear();
        if (space == null || item.Origin.Id != selectedMachine?.Id || space.Id != selectedSpace?.Id)
        {
            Crumb(item.Origin.DisplayName);
            if (space != null) Crumb(space.DisplayName);
        }
        if (root != null) Crumb(root.Title, new(item.Origin.Id, root.Address), root: true);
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
            AutomationProperties.SetAutomationId(button, $"Crumb-{target.Address}");
            button.Click += (_, _) =>
            {
                if (root) JumpTo(target);
                else if (cardScope != null) OpenCard(target, cardScope);
            };
            Breadcrumbs.Children.Add(button);
        }
        Breadcrumbs.Children.Add(new FontIcon { Glyph = "\uE76C", FontSize = 10 });
    }

    void CardEnded(SessionEnd end)
    {
        if (end.Kind != EndKind.Exited) { DismissCard(); return; }
        ExitMessage.Text = end.Message;
        ExitBanner.Visibility = Visibility.Visible;
        CardLoading.IsActive = false;
    }

    void BackdropTapped(object sender, TappedRoutedEventArgs args) => DismissCard();
    void DismissClicked(object sender, RoutedEventArgs args) => DismissCard();

    void DismissCard()
    {
        if (card == null) return;
        card = null;
        cardScope = null;
        BackstageLayer.Visibility = Visibility.Collapsed;
        CardLoading.IsActive = false;
        _ = CloseAuxiliaryAsync();
        SelectionStatus();
        if (!mainActive) return;
        if (ReadyPane != null) RestorePaneFocus(viewerHost.Mounted);
        else if (requested != null) focusOnUncover = (revision, viewerHost.SafeFocusMarker());
    }
}
