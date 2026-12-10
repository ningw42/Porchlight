using System.Collections.Immutable;
using Microsoft.Terminal.Control;
using Microsoft.Terminal.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core.Configuration;
using Windows.UI.Text;

namespace Porchlight.App;

internal sealed partial class ControlSettings(TerminalAppearance initial) : IControlSettings
{
    internal const uint DefaultCursorHeight = 25;

    readonly (bool Bold, bool Bright) intenseTextStyle = NativeIntenseTextStyle(initial.IntenseTextStyle);

    static Color Native(Rgb c) => new(c.R, c.G, c.B, 255);

    static (bool Bold, bool Bright) NativeIntenseTextStyle(IntenseTextStyle style) => style switch {
        IntenseTextStyle.None => (false, false),
        IntenseTextStyle.Bold => (true, false),
        IntenseTextStyle.Bright => (false, true),
        IntenseTextStyle.All => (true, true),
        _ => throw new ArgumentOutOfRangeException(nameof(style), style, "Unsupported intense text style.")
    };

    static CursorStyle NativeCursorShape(Porchlight.Core.Configuration.CursorShape shape) => shape switch {
        Porchlight.Core.Configuration.CursorShape.Vintage => CursorStyle.Vintage,
        Porchlight.Core.Configuration.CursorShape.Bar => CursorStyle.Bar,
        Porchlight.Core.Configuration.CursorShape.Underscore => CursorStyle.Underscore,
        Porchlight.Core.Configuration.CursorShape.FilledBox => CursorStyle.FilledBox,
        Porchlight.Core.Configuration.CursorShape.EmptyBox => CursorStyle.EmptyBox,
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unsupported cursor shape.")
    };

    static ScrollbarState NativeScrollbarState(ScrollbarVisibility visibility) => visibility switch {
        ScrollbarVisibility.Visible => ScrollbarState.Visible,
        ScrollbarVisibility.Hidden => ScrollbarState.Hidden,
        ScrollbarVisibility.Always => ScrollbarState.Always,
        _ => throw new ArgumentOutOfRangeException(nameof(visibility), visibility, "Unsupported scrollbar visibility.")
    };

    // ==================== ICoreScheme ====================

    readonly Color[] colorTable = initial.Scheme.Ansi.Select(Native).ToArray();
    public void GetColorTable(out Color[] table) => table = [.. colorTable];
    public Color CursorColor { get; } = Native(initial.Scheme.Cursor);
    public Color DefaultForeground { get; } = Native(initial.Scheme.Foreground);
    public Color DefaultBackground { get; } = Native(initial.Scheme.Background);
    public Color SelectionBackground { get; } = Native(initial.Scheme.Selection);

    // ==================== ICoreAppearance ====================

    public AdjustTextMode AdjustIndistinguishableColors { get; } = AdjustTextMode.Automatic;

    public uint CursorHeight { get; } = DefaultCursorHeight;

    public CursorStyle CursorShape { get; } = NativeCursorShape(initial.Cursor);

    public bool IntenseIsBold => intenseTextStyle.Bold;

    public bool IntenseIsBright => intenseTextStyle.Bright;

    // ==================== IControlAppearance ====================

    public string BackgroundImage { get; } = string.Empty;

    public HorizontalAlignment BackgroundImageHorizontalAlignment { get; } = HorizontalAlignment.Center;

    public float BackgroundImageOpacity { get; } = 1.0f;

    public Stretch BackgroundImageStretchMode { get; } = Stretch.UniformToFill;

    public VerticalAlignment BackgroundImageVerticalAlignment { get; } = VerticalAlignment.Center;

    public float Opacity { get; } = 1.0f;

    public string PixelShaderImagePath { get; } = string.Empty;

    public string PixelShaderPath { get; } = string.Empty;

    public bool RetroTerminalEffect { get; } = false;

    public bool UseAcrylic { get; } = false;

    // ==================== ICoreSettings ====================

    public bool AllowKittyKeyboardMode { get; } = true;

    public bool AllowVtChecksumReport { get; } = false;

    public bool AllowVtClipboardWrite { get; } = false;

    public bool AltGrAliasing { get; } = true;

    public string AnswerbackMessage { get; } = string.Empty;

    public bool AutoMarkPrompts { get; } = false;

    public bool DetectURLs { get; } = true;

    public bool ForceVTInput { get; } = false;

    public int HistorySize { get; } = 2000;

    public int InitialCols { get; } = 80;

    public int InitialRows { get; } = 30;

    public bool RainbowSuggestions { get; } = true;

    public bool SnapOnInput { get; } = true;

    public Color? StartingTabColor { get; } = null;

    public string StartingTitle { get; } = string.Empty;

    public bool SuppressApplicationTitle { get; } = false;

    public Color? TabColor { get; } = null;

    public bool TrimBlockSelection { get; } = true;

    public string WordDelimiters { get; } = " ./\\()\"'-:,.;<>~!@#$%^&*|+=[]{}~?│";

    // ==================== IControlSettings ====================

    public AmbiguousWidth AmbiguousWidth { get; } = AmbiguousWidth.Narrow;

    public TextAntialiasingMode AntialiasingMode { get; } = TextAntialiasingMode.Grayscale;

    public string CellHeight { get; } = initial.Font.CellHeight;

    public string CellWidth { get; } = initial.Font.CellWidth;

    public string Commandline { get; } = string.Empty;

    public CopyFormat CopyFormatting { get; } = CopyFormat.None;

    public bool CopyOnSelect { get; } = false;

    public DefaultInputScope DefaultInputScope { get; } = DefaultInputScope.Default;

    public bool DisablePartialInvalidation { get; } = false;

    public string DragDropDelimiter { get; } = " ";

    public bool EnableBuiltinGlyphs { get; } = initial.Font.BuiltinGlyphs;

    public bool EnableColorGlyphs { get; } = initial.Font.ColorGlyphs;

    public bool EnableUnfocusedAcrylic { get; } = false;

    public bool FocusFollowMouse { get; } = false;

    // WinRT requires writable IMaps. Hand out native copies, not the snapshot itself.
    readonly ImmutableDictionary<string, float> axes = initial.Font.Axes.ToImmutableDictionary(StringComparer.Ordinal);
    readonly ImmutableDictionary<string, uint> features = initial.Font.Features.ToImmutableDictionary(StringComparer.Ordinal);
    public IDictionary<string, float> FontAxes => NativeFeatures.Create(axes);

    public string FontFace { get; } = FontFamilyList.Format(initial.Font.Families);

    public IDictionary<string, float> FontFeatures => NativeFeatures.Create(features);

    public float FontSize { get; } = (float)initial.Font.Size;

    public FontWeight FontWeight { get; } = new() { Weight = initial.Font.Weight };

    public GraphicsAPI GraphicsAPI { get; } = GraphicsAPI.Automatic;

    public string Padding { get; } = "8, 8, 8, 8";

    public PathTranslationStyle PathTranslationStyle { get; } = PathTranslationStyle.None;

    public bool RepositionCursorWithMouse { get; } = false;

    public bool RightClickContextMenu { get; } = false;

    public ScrollbarState ScrollState { get; } = NativeScrollbarState(initial.Scrollbar);

    public bool ScrollToChangeOpacity { get; } = true;

    public bool ScrollToZoom { get; } = true;

    public Guid SessionId { get; } = Guid.NewGuid();

    public bool ShowMarks { get; } = false;

    public bool SoftwareRendering { get; } = false;

    public string StartingDirectory { get; } = string.Empty;

    public TextMeasurement TextMeasurement { get; } = TextMeasurement.Graphemes;

    public bool UseBackgroundImageForWindow { get; } = false;
}
