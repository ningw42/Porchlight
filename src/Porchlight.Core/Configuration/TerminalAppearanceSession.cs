namespace Porchlight.Core.Configuration;

public enum AppearanceDispatchMode
{
    Incremental,
    ScrollbarOnly
}

public enum AppearanceStepKind
{
    ReloadSettings,
    RefreshFont,
    RefreshScrollbar,
    SetCursorBlink
}

public readonly record struct AppearanceStep(
    AppearanceStepKind Kind,
    TerminalAppearance? Previous,
    TerminalAppearance Next,
    bool ResetZoom = false);

public interface ITerminalAppearanceTarget
{
    void Apply(AppearanceStep step);
}

public sealed class TerminalAppearanceSession
{
    readonly ITerminalAppearanceTarget target;
    readonly AppearanceDispatchMode mode;
    TerminalAppearance? applied;
    bool revoked;

    public TerminalAppearanceSession(
        ITerminalAppearanceTarget target,
        TerminalAppearance? initial,
        AppearanceDispatchMode mode = AppearanceDispatchMode.Incremental)
    {
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported appearance dispatch mode.");
        applied = initial;
        this.mode = mode;
    }

    public void Revoke() => revoked = true;

    public bool Apply(TerminalAppearance next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (revoked || next == applied) return false;

        if (applied is not { } previous)
        {
            target.Apply(new AppearanceStep(AppearanceStepKind.ReloadSettings, null, next));
            if (mode == AppearanceDispatchMode.Incremental && next.Blink is bool)
            {
                applied = next with { Blink = null };
                target.Apply(new AppearanceStep(AppearanceStepKind.SetCursorBlink, applied, next));
            }
            applied = next;
            return true;
        }

        if (mode == AppearanceDispatchMode.ScrollbarOnly)
        {
            var kind = (next with { Scrollbar = previous.Scrollbar }) == previous
                ? AppearanceStepKind.RefreshScrollbar
                : AppearanceStepKind.ReloadSettings;
            target.Apply(new AppearanceStep(kind, previous, next));
            applied = next;
            return true;
        }

        bool fontChanged = next.Font != previous.Font;
        bool schemeChanged = next.Scheme != previous.Scheme;
        bool scrollbarChanged = next.Scrollbar != previous.Scrollbar;
        bool blinkChanged = next.Blink != previous.Blink;

        bool requiresReload =
            (next with { Font = previous.Font, Scrollbar = previous.Scrollbar, Blink = previous.Blink }) != previous ||
            (fontChanged && (
                next.Font.CellHeight != previous.Font.CellHeight ||
                next.Font.CellWidth != previous.Font.CellWidth ||
                next.Font.BuiltinGlyphs != previous.Font.BuiltinGlyphs ||
                next.Font.ColorGlyphs != previous.Font.ColorGlyphs));

        if (requiresReload)
        {
            target.Apply(new AppearanceStep(AppearanceStepKind.ReloadSettings, previous, next));
            if (next.Blink is bool && (schemeChanged || blinkChanged))
            {
                applied = next with { Blink = blinkChanged ? previous.Blink : null };
                target.Apply(new AppearanceStep(AppearanceStepKind.SetCursorBlink, applied, next));
            }
            applied = next;
            return true;
        }

        bool dispatched = false;
        if (fontChanged)
        {
            var stepNext = applied with { Font = next.Font };
            target.Apply(new AppearanceStep(
                AppearanceStepKind.RefreshFont,
                applied,
                stepNext,
                ResetZoom: next.Font.Size != applied.Font.Size));
            applied = stepNext;
            dispatched = true;
        }

        if (scrollbarChanged)
        {
            var stepNext = applied with { Scrollbar = next.Scrollbar };
            target.Apply(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, applied, stepNext));
            applied = stepNext;
            dispatched = true;
        }

        if (blinkChanged && next.Blink is bool)
        {
            var stepNext = applied with { Blink = next.Blink };
            target.Apply(new AppearanceStep(AppearanceStepKind.SetCursorBlink, applied, stepNext));
            applied = stepNext;
            dispatched = true;
        }

        applied = next;
        return dispatched;
    }
}
