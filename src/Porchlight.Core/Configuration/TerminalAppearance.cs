namespace Porchlight.Core.Configuration;

/// Renderer appearance snapshot resolved from configuration. Null Blink leaves a newly
/// attached program alone until the user explicitly chooses a blink mode in Settings.
public sealed record TerminalAppearance
{
    public static TerminalAppearance Default { get; } = new();

    public TerminalFont Font { get; init; } = new();
    public TerminalScheme Scheme { get; init; } = BuiltInTerminalSchemes.Mocha;
    public CursorShape Cursor { get; init; } = CursorShape.Vintage;
    public bool? Blink { get; init; }
    public ScrollbarVisibility Scrollbar { get; init; } = ScrollbarVisibility.Visible;
    public IntenseTextStyle IntenseTextStyle { get; init; } = IntenseTextStyle.Bright;

    public bool BlinkEnabled => Blink ?? true;

    public static TerminalAppearance Resolve(SettingsCoordinator coordinator, TerminalScheme scheme)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(scheme);
        return new() {
            Font = coordinator.ResolvedFont,
            Scheme = scheme,
            Cursor = coordinator.CursorShape,
            Blink = coordinator.CursorBlink,
            Scrollbar = coordinator.ScrollbarVisibility,
            IntenseTextStyle = coordinator.IntenseTextStyle
        };
    }
}
