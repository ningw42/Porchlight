using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Porchlight.App;

public sealed class SettingsLaunchButton : Button
{
    internal event Action? AutomationFocusRequested;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(SettingsLaunchButton button) : ButtonAutomationPeer(button)
    {
        protected override void SetFocusCore()
        {
            // UIA requests focus before Invoke even if the trigger is already focused.
            // In that case XAML won't raise GettingFocus a second time.
            button.AutomationFocusRequested?.Invoke();
            base.SetFocusCore();
        }
    }
}
