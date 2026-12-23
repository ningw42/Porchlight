using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class ProgramIconCatalogTests
{
    [TestMethod]
    public void CanonicalIdWinsOverDisplayNameAndSurfaceRole()
    {
        var icon = ProgramIconCatalog.Resolve(new("Cursor", "Pi"), ProgramIconRole.Agent);
        Assert.AreEqual("pi", icon.Key);
        Assert.AreEqual(1, icon.Glyph.Length);
        Assert.IsNull(icon.DarkTint);
        Assert.IsNull(icon.LightTint);
    }

    static JsonDocument ReadAdapterCatalog() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProgramNames.json")));

    [TestMethod]
    public void HerdrCoreProgramsAndAliasesResolveToDedicatedIcons()
    {
        using var table = ReadAdapterCatalog();
        var programs = table.RootElement.GetProperty("programs").EnumerateObject().ToArray();
        var keys = programs.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var glyphs = new HashSet<string>();
        foreach (var entry in programs)
        {
            var icon = ProgramIconCatalog.Resolve(new("Terminal", entry.Name), ProgramIconRole.Terminal);
            Assert.AreEqual(entry.Name.ToLowerInvariant(), icon.Key);
            Assert.IsTrue(glyphs.Add(icon.Glyph), $"Duplicate glyph for {entry.Name}.");
            if (!entry.Value.TryGetProperty("match", out var aliases)) continue;
            foreach (var match in aliases.EnumerateArray())
            {
                string alias = match.GetString()!;
                // A canonical key (notably "agent") outranks another program's CLI alias.
                string expected = keys.Contains(alias) ? alias.ToLowerInvariant() : icon.Key;
                Assert.AreEqual(expected, ProgramIconCatalog.Resolve(new("Tool", alias), ProgramIconRole.Agent).Key, alias);
            }
        }
    }

    [TestMethod]
    [DataRow("not-in-catalog", "program", "agent")]
    [DataRow(null, "shell", "agent")]
    [DataRow("agent", "agent", "agent")]
    public void OnlyUnidentifiedProgramsUseRoleFallbacks(string? id, string terminal, string agent)
    {
        var identity = new ProgramIdentity("Claude Code", id);
        Assert.AreEqual(terminal, ProgramIconCatalog.Resolve(identity, ProgramIconRole.Terminal).Key);
        Assert.AreEqual(agent, ProgramIconCatalog.Resolve(identity, ProgramIconRole.Agent).Key);
    }

    [TestMethod]
    public void MissingProgramIsNotABareShellIdentity()
    {
        Assert.AreEqual("program", ProgramIconCatalog.Resolve(null, ProgramIconRole.Terminal).Key);
        Assert.AreEqual("agent", ProgramIconCatalog.Resolve(null, ProgramIconRole.Agent).Key);
    }

    [TestMethod]
    [DataRow("CLAUDE-CODE", "claude")]
    [DataRow("cursor-Agent", "cursor")]
    [DataRow("Vi", "vim")]
    [DataRow("tig", "lazygit")]
    [DataRow("github-copilot", "copilot")]
    [DataRow("Rscript", "r")]
    public void CliAndAppAliasesReturnTheCanonicalIcon(string alias, string key)
    {
        var icon = ProgramIconCatalog.Resolve(new("Tool", alias), ProgramIconRole.Agent);
        Assert.AreEqual(key, icon.Key);
        Assert.AreEqual(ProgramIconCatalog.Resolve(new("Tool", key), ProgramIconRole.Terminal), icon);
    }

    [TestMethod]
    public void EveryKnownShellExecutableUsesTheShellIcon()
    {
        using var table = ReadAdapterCatalog();
        foreach (var executable in table.RootElement.GetProperty("shells").EnumerateArray())
        {
            string id = executable.GetString()!.ToUpperInvariant();
            Assert.AreEqual("shell", ProgramIconCatalog.Resolve(new("Prompt", id), ProgramIconRole.Terminal).Key, id);
        }
    }

    [TestMethod]
    public void BrandedIconsSupplyDistinctDarkAndLightColors()
    {
        var icon = ProgramIconCatalog.Resolve(new("Terminal", "claude-code"), ProgramIconRole.Terminal);
        Assert.IsNotNull(icon.DarkTint);
        Assert.IsNotNull(icon.LightTint);
        Assert.AreNotEqual(icon.DarkTint, icon.LightTint);
    }

    [TestMethod]
    [DataRow("cursor")]
    [DataRow("opencode")]
    [DataRow("agent")]
    [DataRow("shell")]
    [DataRow("program")]
    public void MonochromeIconsInheritBothForegrounds(string id)
    {
        var icon = ProgramIconCatalog.Resolve(new("Program", id), ProgramIconRole.Terminal);
        Assert.IsNull(icon.DarkTint);
        Assert.IsNull(icon.LightTint);
    }
}
