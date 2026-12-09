using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    public ReflowExpander()
    {
        RegisterPropertyChangedCallback(IsExpandedProperty, (_, _) => Toggle());
        Unloaded += (_, _) => Settle();
    }

    protected override void OnApplyTemplate()
    {
        Settle();
        base.OnApplyTemplate(); // WinUI clips ExpanderContentClip and wires the native header/peer.
        clip = (Border)GetTemplateChild("ExpanderContentClip");
        Settle();
    }

    void Toggle()
    {
        if (clip is null) return;
        if (!IsLoaded || !uiSettings.AnimationsEnabled)
        {
            Settle();
            return;
        }

        double from = clip.Visibility == Visibility.Collapsed ? 0 : clip.ActualHeight;
        StopAnimation();
        clip.Height = from;
        clip.Visibility = Visibility.Visible;
        double to = 0;
        if (IsExpanded)
        {
            // Measure the full body without ever giving the surrounding StackPanel that height.
            clip.Child.Measure(new Size(ActualWidth, double.PositiveInfinity));
            to = clip.Child.DesiredSize.Height;
        }
        if (from == to)
        {
            Settle();
            return;
        }

        var reveal = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(IsExpanded ? 333 : 167),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true
        };
        Storyboard.SetTarget(reveal, clip);
        Storyboard.SetTargetProperty(reveal, "Height");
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
        clip.ClearValue(HeightProperty); // Expanded content tracks subsequent catalog changes at its natural height.
    }
}
