using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Porchlight.App;

internal sealed class ProgramIcon : DependencyObject
{
    static readonly FontFamily Family = new("ms-appx:///Assets/PorchlightProgramIcons.ttf#Porchlight Program Icons");
    static readonly AccessibilitySettings Accessibility = new();
    static readonly UISettings Colors = new();

    public static readonly DependencyProperty SpecProperty = DependencyProperty.RegisterAttached(
        "Spec", typeof(ProgramIconSpec), typeof(ProgramIcon), new PropertyMetadata(null, OnSpecChanged));

    public static ProgramIconSpec? GetSpec(FrameworkElement owner) => (ProgramIconSpec?)owner.GetValue(SpecProperty);
    public static void SetSpec(FrameworkElement owner, ProgramIconSpec spec)
    {
        if (GetSpec(owner) != spec) owner.SetValue(SpecProperty, spec);
    }

    internal static void SetAgent(FontIcon icon, ProgramIdentity program)
    {
        SetSpec(icon, ProgramIconCatalog.Resolve(program, ProgramIconRole.Agent));
        // Agent rows and notices bind their icon's accessible name to this tooltip.
        if (!Equals(ToolTipService.GetToolTip(icon), program.DisplayName))
            ToolTipService.SetToolTip(icon, program.DisplayName);
    }

    internal static string ProgramName(TerminalSessionSnapshot session) => session.Program?.DisplayName ?? "Program";

    internal static ProgramIconSpec ForSession(TerminalSessionSnapshot session, bool agent = false) =>
        ProgramIconCatalog.Resolve(session.Program, agent ? ProgramIconRole.Agent : ProgramIconRole.Terminal);

    internal static void SetSession(FontIcon icon, TerminalSessionSnapshot session, bool agent = false)
    {
        SetSpec(icon, ForSession(session, agent));
        AutomationProperties.SetName(icon, ProgramName(session));
    }

    static void OnSpecChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var owner = (FrameworkElement)sender;
        if (args.OldValue == null)
        {
            if (owner is FontIcon icon)
            {
                icon.FontFamily = Family;
                icon.IsTextScaleFactorEnabled = false;
                icon.Width = icon.Height = icon.FontSize;
                AutomationProperties.SetAutomationId(icon, "ProgramIcon");
            }
            WatchTheme(owner);
        }
        Render(owner);
    }

    static void WatchTheme(FrameworkElement owner)
    {
        // High Contrast can switch without changing ActualTheme. Listen only while mounted.
        var queue = owner.DispatcherQueue;
        void ContrastChanged(UISettings sender, object args) => queue.TryEnqueue(() => Render(owner));
        owner.ActualThemeChanged += (element, _) => Render(element);
        owner.Loaded += (_, _) =>
        {
            Colors.ColorValuesChanged -= ContrastChanged;
            Colors.ColorValuesChanged += ContrastChanged;
            Render(owner);
        };
        owner.Unloaded += (_, _) => Colors.ColorValuesChanged -= ContrastChanged;
        if (owner.IsLoaded) Colors.ColorValuesChanged += ContrastChanged;
    }

    static void Render(FrameworkElement owner)
    {
        if (GetSpec(owner) is not { } spec) return;
        var tint = Accessibility.HighContrast ? null : owner.ActualTheme == ElementTheme.Light ? spec.LightTint : spec.DarkTint;
        Color? color = tint is { } rgb ? Color.FromArgb(255, rgb.R, rgb.G, rgb.B) : null;
        if (owner is FontIcon icon)
        {
            icon.Glyph = spec.Glyph;
            if (color is { } ink) icon.Foreground = new SolidColorBrush(ink);
            else icon.ClearValue(IconElement.ForegroundProperty);
            return;
        }
        var tab = (TabViewItem)owner;
        if (tab.IconSource is FontIconSource current && current.Glyph == spec.Glyph &&
            (current.Foreground as SolidColorBrush)?.Color == color) return;
        // TabView copies IconSource into its template; editing an existing source doesn't repaint it.
        var source = new FontIconSource { FontFamily = Family, Glyph = spec.Glyph, FontSize = 16, IsTextScaleFactorEnabled = false };
        if (color is { } value) source.Foreground = new SolidColorBrush(value);
        tab.IconSource = source;
    }
}
