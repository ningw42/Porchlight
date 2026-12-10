namespace Porchlight.Core.Configuration;

public interface ITerminalAppearanceTarget
{
    void ReloadSettings(TerminalAppearance appearance);
    void SetCursorBlink(bool enabled);
}

public sealed class TerminalAppearanceSession
{
    readonly ITerminalAppearanceTarget target;
    TerminalAppearance applied;

    public TerminalAppearanceSession(ITerminalAppearanceTarget target, TerminalAppearance initial)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(initial);
        this.target = target;
        applied = initial;
    }

    public bool Apply(TerminalAppearance next)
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
            applied = next.Scheme == applied.Scheme ? controlSnapshot : controlSnapshot with { Blink = null };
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
