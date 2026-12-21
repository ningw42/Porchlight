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

    public TerminalOptionsSession(ITerminalOptionsTarget target, TerminalOptions initial)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(initial);
        this.target = target;
        applied = initial;
    }

    public bool Apply(TerminalOptions next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next == applied) return false;

        var controlSnapshot = next with { Blink = applied.Blink };
        bool dispatched = controlSnapshot != applied;
        if (dispatched)
        {
            target.ReloadSettings(next);
            // Commit the control settings before blink: a retry must not reload the pane again.
            // A new scheme requires reapplying even an unchanged explicit blink preference.
            var previous = applied.Scheme;
            bool schemeChanged = next.Scheme != previous;
            applied = schemeChanged ? controlSnapshot with { Blink = null } : controlSnapshot;
            if (schemeChanged)
            {
                var display = next.Scheme.ToDisplay();
                if (display != previous.ToDisplay()) target.UpdateDisplay(display);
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
