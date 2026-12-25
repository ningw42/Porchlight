using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Porchlight.App;

// A downward Expander whose layout edge, not just its painted content, moves with the reveal.
public sealed class ReflowExpander : Expander
{
    readonly UISettings uiSettings = new();
    Border? clip;
    Storyboard? animation;
    double targetHeight;

    public static readonly DependencyProperty HeaderHeightProperty = DependencyProperty.Register(
        nameof(HeaderHeight), typeof(double), typeof(ReflowExpander), new PropertyMetadata(24d));

    public double HeaderHeight
    {
        get => (double)GetValue(HeaderHeightProperty);
        set => SetValue(HeaderHeightProperty, value);
    }

    internal ToggleButton? HeaderToggle => GetTemplateChild("HeaderToggle") as ToggleButton;

    public ReflowExpander()
    {
        // Groups align their rows to this chrome before the header template is applied.
        BorderThickness = new Thickness(1);
        Padding = new Thickness(3, 0, 3, 0);
        RegisterPropertyChangedCallback(IsExpandedProperty, (_, _) => UpdateReveal());
        Unloaded += (_, _) => Settle();
    }

    protected override void OnApplyTemplate()
    {
        if (clip?.Child is FrameworkElement oldBody) oldBody.SizeChanged -= BodySizeChanged;
        Settle();
        base.OnApplyTemplate(); // WinUI clips ExpanderContentClip and supplies the ExpandCollapse peer.
        clip = (Border)GetTemplateChild("ExpanderContentClip");
        ((FrameworkElement)clip.Child).SizeChanged += BodySizeChanged;
        Settle();
    }

    void BodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsExpanded && animation is not null && e.PreviousSize.Height != e.NewSize.Height && e.NewSize.Height != targetHeight)
            UpdateReveal();
    }

    void UpdateReveal()
    {
        if (clip is null) return;
        if (!IsLoaded || !uiSettings.AnimationsEnabled)
        {
            Settle();
            return;
        }

        double from = clip.Visibility == Visibility.Collapsed ? 0 : clip.ActualHeight;
        StopAnimation();
        clip.MaxHeight = from; // A shrinking/empty body never reserves more than its natural height.
        clip.Visibility = Visibility.Visible;
        double to = 0;
        if (IsExpanded)
        {
            // Measure the full body without ever giving the surrounding StackPanel that height.
            clip.Child.Measure(new Size(ActualWidth, double.PositiveInfinity));
            to = clip.Child.DesiredSize.Height;
        }
        if (from == to || (IsExpanded && to == 0))
        {
            Settle();
            return;
        }

        targetHeight = to;
        var reveal = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(IsExpanded ? 333 : 167),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true
        };
        Storyboard.SetTarget(reveal, clip);
        Storyboard.SetTargetProperty(reveal, "MaxHeight");
        animation = new Storyboard();
        animation.Children.Add(reveal);
        animation.Completed += RevealCompleted;
        animation.Begin();
    }

    void RevealCompleted(object? sender, object e)
    {
        if (sender is Storyboard finished && finished == animation) Settle();
    }

    void StopAnimation()
    {
        if (animation is null) return;
        animation.Completed -= RevealCompleted;
        animation.Stop();
        animation = null;
    }

    void Settle()
    {
        StopAnimation();
        if (clip is null) return;
        clip.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed;
        clip.ClearValue(MaxHeightProperty); // Expanded content tracks subsequent catalog changes at its natural height.
    }
}
