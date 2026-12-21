using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WindowSelection
{
    sealed record Close(TabId Tab, bool Split, string? Locator, Deadline Feedback)
    {
        public string? Waiting;
    }

    readonly Dictionary<TabId, Close> closes = [];
    TabId? waitingTab;

    public bool IsClosingTab(TabId tab) => closes.ContainsKey(tab);
    public bool CanCloseTab(TabId tab) => multiplexer != null && Snapshot.Connection == ConnectionState.Connected &&
        Snapshot.Capabilities.CanCloseTab && Snapshot.FindTab(tab) != null && !IsClosingTab(tab);

    public WindowTransition BeginCloseTab(TabId tab)
    {
        if (CanCloseTab(tab))
        {
            var pane = (Snapshot.FindTab(tab)!.Layout as PaneNode)?.SessionId;
            var locator = pane is { } id ? Snapshot.FindSession(id)?.DisplayLocator : null;
            var close = new Close(tab, pane == null, locator, new(time, Wake));
            close.Feedback.TryArm(FeedbackWait);
            closes.Add(tab, close);
            if (AwaitingCreatedSelection && exit?.Tab == tab) exit.Suppress();
            _ = CompleteClose(close);
        }
        return Finish();
    }

    string Label(Close close)
    {
        var layout = Snapshot.FindTab(close.Tab)?.Layout;
        if (close.Split || layout is SplitNode) return "this tab";
        var locator = layout is PaneNode pane ? Snapshot.FindSession(pane.SessionId)?.DisplayLocator : null;
        return locator ?? close.Locator ?? "this tab";
    }

    bool CanShow(Close close, bool waiting = false)
    {
        if (exit?.Tab == close.Tab && exit.StreamLost) return false;
        // A removed tab has no header for a refusal, but its trailing terminal view can still be waiting.
        if (waiting && exit?.Tab == close.Tab && exit.Active) return true;
        return Space != null && Snapshot.FindTab(close.Tab)?.SpaceId == Space;
    }

    void CheckCloseDeadlines()
    {
        foreach (var close in closes.Values)
        {
            if (close.Waiting != null || close.Feedback.TryArm(FeedbackWait)) continue;
            close.Feedback.Cancel();
            close.Waiting = $"Still waiting to close {Label(close)}. Check the machine before trying again.";
            if (!CanShow(close, waiting: true)) continue;
            waitingTab = close.Tab;
            notice = new NoticeTransition.Show(close.Waiting);
        }
    }

    async Task CompleteClose(Close close)
    {
        var result = await multiplexer!.CloseTabAsync(close.Tab).ConfigureAwait(false);
        Post(() => Closed(close, result));
    }

    void Closed(Close close, CloseResult result)
    {
        closes.Remove(close.Tab);
        close.Feedback.Cancel();
        if (waitingTab == close.Tab)
        {
            waitingTab = null;
            if (notice is NoticeTransition.Keep) notice = new NoticeTransition.Clear(close.Waiting);
        }
        bool feedback = CanShow(close);
        if (exit is { } current && current.Tab == close.Tab)
        {
            current.CloseCompleted(result, Snapshot);
            Reconcile(Snapshot.FindMachine(current.Machine)!);
        }
        if (feedback && result is CloseResult.Failed failed)
            notice = new NoticeTransition.Show($"Could not confirm closing {Label(close)}. {failed.Message}");
    }
}
