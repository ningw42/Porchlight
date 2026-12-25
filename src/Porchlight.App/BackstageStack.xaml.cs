using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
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
        CountText.MinWidth = 16 + 6 * Math.Max(0, text.Length - 2);
        CountText.Text = text;
        AutomationProperties.SetName(this, $"{scope} Backstage, {text}");
        Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
