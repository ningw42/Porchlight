using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Porchlight.App;

public sealed partial class BackstageStack : Button
{
    public BackstageStack() => InitializeComponent();

    internal void Display(string scope, int count)
    {
        Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CountText.Text = count.ToString();
        AutomationProperties.SetName(this, $"{scope} Backstage, {count}");
    }
}
