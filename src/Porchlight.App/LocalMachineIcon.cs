using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

internal static class LocalMachineIcon
{
    public static FontIconSource Source { get; } = new() { Glyph = LocalMachineGlyph.Desktop };

    static LocalMachineIcon() => _ = DetectAsync();

    static async Task DetectAsync()
    {
        var dispatcher = Source.DispatcherQueue;
        var glyph = await LocalMachineGlyph.DetectAsync(LocalChassis.ReadAsync()).ConfigureAwait(false);
        dispatcher.TryEnqueue(() => Source.Glyph = glyph);
    }
}
