using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;

namespace Porchlight.App;

public sealed class SidebarSegment : SegmentedItem
{
    internal Func<Action?>? CaptureFocus { get; set; }
    Action? restoreFocus;

    public SidebarSegment() => LostFocus += (_, _) => restoreFocus = null;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(SidebarSegment segment) : ListViewItemAutomationPeer(segment), ISelectionItemProvider
    {
        // UIA focuses the item before Select, even on reselection. Let standalone SetFocus
        // work normally; undo only the focus move paired with a selection request.
        protected override void SetFocusCore()
        {
            segment.restoreFocus = segment.CaptureFocus?.Invoke();
            base.SetFocusCore();
        }

        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.SelectionItem ? this : base.GetPatternCore(pattern);

        // Segmented's data peer retains the ListView's selection and container semantics.
        ISelectionItemProvider Selection => (ISelectionItemProvider)EventsSource;
        public bool IsSelected => Selection.IsSelected;
        public IRawElementProviderSimple SelectionContainer => Selection.SelectionContainer;
        public void Select() => ChangeSelection(Selection.Select);
        public void AddToSelection() => ChangeSelection(Selection.AddToSelection);
        public void RemoveFromSelection() => ChangeSelection(Selection.RemoveFromSelection);

        void ChangeSelection(Action change)
        {
            var restore = segment.restoreFocus;
            segment.restoreFocus = null;
            try { change(); }
            finally { restore?.Invoke(); }
        }
    }
}
