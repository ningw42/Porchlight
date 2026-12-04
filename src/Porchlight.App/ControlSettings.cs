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

    sealed class NativeFont(TerminalAppearance appearance)
    {
        internal readonly TerminalFont Font = appearance.Font;
        internal readonly string Face = FontFamilyList.Format(appearance.Font.Families);
        internal readonly IDictionary<string, float> Features = NativeFeatures.Create(appearance.Font.Features);
        internal readonly IDictionary<string, float> Axes = NativeFeatures.Create(appearance.Font.Axes);
    }
    NativeFont font = new(initial);
    readonly (bool Bold, bool Bright) intenseTextStyle = NativeIntenseTextStyle(initial.IntenseTextStyle);
    internal void SetFont(TerminalAppearance appearance) => font = new(appearance);
    internal void SetScrollbar(TerminalAppearance appearance) => ScrollState = NativeScrollbarState(appearance.Scrollbar);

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
    public void GetColorTable(out Color[] table) => table = colorTable;
    public Color CursorColor { get; } = Native(initial.Scheme.Cursor);
    public Color DefaultForeground { get; } = Native(initial.Scheme.Foreground);
    public Color DefaultBackground { get; } = Native(initial.Scheme.Background);
    public Color SelectionBackground { get; } = Native(initial.Scheme.Selection);

    // ==================== ICoreAppearance ====================

    public AdjustTextMode AdjustIndistinguishableColors { get; set; } = AdjustTextMode.Automatic;

    public uint CursorHeight { get; set; } = DefaultCursorHeight;

    public CursorStyle CursorShape { get; } = NativeCursorShape(initial.Cursor);

    public bool IntenseIsBold => intenseTextStyle.Bold;

    public bool IntenseIsBright => intenseTextStyle.Bright;

    // ==================== IControlAppearance ====================

    public string BackgroundImage { get; set; } = string.Empty;

    public HorizontalAlignment BackgroundImageHorizontalAlignment { get; set; } = HorizontalAlignment.Center;

    public float BackgroundImageOpacity { get; set; } = 1.0f;

    public Stretch BackgroundImageStretchMode { get; set; } = Stretch.UniformToFill;

    public VerticalAlignment BackgroundImageVerticalAlignment { get; set; } = VerticalAlignment.Center;

    public float Opacity { get; set; } = 1.0f;

    public string PixelShaderImagePath { get; set; } = string.Empty;

    public string PixelShaderPath { get; set; } = string.Empty;

    public bool RetroTerminalEffect { get; set; } = false;

    public bool UseAcrylic { get; set; } = false;

    // ==================== ICoreSettings ====================

    public bool AllowKittyKeyboardMode { get; set; } = true;

    public bool AllowVtChecksumReport { get; set; } = false;

    public bool AllowVtClipboardWrite { get; set; } = false;

    public bool AltGrAliasing { get; set; } = true;

    public string AnswerbackMessage { get; set; } = string.Empty;

    public bool AutoMarkPrompts { get; set; } = false;

    public bool DetectURLs { get; set; } = true;

    public bool ForceVTInput { get; set; } = false;

    public int HistorySize { get; set; } = 2000;

    public int InitialCols { get; set; } = 80;

    public int InitialRows { get; set; } = 30;

    public bool RainbowSuggestions { get; set; } = true;

    public bool SnapOnInput { get; set; } = true;

    public Color? StartingTabColor { get; set; } = null;

    public string StartingTitle { get; set; } = string.Empty;

    public bool SuppressApplicationTitle { get; set; } = false;

    public Color? TabColor { get; set; } = null;

    public bool TrimBlockSelection { get; set; } = true;

    public string WordDelimiters { get; set; } = " ./\\()\"'-:,.;<>~!@#$%^&*|+=[]{}~?│";

    // ==================== IControlSettings ====================

    public AmbiguousWidth AmbiguousWidth { get; set; } = AmbiguousWidth.Narrow;

    public TextAntialiasingMode AntialiasingMode { get; set; } = TextAntialiasingMode.Grayscale;

    public string CellHeight => font.Font.CellHeight;

    public string CellWidth => font.Font.CellWidth;

    public string Commandline { get; set; } = string.Empty;

    public CopyFormat CopyFormatting { get; set; } = CopyFormat.None;

    public bool CopyOnSelect { get; set; } = false;

    public DefaultInputScope DefaultInputScope { get; set; } = DefaultInputScope.Default;

    public bool DisablePartialInvalidation { get; set; } = false;

    public string DragDropDelimiter { get; set; } = " ";

    public bool EnableBuiltinGlyphs => font.Font.BuiltinGlyphs;

    public bool EnableColorGlyphs => font.Font.ColorGlyphs;

    public bool EnableUnfocusedAcrylic { get; set; } = false;

    public bool FocusFollowMouse { get; set; } = false;

    public IDictionary<string, float> FontAxes => font.Axes;

    public string FontFace => font.Face;

    public IDictionary<string, float> FontFeatures => font.Features;

    public float FontSize => (float)font.Font.Size;

    public FontWeight FontWeight => new() { Weight = font.Font.Weight };

    public GraphicsAPI GraphicsAPI { get; set; } = GraphicsAPI.Automatic;

    public string Padding { get; set; } = "8, 8, 8, 8";

    public PathTranslationStyle PathTranslationStyle { get; set; } = PathTranslationStyle.None;

    public bool RepositionCursorWithMouse { get; set; } = false;

    public bool RightClickContextMenu { get; set; } = false;

    public ScrollbarState ScrollState { get; set; } = NativeScrollbarState(initial.Scrollbar);

    public bool ScrollToChangeOpacity { get; set; } = true;

    public bool ScrollToZoom { get; set; } = true;

    public Guid SessionId { get; set; } = Guid.NewGuid();

    public bool ShowMarks { get; set; } = false;

    public bool SoftwareRendering { get; set; } = false;

    public string StartingDirectory { get; set; } = string.Empty;

    public TextMeasurement TextMeasurement { get; set; } = TextMeasurement.Graphemes;

    public bool UseBackgroundImageForWindow { get; set; } = false;
}
