using System.Text;

namespace Porchlight.Terminal.Playground;

internal static class KittySpecimen
{
    // Solid 72 × 54 PNGs in the same eight columns and three reserved rows as Pi.
    public static readonly byte[] Red = Upload(
        "iVBORw0KGgoAAAANSUhEUgAAAEgAAAA2CAIAAADrp0ihAAAASUlEQVR42u3PAQkAAAjAsPcvrTVEBiuwpl5KTExMTExM" +
        "TExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTOxibAGSlyGyuCwovwAAAABJRU5ErkJggg==");
    public static readonly byte[] Blue = Upload(
        "iVBORw0KGgoAAAANSUhEUgAAAEgAAAA2CAIAAADrp0ihAAAASElEQVR42u3PAQkAAAjAsPcvrTVEBiuwap4SExMTExMT" +
        "ExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTEztoAU81IbKgo7AIAAAAAElFTkSuQmCC");

    private static byte[] Upload(string png) => Encoding.ASCII.GetBytes(
        $"\x1b_Ga=T,f=100,t=d,i=1,c=8,r=3,C=1,q=1;{png}\x1b\\");

    public static ReadOnlySpan<byte> Markers => "\x1b[?25lBEFORE\x1b[5;1HAFTER\x1b[2;1H"u8;
    public static ReadOnlySpan<byte> Clear => "\x1b_Ga=d,d=a\x1b\\"u8;
    public static ReadOnlySpan<byte> Redraw => "\x1b_Ga=p,i=1,c=8,r=3,C=1,q=1\x1b\\"u8;
    public static ReadOnlySpan<byte> Delete => "\x1b_Ga=d,d=I,i=1\x1b\\"u8;
}
