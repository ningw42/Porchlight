using Porchlight.Multiplexer;

namespace Porchlight.Core.Configuration;

public interface ITerminalOptionsTarget
{
    void ReloadSettings(TerminalOptions options);
    void SetCursorBlink(bool enabled);
    void UpdateDisplay(TerminalDisplay display);
}

public sealed class TerminalOptionsSession
{
    readonly ITerminalOptionsTarget target;
    TerminalOptions applied;
    TerminalDisplay display;
    bool reloading;

    public TerminalOptionsSession(ITerminalOptionsTarget target, TerminalOptions initial)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(initial);
        this.target = target;
        applied = initial;
        display = initial.Scheme.ToDisplay();
    }

    public void MeasureCell(int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0) return;
        var cell = new CellPixels(widthPx, heightPx);
        if (cell == display.Cell) return;
        display = display with { Cell = cell };
        if (!reloading) target.UpdateDisplay(display);
    }

    public bool Apply(TerminalOptions next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next == applied) return false;

        var controlSnapshot = next with { Blink = applied.Blink };
        bool dispatched = controlSnapshot != applied;
        if (dispatched)
        {
            var before = display;
            reloading = true;
            try
            {
                target.ReloadSettings(next);
                // Commit before blink: a retry must not reload the pane again. A new scheme
                // requires reapplying even an unchanged explicit blink preference.
                bool schemeChanged = next.Scheme != applied.Scheme;
                applied = schemeChanged ? controlSnapshot with { Blink = null } : controlSnapshot;
                if (schemeChanged) display = next.Scheme.ToDisplay(display.Cell);
            }
            finally
            {
                // Synchronous measurements are real even if the new colors didn't apply.
                reloading = false;
                if (display != before) target.UpdateDisplay(display);
            }
        }

        if (next.Blink is bool blink && blink != applied.Blink)
        {
            target.SetCursorBlink(blink);
            dispatched = true;
        }
        applied = next;
        return dispatched;
    }
}
