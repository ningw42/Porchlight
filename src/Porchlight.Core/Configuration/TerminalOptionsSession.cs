namespace Porchlight.Core.Configuration;

public enum TerminalOptionsDispatchMode { Live, Preview }
public enum TerminalOptionsStepKind { ReloadSettings, SetCursorBlink }

public readonly record struct TerminalOptionsStep(TerminalOptionsStepKind Kind, TerminalOptions Options);

public interface ITerminalOptionsTarget
{
    void Apply(TerminalOptionsStep step);
}

public sealed class TerminalOptionsSession
{
    readonly ITerminalOptionsTarget target;
    readonly TerminalOptionsDispatchMode mode;
    TerminalOptions? applied;

    public TerminalOptionsSession(ITerminalOptionsTarget target, TerminalOptionsDispatchMode mode, TerminalOptions? mounted = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        applied = mode switch {
            TerminalOptionsDispatchMode.Live => mounted ?? throw new ArgumentNullException(nameof(mounted)),
            TerminalOptionsDispatchMode.Preview when mounted is null => null,
            TerminalOptionsDispatchMode.Preview => throw new ArgumentException("The preview mounts on first apply.", nameof(mounted)),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        this.target = target;
        this.mode = mode;
    }

    public bool Apply(TerminalOptions next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (applied is null || mode == TerminalOptionsDispatchMode.Preview)
        {
            bool reload = applied is null || !next.RendersSamePreviewAs(applied);
            if (reload) target.Apply(new(TerminalOptionsStepKind.ReloadSettings, next));
            applied = next;
            return reload;
        }

        if (next == applied) return false;
        var controlSnapshot = next with { Blink = applied.Blink };
        bool dispatched = controlSnapshot != applied;
        if (dispatched)
        {
            target.Apply(new(TerminalOptionsStepKind.ReloadSettings, next));
            // Commit the control settings before blink: a retry must not reload the pane again.
            // A new scheme requires reapplying even an unchanged explicit blink preference.
            applied = next.Scheme == applied.Scheme ? controlSnapshot : controlSnapshot with { Blink = null };
        }

        if (next.Blink is bool blink && blink != applied.Blink)
        {
            target.Apply(new(TerminalOptionsStepKind.SetCursorBlink, next));
            dispatched = true;
        }
        applied = next;
        return dispatched;
    }
}
