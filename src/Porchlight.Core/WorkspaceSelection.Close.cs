using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WorkspaceSelection
{
    sealed record Close(TabId Tab, ViewerToken? Token, bool Split, string? Locator, Deadline Feedback)
    {
        public string? Waiting;
    }

    readonly Dictionary<TabId, Close> closes = [];
    TabId? waitingTab;

    public bool IsClosingTab(TabId tab) => closes.ContainsKey(tab);
    public bool CanCloseTab(TabId tab) => !disposed && Snapshot.Connection == ConnectionState.Connected &&
        Snapshot.Capabilities.CanCloseTab && Snapshot.FindTab(tab) != null && !IsClosingTab(tab);

    public WorkspaceTransition BeginCloseTab(TabId tab)
    {
        if (CanCloseTab(tab))
        {
            var selected = exit?.Tab == tab ? exit : null;
            var pane = (Snapshot.FindTab(tab)!.Layout as PaneNode)?.SessionId;
            var locator = pane is { } id ? Snapshot.FindSession(id)?.DisplayLocator : null;
            var close = new Close(tab, selected?.Token, pane == null, locator, new(time, Wake));
            close.Feedback.TryArm(FeedbackWait);
            closes.Add(tab, close);
            if (AwaitingCreatedSelection) selected?.Suppress();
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
        if (close.Token != null && exit?.Token != close.Token || exit?.Tab == close.Tab && exit.StreamLost) return false;
        // A removed tab has no header for a refusal, but its trailing viewer can still be waiting.
        if (waiting && exit?.Tab == close.Tab && !exit.Released) return true;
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
        var result = await multiplexer.CloseTabAsync(close.Tab).ConfigureAwait(false);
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
        // A background tab may have become the selected split while the reply was in flight.
        if (exit is { } current && current.Tab == close.Tab &&
            (close.Token == null || current.Token == close.Token || result is CloseResult.Failed))
        {
            if (result is CloseResult.Accepted) current.Accepted = true;
            else if (!current.Pending) current.Moved = false;
            Reconcile(Snapshot.FindMachine(current.Machine)!);
        }
        if (feedback && result is CloseResult.Failed failed)
            notice = new NoticeTransition.Show($"Could not confirm closing {Label(close)}. {failed.Message}");
    }
}
