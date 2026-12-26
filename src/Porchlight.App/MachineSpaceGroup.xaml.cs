using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class MachineSpaceGroup : UserControl
{
    readonly Thickness rowPadding;
    internal BackstageStack Stack => StackButton;
    internal MachineSnapshot Machine { get; private set; } = null!;
    internal bool IsExpanded { get; private set; }
    internal event Action<MachineId, bool>? ExpansionRequested;
    internal delegate void SpaceSelectionHandler(MachineSpaceGroup group, SpaceId space, bool selected);
    internal event SpaceSelectionHandler? SpaceSelectionRequested;
    internal event Action<MachineSpaceGroup>? CreateSpaceRequested;
    internal event Action<MachineSpaceGroup>? ReconnectRequested;

    internal bool CanReconnect { set => RefreshMachineButton.IsEnabled = value; }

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
        // Bleed the mark to the toggle edges; line up row text with the icon after the disclosure.
        var border = Group.BorderThickness;
        var padding = Group.Padding;
        double left = border.Left + padding.Left, right = border.Right + padding.Right;
        CurrentMark.Margin = new Thickness(-left, -border.Top - padding.Top, -right, -border.Bottom - padding.Bottom);
        rowPadding = new Thickness(left + Disclosure.Width + HeaderLayout.ColumnSpacing, 0, right, 0);

        Group.Loaded += (_, _) => Bindings.Update(); // The header toggle is a template child.
        IsExpanded = Group.IsExpanded;
        Group.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
        {
            if (Group.IsExpanded != IsExpanded) ExpansionRequested?.Invoke(Machine.Id, Group.IsExpanded);
        });
        // For an explicit ListViewItem, ItemClick reports its content, not the container.
        Spaces.ItemClick += (_, e) =>
        {
            if (Spaces.SelectedItem is ListViewItem { Tag: SpaceId id } row && e.ClickedItem == row.Content && Spaces.Items.Contains(row))
                SpaceSelectionRequested?.Invoke(this, id, selected: true);
        };
    }

    double CaptionOpacity(Visibility refresh, double opacity) => refresh == Visibility.Visible ? 1 - opacity : 1;

    bool KeyboardFocused(FocusState state) => state == FocusState.Keyboard;

    void ReconnectClicked(object sender, RoutedEventArgs e) => ReconnectRequested?.Invoke(this);
    void CreateSpaceClicked(object sender, RoutedEventArgs e) => CreateSpaceRequested?.Invoke(this);

    internal void ShowExpansion(bool expanded)
    {
        IsExpanded = expanded;
        Group.IsExpanded = expanded;
        UpdateDisclosure();
    }

    internal void Display(MachineSnapshot machine, SpaceId? selected)
    {
        if (Machine != machine)
        {
            Machine = machine;
            AutomationProperties.SetAutomationId(StackButton, $"MachineBackstage-{machine.Id.Value}");
            AutomationProperties.SetName(CreateSpaceButton, $"Create space on {machine.DisplayName}");
            AutomationProperties.SetAutomationId(RefreshMachineButton, $"RefreshMachine-{machine.Id.Value}");
            AutomationProperties.SetName(RefreshMachineButton, $"Reconnect {machine.DisplayName}");
            RefreshMachineButton.Visibility = machine.IsReconnectEligible ? Visibility.Visible : Visibility.Collapsed;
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
            Group.Tag = $"MachineGroupHeader-{machine.Id.Value}";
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
                row = new ListViewItem
                {
                    Tag = space.Id, Padding = rowPadding,
                    Content = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis }
                };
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
        Disclosure.Opacity = spaces.Count == 0 ? 0 : 1; // Reserve the column even while disconnected.
        Spaces.Visibility = spaces.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void UpdateDisclosure()
    {
        Chevron.Angle = IsExpanded ? 90 : 0;
        CurrentMark.Visibility = !IsExpanded && Spaces.SelectedItem != null ? Visibility.Visible : Visibility.Collapsed;
    }

    void SpaceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDisclosure();
        if (e.AddedItems is [ListViewItem { Tag: SpaceId id } row] && ReferenceEquals(Spaces.SelectedItem, row) && Spaces.Items.Contains(row))
            SpaceSelectionRequested?.Invoke(this, id, selected: true);
        else if (Spaces.SelectedItem == null && e.AddedItems.Count == 0 &&
            e.RemovedItems is [ListViewItem { Tag: SpaceId removed } prior] && Spaces.Items.Contains(prior))
            SpaceSelectionRequested?.Invoke(this, removed, selected: false);
    }
}
