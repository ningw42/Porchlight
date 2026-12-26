using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.UI.ViewManagement;

namespace Porchlight.App;

public sealed partial class AgentStateGroup : UserControl
{
    internal AgentStatus Status { get; }
    internal IEnumerable<AgentRow> Rows => Members.Children.Cast<AgentRow>();

    bool reflectingExpansion;
    internal event Action<AgentStatus, bool>? ExpansionRequested;

    internal AgentStateGroup(AgentGroup group)
    {
        InitializeComponent();
        Status = group.Status;
        AutomationProperties.SetAutomationId(Group, $"AgentGroup-{Status}");
        Group.Tag = $"AgentGroupHeader-{Status}";
        Label.Text = group.Label;
        VisualStateManager.GoToState(this, Status.ToString(), false);
        ShowExpansion(group.IsExpanded);
        Group.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
        {
            if (!reflectingExpansion) ExpansionRequested?.Invoke(Status, Group.IsExpanded);
        });
    }

    internal void ShowExpansion(bool expanded)
    {
        Chevron.Angle = expanded ? 90 : 0;
        reflectingExpansion = true;
        try { Group.IsExpanded = expanded; }
        finally { reflectingExpansion = false; }
    }

    internal void Display(int count)
    {
        Count.Text = count.ToString();
        AutomationProperties.SetName(Group, $"{Label.Text}, {count}");
    }

    internal void RemoveDepartures(IReadOnlyDictionary<TerminalSessionId, AgentStatus> destinations)
    {
        var rows = Members.Children;
        for (int i = rows.Count - 1; i >= 0; --i)
            if (!destinations.TryGetValue(((AgentRow)rows[i]).SessionId, out var status) || status != Status)
                rows.RemoveAt(i);
    }

    internal void PlaceRow(AgentRow row, int index, Button? focused, FocusState focusState)
    {
        var rows = Members.Children;
        if (index < rows.Count && rows[index] == row) return;
        if (rows.Contains(row)) rows.Remove(row);
        rows.Insert(index, row);
        if (focused != row && focused != row.Stack) return;

        // Present a new group before restoring focus. A hidden row hands focus to its disclosure instead.
        UpdateLayout();
        if (Group.IsExpanded) focused.Focus(focusState);
        else (FocusManager.FindFirstFocusableElement(Group) as Control)?.Focus(focusState);
    }

    internal void TrackWorkingRing(UISettings settings, UIElement sidebar, UIElement rosterView)
    {
        var dispatcher = DispatcherQueue;
        bool inView = false;
        long sidebarToken = 0, rosterViewToken = 0;
        XamlRoot? root = null;
        void Update()
        {
            bool active = inView && root?.IsHostVisible == true && sidebar.Visibility == Visibility.Visible &&
                rosterView.Visibility == Visibility.Visible && settings.AnimationsEnabled;
            Ring.IsActive = active;
            Ring.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            StateIcon.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        }
        void AnimationsChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args) => dispatcher.TryEnqueue(Update);
        void HostChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Update();
        Loaded += (_, _) =>
        {
            if (root != null || XamlRoot is not { } host) return;
            root = host;
            // Collapsing a parent doesn't unload the ring or invalidate its last effective viewport.
            sidebarToken = sidebar.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Update());
            rosterViewToken = rosterView.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Update());
            root.Changed += HostChanged;
            settings.AnimationsEnabledChanged += AnimationsChanged;
            Update();
        };
        Unloaded += (_, _) =>
        {
            // A rapid Working → Done transition can remove the group before its first Loaded.
            if (root == null) return;
            sidebar.UnregisterPropertyChangedCallback(VisibilityProperty, sidebarToken);
            rosterView.UnregisterPropertyChangedCallback(VisibilityProperty, rosterViewToken);
            root.Changed -= HostChanged;
            root = null;
            settings.AnimationsEnabledChanged -= AnimationsChanged;
            Ring.IsActive = false;
        };
        IconSlot.EffectiveViewportChanged += (_, e) =>
        {
            var viewport = e.EffectiveViewport;
            inView = viewport.Right > 0 && viewport.Bottom > 0 && viewport.Left < IconSlot.ActualWidth && viewport.Top < IconSlot.ActualHeight;
            Update();
        };
    }
}
