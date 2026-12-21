using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.UI.ViewManagement;

namespace Porchlight.App;

public sealed partial class AgentStateGroup : UserControl
{
    internal AgentStatus Status { get; }
    internal UIElementCollection Rows => Members.Children;

    internal AgentStateGroup(AgentGroup group, AgentRoster roster)
    {
        InitializeComponent();
        Status = group.Status;
        AutomationProperties.SetAutomationId(Group, $"AgentGroup-{Status}");
        Group.Tag = $"AgentGroupHeader-{Status}";
        Label.Text = group.Label;
        VisualStateManager.GoToState(this, Status.ToString(), false);
        Group.IsExpanded = group.IsExpanded;
        Chevron.Angle = Group.IsExpanded ? 90 : 0;
        Group.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
        {
            Chevron.Angle = Group.IsExpanded ? 90 : 0;
            roster.SetExpanded(Status, Group.IsExpanded);
        });
    }

    internal void Display(int count)
    {
        Count.Text = count.ToString();
        AutomationProperties.SetName(Group, $"{Label.Text}, {count}");
    }

    internal void TrackWorkingRing(UISettings settings, UIElement sidebar, UIElement roster)
    {
        var dispatcher = DispatcherQueue;
        bool inView = false;
        long sidebarToken = 0, rosterToken = 0;
        XamlRoot? root = null;
        void Update()
        {
            bool active = inView && root?.IsHostVisible == true && sidebar.Visibility == Visibility.Visible &&
                roster.Visibility == Visibility.Visible && settings.AnimationsEnabled;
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
            rosterToken = roster.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Update());
            root.Changed += HostChanged;
            settings.AnimationsEnabledChanged += AnimationsChanged;
            Update();
        };
        Unloaded += (_, _) =>
        {
            // A rapid Working → Done transition can remove the group before its first Loaded.
            if (root == null) return;
            sidebar.UnregisterPropertyChangedCallback(VisibilityProperty, sidebarToken);
            roster.UnregisterPropertyChangedCallback(VisibilityProperty, rosterToken);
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
