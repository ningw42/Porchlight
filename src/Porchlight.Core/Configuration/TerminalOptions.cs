namespace Porchlight.Core.Configuration;

/// Terminal control options resolved from configuration. Null Blink leaves a newly
/// attached program alone until the user explicitly chooses a blink mode in Settings.
public sealed record TerminalOptions
{
    public static TerminalOptions Default { get; } = new();

    public TerminalFont Font { get; init; } = new();
    public TerminalScheme Scheme { get; init; } = BuiltInTerminalSchemes.Mocha;
    public CursorShape Cursor { get; init; } = CursorShape.Vintage;
    public bool? Blink { get; init; }
    public ScrollbarVisibility Scrollbar { get; init; } = ScrollbarVisibility.Visible;
    public IntenseTextStyle IntenseTextStyle { get; init; } = IntenseTextStyle.Bright;
    public bool CopyOnSelection { get; init; }
    public bool AllowOsc52ClipboardWrite { get; init; }

    public bool BlinkEnabled => Blink ?? true;

    /// Compares only the options rendered by the read-only preview.
    public bool RendersSamePreviewAs(TerminalOptions other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Font == other.Font && Scheme.HasSameColorsAs(other.Scheme) && Cursor == other.Cursor &&
            BlinkEnabled == other.BlinkEnabled && Scrollbar == other.Scrollbar && IntenseTextStyle == other.IntenseTextStyle;
    }

    public static TerminalOptions Resolve(SettingsCoordinator coordinator, TerminalScheme scheme)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(scheme);
        return new() {
            Font = coordinator.ResolvedFont,
            Scheme = scheme,
            Cursor = coordinator.CursorShape,
            Blink = coordinator.CursorBlink,
            Scrollbar = coordinator.ScrollbarVisibility,
            IntenseTextStyle = coordinator.IntenseTextStyle,
            CopyOnSelection = coordinator.CopyOnSelection,
            AllowOsc52ClipboardWrite = coordinator.AllowOsc52ClipboardWrite
        };
    }
}
