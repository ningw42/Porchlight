using Porchlight.Core;
using Porchlight.Core.Configuration;

namespace Porchlight.App;

internal sealed class ShortcutPreferences
{
    readonly SettingsCoordinator settings;
    readonly WindowShortcuts window;

    internal ShortcutPreferences(SettingsCoordinator settings, WindowShortcuts window)
    {
        this.settings = settings;
        this.window = window;
        Publish();
    }

    internal ShortcutMap Bindings => window.Bindings;

    internal void Set(ShortcutAction action, KeyChord? chord)
    {
        if (chord is { } candidate) settings.SetShortcut(action, candidate);
        else settings.UnbindShortcut(action);
        Publish();
    }

    internal void ResetAll()
    {
        settings.ResetAllShortcuts();
        Publish();
    }

    void Publish() => window.ApplyBindings(settings.Shortcuts);
}
