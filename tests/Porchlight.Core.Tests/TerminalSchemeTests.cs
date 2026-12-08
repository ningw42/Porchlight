using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalSchemeTests
{
    static Dictionary<string, string> Colors() => new() {
        ["name"]="Example", ["background"]="#1e1e2e", ["foreground"]="#cdd6f4", ["selectionBackground"]="#585B70", ["cursorColor"]="#F5E0DC",
        ["brightWhite"]="#0f0000", ["brightCyan"]="#0e0000", ["brightPurple"]="#0d0000", ["brightBlue"]="#0c0000",
        ["brightYellow"]="#0b0000", ["brightGreen"]="#0a0000", ["brightRed"]="#090000", ["brightBlack"]="#080000",
        ["white"]="#070000", ["cyan"]="#060000", ["purple"]="#050000", ["blue"]="#040000",
        ["yellow"]="#030000", ["green"]="#020000", ["red"]="#010000", ["black"]="#000000"
    };
    static TerminalScheme Read(Dictionary<string,string> colors, string name = "Example")
    {
        string json = "{ /* settings.json */ \"schemes\":[{\"name\":\"Unrelated\"}," + JsonSerializer.Serialize(colors) + ",],}";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return TerminalScheme.Read(input,name);
    }
    [TestMethod]
    public void NamedSchemeUsesAnsiIndexOrderAndAllFourSpecialColors()
    {
        var s = Read(Colors());
        Assert.AreEqual(new Rgb(30,30,46),s.Background); Assert.AreEqual(new Rgb(205,214,244),s.Foreground);
        Assert.AreEqual(new Rgb(245,224,220),s.Cursor); Assert.AreEqual(new Rgb(88,91,112),s.Selection);
        Assert.AreEqual(16,s.Ansi.Count);
        for (byte i=0;i<16;i++) Assert.AreEqual(new Rgb(i,0,0),s.Ansi[i]);
    }
    [TestMethod]
    public void CatppuccinCatalogSeparatesLightAndDarkPalettes()
    {
        CollectionAssert.AreEqual(new[] { "Catppuccin Latte" }, BuiltInTerminalSchemes.Light.Select(s => s.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "Catppuccin Frappe", "Catppuccin Macchiato", "Catppuccin Mocha" },
            BuiltInTerminalSchemes.Dark.Select(s => s.Name).ToArray());
    }

    [TestMethod]
    [DataRow("Catppuccin Latte", "4C4F69", "EFF1F5", "DC8A78", "ACB0BE", new[] {
        "5C5F77", "D20F39", "40A02B", "DF8E1D", "1E66F5", "EA76CB", "179299", "ACB0BE",
        "6C6F85", "DE293E", "49AF3D", "EEA02D", "456EFF", "FE85D8", "2D9FA8", "BCC0CC" })]
    [DataRow("Catppuccin Frappe", "C6D0F5", "303446", "F2D5CF", "626880", new[] {
        "51576D", "E78284", "A6D189", "E5C890", "8CAAEE", "F4B8E4", "81C8BE", "A5ADCE",
        "626880", "E67172", "8EC772", "D9BA73", "7B9EF0", "F2A4DB", "5ABFB5", "B5BFE2" })]
    [DataRow("Catppuccin Macchiato", "CAD3F5", "24273A", "F4DBD6", "5B6078", new[] {
        "494D64", "ED8796", "A6DA95", "EED49F", "8AADF4", "F5BDE6", "8BD5CA", "A5ADCB",
        "5B6078", "EC7486", "8CCF7F", "E1C682", "78A1F6", "F2A9DD", "63CBC0", "B8C0E0" })]
    [DataRow("Catppuccin Mocha", "CDD6F4", "1E1E2E", "F5E0DC", "585B70", new[] {
        "45475A", "F38BA8", "A6E3A1", "F9E2AF", "89B4FA", "F5C2E7", "94E2D5", "A6ADC8",
        "585B70", "F37799", "89D88B", "EBD391", "74A8FC", "F2AEDE", "6BD7CA", "BAC2DE" })]
    public void CatppuccinSchemeMatchesOfficialAnsiPalette(string name, string foreground, string background,
        string cursor, string selection, string[] ansi)
    {
        var scheme = BuiltInTerminalSchemes.Light.Concat(BuiltInTerminalSchemes.Dark).Single(s => s.Name == name);
        static string Hex(Rgb color) => $"{color.R:X2}{color.G:X2}{color.B:X2}";

        Assert.AreEqual(foreground, Hex(scheme.Foreground));
        Assert.AreEqual(background, Hex(scheme.Background));
        Assert.AreEqual(cursor, Hex(scheme.Cursor));
        Assert.AreEqual(selection, Hex(scheme.Selection));
        Assert.AreEqual(ansi.Length, scheme.Ansi.Count);
        for (int i = 0; i < ansi.Length; i++)
            Assert.AreEqual(ansi[i], Hex(scheme.Ansi[i]), $"{name}, ANSI slot {i}");
    }

    [TestMethod]
    public void MissingSchemeOrIncompletePaletteDoesNotSilentlyDefault()
    {
        var colors = Colors();
        Assert.ThrowsExactly<FormatException>(() => Read(colors,"Absent"));
        colors["blue"]="#gg0000";
        StringAssert.Contains(Assert.ThrowsExactly<FormatException>(() => Read(colors)).Message,"blue");
        colors.Remove("cursorColor");
        StringAssert.Contains(Assert.ThrowsExactly<FormatException>(() => Read(colors)).Message,"cursorColor");
    }
}
