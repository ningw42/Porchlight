using System.Numerics;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Porchlight.App;

public sealed partial class BackstageStack : Button
{
    static readonly UISettings Settings = new();
    bool pickerOpen;

    public BackstageStack()
    {
        InitializeComponent();
        RegisterPropertyChangedCallback(IsPointerOverProperty, (_, _) => UpdateDeck());
        RegisterPropertyChangedCallback(FocusStateProperty, (_, _) => UpdateDeck());
        Loaded += (_, _) => UpdateDeck();
    }

    internal bool PickerOpen
    {
        set { pickerOpen = value; UpdateDeck(); }
    }

    void SizeArtwork(object sender, SizeChangedEventArgs args)
    {
        var size = args.NewSize;
        if (size.Width == 0 || size.Height == 0) return;

        // Keep the raised corner inside the maximized tab bar for large text. Reserve
        // its rise at layout time so toggling the fan never moves the count.
        var artwork = (FrameworkElement)sender;
        var radius = (float)((CornerRadius)Resources["DeckCornerRadius"]).TopLeft;
        double angle = -(double)Resources["DeckFanAngle"] * Math.PI / 180;
        double rise = -(double)Resources["DeckFanOffset"] + radius
            + (size.Width / 2 - radius) * Math.Sin(angle) + (size.Height / 2 - radius) * Math.Cos(angle);
        double center = (Height + artwork.Margin.Top - artwork.Margin.Bottom) / 2;
        double shift = Math.Clamp(Math.Ceiling(rise - center), 0, Math.Max(0, Height - center - size.Height / 2));
        artwork.RenderTransform = shift == 0 ? null : new TranslateTransform { Y = shift };

        // Clip the stationary parent, not the moving rear, so the face stays clear throughout the fan.
        var visual = ElementCompositionPreview.GetElementVisual((UIElement)GetTemplateChild("RearLayer"));
        var compositor = visual.Compositor;
        using var outside = CanvasGeometry.CreateRectangle(null,
            new Rect(-size.Width, -size.Height, 3 * size.Width, 3 * size.Height));
        using var face = CanvasGeometry.CreateRoundedRectangle(null, new Rect(0, 0, size.Width, size.Height), radius, radius);
        using var exposed = outside.CombineWith(face, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
        visual.Clip = compositor.CreateGeometricClip(compositor.CreatePathGeometry(new CompositionPath(exposed)));
    }

    void UpdateDeck()
    {
        bool active = pickerOpen || IsPointerOver || FocusState == FocusState.Keyboard;
        bool animate = Settings.AnimationsEnabled;
        VisualStateManager.GoToState(this, active ? "Active" : "Neutral", false);
        VisualStateManager.GoToState(this, active && animate ? "Fanned" : "Stacked", animate);
    }

    internal void Display(string scope, int count)
    {
        var text = count.ToString();
        CountText.MinWidth = Math.Max(16, 6 * text.Length + 6);
        CountText.Text = text;
        AutomationProperties.SetName(this, $"{scope} Backstage, {text}");
        Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
