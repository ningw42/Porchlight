using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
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

    public static ProgramIconSpec? GetSpec(FontIcon icon) => (ProgramIconSpec?)icon.GetValue(SpecProperty);
    public static void SetSpec(FontIcon icon, ProgramIconSpec spec)
    {
        if (GetSpec(icon) != spec) icon.SetValue(SpecProperty, spec);
    }

    internal static void SetTab(TabViewItem tab, TerminalSessionSnapshot session, bool agent)
    {
        var spec = ForSession(session, agent);
        if (!Equals(tab.GetValue(SpecProperty), spec)) tab.SetValue(SpecProperty, spec);
    }

    internal static void SetAgent(FontIcon icon, ProgramIdentity program)
    {
        if (GetSpec(icon) == null)
            icon.SetBinding(AutomationProperties.NameProperty, new Binding {
                RelativeSource = new RelativeSource { Mode = RelativeSourceMode.Self },
                Path = new PropertyPath("(ToolTipService.ToolTip)")
            });
        SetSpec(icon, ProgramIconCatalog.Resolve(program, ProgramIconRole.Agent));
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
        if (sender is not FrameworkElement owner) throw new ArgumentException("Expected a program icon or tab.");
        bool first = args.OldValue == null;
        if (first) WatchTheme(owner);
        Render(owner, first);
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

    static void Render(FrameworkElement owner, bool first = false)
    {
        if (owner.GetValue(SpecProperty) is not ProgramIconSpec spec) return;
        var tint = Accessibility.HighContrast ? null : owner.ActualTheme == ElementTheme.Light ? spec.LightTint : spec.DarkTint;
        Color? color = tint is { } rgb ? Color.FromArgb(255, rgb.R, rgb.G, rgb.B) : null;
        if (owner is FontIcon icon)
        {
            if (first)
            {
                icon.FontFamily = Family;
                icon.IsTextScaleFactorEnabled = false;
                icon.Width = icon.Height = icon.FontSize;
                AutomationProperties.SetAutomationId(icon, "ProgramIcon");
            }
            icon.Glyph = spec.Glyph;
            if (color is { } ink) icon.Foreground = new SolidColorBrush(ink);
            else icon.ClearValue(IconElement.ForegroundProperty);
            return;
        }
        if (owner is not TabViewItem tab) throw new ArgumentException("Expected a program icon or tab.");
        if (tab.IconSource is FontIconSource current && current.Glyph == spec.Glyph &&
            (current.Foreground as SolidColorBrush)?.Color == color) return;
        // TabView copies IconSource into its template; editing an existing source doesn't repaint it.
        var source = new FontIconSource { FontFamily = Family, Glyph = spec.Glyph, FontSize = 14, IsTextScaleFactorEnabled = false };
        if (color is { } value) source.Foreground = new SolidColorBrush(value);
        tab.IconSource = source;
    }
}
