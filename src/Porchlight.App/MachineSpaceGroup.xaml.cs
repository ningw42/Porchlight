using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class MachineSpaceGroup : UserControl
{
    internal BackstageStack Stack => StackButton;
    internal MachineSnapshot Machine { get; private set; } = null!;
    internal event Action<MachineSpaceGroup>? SpaceChanged;
    internal event Action? SpaceInvoked;
    internal event Action<MachineSpaceGroup>? CreateSpaceRequested;
    internal SpaceId? SelectedSpaceId => (Spaces.SelectedItem as ListViewItem)?.Tag as SpaceId?;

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
        Spaces.IsItemClickEnabled = true;
        // For an explicit ListViewItem, ItemClick reports its content, not the container.
        Spaces.ItemClick += (_, e) =>
        {
            if (Spaces.SelectedItem is ListViewItem row && e.ClickedItem == row.Content) SpaceInvoked?.Invoke();
        };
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

    internal void Display(MachineSnapshot machine, SpaceId? selected)
    {
        if (Machine != machine)
        {
            Machine = machine;
            AutomationProperties.SetAutomationId(StackButton, $"MachineBackstage-{machine.Id.Value}");
            AutomationProperties.SetName(CreateSpaceButton, $"Create space on {machine.DisplayName}");
            MachineName.Text = machine.DisplayName;
            StateLabel.Text = machine.StatusLabel;
            StateLabel.Visibility = machine.State == MachineState.Connected ? Visibility.Collapsed : Visibility.Visible;
            VisualStateManager.GoToState(this, machine.State switch
            {
                MachineState.Connected => machine.IsLocal ? nameof(ConnectedLocal) : nameof(ConnectedRemote),
                MachineState.Connecting => nameof(Connecting),
                MachineState.NeedsAttention => nameof(NeedsAttention),
                _ => nameof(Offline)
            }, false);
            ToolTipService.SetToolTip(Indicator, machine.OfflineGuidance ?? "Connected");
            AutomationProperties.SetName(Group, $"{machine.DisplayName}, {StateLabel.Text}");
            AutomationProperties.SetAutomationId(Group, $"MachineGroup-{machine.Id.Value}");
            AutomationProperties.SetName(Spaces, $"Spaces on {machine.DisplayName}");
            AutomationProperties.SetAutomationId(Spaces, $"Spaces-{machine.Id.Value}");
        }
        ReconcileSpaces(machine.Spaces, selected);
    }

    void ReconcileSpaces(IReadOnlyList<SpaceSnapshot> spaces, SpaceId? selected)
    {
        var rows = Spaces.Items;
        var existing = rows.Cast<ListViewItem>().ToDictionary(row => (SpaceId)row.Tag);
        var ids = spaces.Select(s => s.Id).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; --i)
            if (!ids.Contains((SpaceId)((ListViewItem)rows[i]).Tag)) rows.RemoveAt(i);

        ListViewItem? active = null;
        for (int i = 0; i < spaces.Count; ++i)
        {
            var space = spaces[i];
            if (!existing.TryGetValue(space.Id, out var row))
            {
                row = new ListViewItem { Tag = space.Id, Content = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis } };
                AutomationProperties.SetAutomationId(row, $"Space-{space.Id.Value}");
                rows.Insert(i, row);
            }
            else if (!ReferenceEquals(rows[i], row))
            {
                rows.Remove(row);
                rows.Insert(i, row);
            }
            var label = (TextBlock)row.Content;
            if (label.Text != space.DisplayName)
            {
                label.Text = space.DisplayName;
                AutomationProperties.SetName(row, space.DisplayName);
            }
            if (space.Id == selected) active = row;
        }
        Spaces.SelectedItem = active;
        Spaces.Visibility = spaces.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void SpaceSelectionChanged(object sender, SelectionChangedEventArgs e) => SpaceChanged?.Invoke(this);
}
