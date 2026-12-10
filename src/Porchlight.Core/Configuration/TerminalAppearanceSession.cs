namespace Porchlight.Core.Configuration;

public interface ITerminalAppearanceTarget
{
    void ReloadSettings(TerminalAppearance appearance);
    void SetCursorBlink(bool enabled);
}

public sealed class TerminalAppearanceSession(ITerminalAppearanceTarget target, TerminalAppearance? initial)
{
    readonly ITerminalAppearanceTarget target = target ?? throw new ArgumentNullException(nameof(target));
    TerminalAppearance? applied = initial;
    bool revoked;

    public void Revoke() => revoked = true;

    public bool Apply(TerminalAppearance next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (revoked || next == applied) return false;

        if (applied is not { } previous)
        {
            target.ReloadSettings(next); // Mount includes the initial blink preference.
            applied = next;
            return true;
        }

        var controlEdit = next with { Blink = previous.Blink };
        bool dispatched = controlEdit != previous;
        if (dispatched)
        {
            target.ReloadSettings(next);
            // Commit the control settings before blink: a retry must not reload the pane again.
            // A new scheme requires reapplying even an unchanged explicit blink preference.
            applied = next.Scheme == previous.Scheme ? controlEdit : controlEdit with { Blink = null };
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
