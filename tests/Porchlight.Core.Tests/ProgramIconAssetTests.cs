using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using UglyToad.PdfPig.Fonts.TrueType;
using UglyToad.PdfPig.Fonts.TrueType.Parser;

namespace Porchlight.Core.Tests;

[TestClass]
public class ProgramIconAssetTests
{
    static TrueTypeFont ReadShippedFont()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "PorchlightProgramIcons.ttf");
        return TrueTypeFontParser.Parse(new TrueTypeDataBytes(File.ReadAllBytes(path)));
    }

    static Dictionary<string, T> Read<T>(string resource)
    {
        using var stream = typeof(ProgramIconCatalog).Assembly.GetManifestResourceStream(
            $"Porchlight.Core.ProgramIcons.{resource}.json");
        Assert.IsNotNull(stream);
        return JsonSerializer.Deserialize<Dictionary<string, T>>(stream, new JsonSerializerOptions { AllowDuplicateProperties = false })!;
    }

    [TestMethod]
    public void ShippedFontMapsExactlyTheCatalogToNamedPrivateUseGlyphs()
    {
        var keys = Read<JsonElement>("catalog").Keys;
        var glyphs = Read<string>("Generated.glyphs");
        CollectionAssert.AreEquivalent(keys.ToArray(), glyphs.Keys.ToArray());
        CollectionAssert.AllItemsAreUnique(glyphs.Values.ToArray());

        var font = ReadShippedFont();
        var names = font.TableRegister.PostScriptTable!.GlyphNames;
        CollectionAssert.AreEquivalent(new[] { ".notdef" }.Concat(keys).ToArray(), names.ToArray());
        Assert.IsNotNull(font.WindowsUnicodeCMap);
        foreach (var cmap in font.TableRegister.CMapTable!.SubTables)
        {
            int mapped = Enumerable.Range(0, 0x10000).Count(c => cmap.CharacterCodeToGlyphIndex(c) != 0);
            Assert.AreEqual(keys.Count, mapped);
        }
        foreach (var (key, glyph) in glyphs)
        {
            Assert.AreEqual(1, glyph.Length, key);
            Assert.IsTrue(glyph[0] is >= '\uE000' and <= '\uF8FF', key);
            var icon = ProgramIconCatalog.Resolve(new("Program", key), ProgramIconRole.Terminal);
            Assert.AreEqual(key, icon.Key);
            Assert.AreEqual(glyph, icon.Glyph, key);
            Assert.IsTrue(font.TryGetPath(glyph[0], out var contours) && contours.Count > 0, key);
            foreach (var cmap in font.TableRegister.CMapTable!.SubTables)
                Assert.AreEqual(key, names[cmap.CharacterCodeToGlyphIndex(glyph[0])]);
        }
    }

    [TestMethod]
    public void EveryIconSourceHasAnAttributionInTheBundledNotices()
    {
        string notices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ProgramIcons-NOTICES.txt"));
        string license = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "herdr-app-LICENSE.txt"));
        Assert.Contains("Apache License", license);
        foreach (var entry in Read<JsonElement>("catalog").Values)
            Assert.Contains($"[{entry.GetProperty("source").GetString()}]", notices);
        foreach (var credit in new[] { "Simple Icons", "CC0 1.0", "LobeHub", "Lucide", "Feather", "oh-my-pi", "trademarks" })
            Assert.Contains(credit, notices);
    }

    [TestMethod]
    public void FontIdentifierMatchesTheCurrentSvgArtwork()
    {
        var assembly = typeof(ProgramIconAssetTests).Assembly;
        var files = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".svg", StringComparison.Ordinal));
        var keys = Read<JsonElement>("catalog").Keys;
        CollectionAssert.AreEquivalent(keys.Select(k => k + ".svg").ToArray(), files.ToArray());
        var outlines = new HashSet<string>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var key in keys.Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(key + ".svg")!);
            var svg = reader.ReadToEnd().ReplaceLineEndings("\n");
            Assert.IsTrue(outlines.Add(svg), $"Duplicate program artwork: {key}.");
            hash.AppendData(Encoding.UTF8.GetBytes(svg));
        }
        var names = ReadShippedFont().TableRegister.NameTable!.NameRecords;
        var expected = Convert.ToHexStringLower(hash.GetHashAndReset());
        Assert.IsTrue(names.Any(n => n?.NameId == 3 && n.Value == expected), "Regenerate the program icon font.");
    }

    [TestMethod]
    public void AllIdentifiersAreUnambiguousIgnoringCase()
    {
        var catalog = Read<JsonElement>("catalog");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in catalog)
        {
            Assert.IsTrue(ids.Add(key), key);
            if (!entry.TryGetProperty("aliases", out var aliases)) continue;
            foreach (var element in aliases.EnumerateArray())
            {
                var alias = element.GetString()!;
                Assert.IsTrue(ids.Add(alias), $"Conflicting program ID: {alias}.");
                var icon = ProgramIconCatalog.Resolve(new("App", alias.ToUpperInvariant()), ProgramIconRole.Agent);
                Assert.AreEqual(key, icon.Key, alias);
            }
        }
    }

    [TestMethod]
    public void TintsArePairedAndContrastWithDarkAndLightChrome()
    {
        foreach (var (key, entry) in Read<JsonElement>("catalog"))
        {
            var icon = ProgramIconCatalog.Resolve(new("App", key), ProgramIconRole.Terminal);
            Assert.AreEqual(icon.DarkTint.HasValue, icon.LightTint.HasValue, key);
            Check("darkTint", icon.DarkTint, 0x2C);
            Check("lightTint", icon.LightTint, 0xF3);

            void Check(string property, Rgb? tint, byte chrome)
            {
                Assert.AreEqual(entry.TryGetProperty(property, out var hex), tint.HasValue, key);
                if (tint is not { } color) return;
                string rgb = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
                Assert.AreEqual(hex.GetString(), rgb, ignoreCase: true, message: key);
                double background = Linear(chrome);
                double foreground = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
                double ratio = (Math.Max(foreground, background) + 0.05) / (Math.Min(foreground, background) + 0.05);
                Assert.IsTrue(ratio >= 4.5, $"{key} {property}: {ratio:F2}:1");
            }
        }

        static double Linear(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
    }
}
