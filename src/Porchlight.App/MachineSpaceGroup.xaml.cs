using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class MachineSpaceGroup : UserControl
{
    internal BackstageStack Stack => StackButton;
    internal Machine Machine { get; private set; } = null!;
    internal event Action<MachineSpaceGroup>? SpaceChanged;
    internal event Action? SpaceInvoked;
    internal event Action<MachineSpaceGroup>? CreateSpaceRequested;
    readonly ObservableCollection<TerminalSpace> shownSpaces = [];
    internal string? SelectedSpaceId => (Spaces.SelectedItem as TerminalSpace)?.Id;

    ToggleButton? NativeHeader { get; set; }
    internal bool CanCreateSpace
    {
        set
        {
            CreateSpaceButton.IsEnabled = value;
            CreateSpaceButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public MachineSpaceGroup()
    {
        InitializeComponent();
        Spaces.ItemsSource = shownSpaces;
        Spaces.IsItemClickEnabled = true;
        Spaces.ItemClick += (_, e) => { if (e.ClickedItem == Spaces.SelectedItem) SpaceInvoked?.Invoke(); };
    }

    void HeaderLoaded(object sender, RoutedEventArgs e)
    {
        // Observe the whole native header, including the chevron outside our header content.
        DependencyObject? parent = VisualTreeHelper.GetParent((DependencyObject)sender);
        while (parent is not null && parent is not ToggleButton) parent = VisualTreeHelper.GetParent(parent);
        NativeHeader = parent as ToggleButton;
        Bindings.Update();
    }

    bool KeyboardFocused(FocusState state) => state == FocusState.Keyboard;

    void CreateSpaceClicked(object sender, RoutedEventArgs e) => CreateSpaceRequested?.Invoke(this);

    internal void Expand() => Group.IsExpanded = true;

    internal void Display(Machine machine, IReadOnlyList<TerminalSpace> spaces, TerminalSpace? selected)
    {
        if (Machine != machine)
        {
            Machine = machine;
            AutomationProperties.SetAutomationId(StackButton, $"MachineBackstage-{machine.Id}");
            AutomationProperties.SetName(CreateSpaceButton, $"Create space on {machine.DisplayName}");
            MachineName.Text = machine.DisplayName;
            StateLabel.Text = machine.State.Replace('_', ' ');
            StateLabel.Visibility = machine.Available ? Visibility.Collapsed : Visibility.Visible;
            VisualStateManager.GoToState(this, machine.State switch
            {
                "connected" => machine.IsLocal ? nameof(ConnectedLocal) : nameof(ConnectedRemote),
                "connecting" => nameof(Connecting),
                "needs_login" or "needs_update" => nameof(NeedsAttention),
                _ => nameof(Offline)
            }, false);
            ToolTipService.SetToolTip(Indicator, machine.Available ? "Connected" : StateLabel.Text);
            AutomationProperties.SetName(Group, $"{machine.DisplayName}, {StateLabel.Text}");
            AutomationProperties.SetAutomationId(Group, $"MachineGroup-{machine.Id}");
            AutomationProperties.SetName(Spaces, $"Spaces on {machine.DisplayName}");
            AutomationProperties.SetAutomationId(Spaces, $"Spaces-{machine.Id}");
        }
        ReconcileSpaces(spaces);
        // A layout save can change Folder without changing the row or its selection.
        Spaces.SelectedItem = shownSpaces.FirstOrDefault(s => s.Id == selected?.Id);
        Spaces.Visibility = spaces.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ReconcileSpaces(IReadOnlyList<TerminalSpace> spaces)
    {
        // Remove missing IDs first so pruning a middle row doesn't recreate everything below it.
        var ids = spaces.Select(s => s.Id).ToHashSet();
        for (int i = shownSpaces.Count - 1; i >= 0; --i)
            if (!ids.Contains(shownSpaces[i].Id)) shownSpaces.RemoveAt(i);

        for (int i = 0; i < spaces.Count; ++i)
        {
            var space = spaces[i];
            if (i == shownSpaces.Count) shownSpaces.Add(space);
            else if (shownSpaces[i].Id != space.Id)
            {
                var moved = shownSpaces.FirstOrDefault(s => s.Id == space.Id);
                if (moved != null) shownSpaces.Remove(moved);
                shownSpaces.Insert(i, space);
            }
            else if (shownSpaces[i].DisplayName != space.DisplayName) shownSpaces[i] = space;
        }
    }

    void SpaceSelectionChanged(object sender, SelectionChangedEventArgs e) => SpaceChanged?.Invoke(this);
}
