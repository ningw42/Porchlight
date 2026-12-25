using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

internal static class LocalMachineIcon
{
    public static FontIconSource Source { get; } = new() { Glyph = LocalMachineGlyph.Desktop };

    static LocalMachineIcon() => _ = DetectAsync();

    static async Task DetectAsync() => Source.Glyph = await LocalMachineGlyph.DetectAsync(LocalChassis.ReadAsync());
}
