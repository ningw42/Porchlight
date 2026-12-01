using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalFontTests
{
    static TerminalFont Read(string json)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return TerminalFont.ReadWindowsTerminalDefaults(input);
    }

    [TestMethod]
    public void ImportPreservesQuotedOrderMetricsAndOnlyRequestedTags()
    {
        var font = Read("""
            { "profiles": { "defaults": { "font": {
              // Decode WT face grammar at import into ordered family names, even a comma inside a name.
              "face": "'A, B', 'C', 'D'", "size": 14, "weight": 375,
              "cellHeight": "1.18", "cellWidth": 1.05, "colorGlyphs": true, "builtinGlyphs": false,
              "features": { "ss02": 1, "zero": 0 }, "axes": { "wdth": 92.5 },
            } }, "list": [{ "font": { "face": "Not the shared default" } }] } }
            """);
        CollectionAssert.AreEqual(new[] { "A, B", "C", "D" }, font.Families.ToArray());
        Assert.AreEqual("\"A, B\", C, D", FontFamilyList.Format(font.Families));
        Assert.AreEqual(14m, font.Size); Assert.AreEqual((ushort)375, font.Weight);
        Assert.AreEqual("1.18", font.CellHeight); Assert.AreEqual("1.05", font.CellWidth);
        Assert.IsFalse(font.BuiltinGlyphs); Assert.IsTrue(font.ColorGlyphs);
        Assert.AreEqual(2, font.Features.Count); Assert.AreEqual(1u, font.Features["ss02"]); Assert.AreEqual(0u, font.Features["zero"]);
        Assert.AreEqual(92.5f, font.Axes["wdth"]);
    }

    [TestMethod]
    public void ImportRejectsFractionalOrOutOfRangeOpenTypeFeatureValuesAndPreservesDecimalSize()
    {
        var font = Read("""{"profiles":{"defaults":{"font":{"size":12.3,"features":{"cv11":3,"ss01":0,"maxf":65535}}}}}""");
        CollectionAssert.AreEqual(new[] { "Cascadia Mono" }, font.Families.ToArray());
        Assert.AreEqual(12.3m, font.Size);
        Assert.AreEqual(3u, font.Features["cv11"]);
        Assert.AreEqual(0u, font.Features["ss01"]);
        Assert.AreEqual(65535u, font.Features["maxf"]);

        foreach (var bad in new[] {
            """{"profiles":{"defaults":{"font":{"face":""}}}}""",
            """{"profiles":{"defaults":{"font":{"features":{"ss01":1.5}}}}}""",
            """{"profiles":{"defaults":{"font":{"features":{"ss01":-1}}}}}""",
            """{"profiles":{"defaults":{"font":{"features":{"ss01":65536}}}}}"""
        })
        {
            Assert.ThrowsExactly<FormatException>(() => Read(bad), bad);
        }

        // Value equality compares Families, Features, and Axes contents rather than reference identity.
        var copy = font with {
            Families = [.. font.Families],
            Features = new(font.Features, StringComparer.Ordinal),
            Axes = new(font.Axes, StringComparer.Ordinal)
        };
        Assert.AreEqual(font, copy);
        Assert.AreEqual(font.GetHashCode(), copy.GetHashCode());
    }

    [TestMethod]
    public void NoFeatureMapMeansNoForcedFeatures()
    {
        var font = Read("""{"profiles":{"defaults":{"font":{"weight":"semi-bold"}}}}""");
        Assert.AreEqual((ushort)600, font.Weight); Assert.IsEmpty(font.Features);
        Assert.ThrowsExactly<FormatException>(() => Read("""{"profiles":{"list":[]}}"""));
    }
}
