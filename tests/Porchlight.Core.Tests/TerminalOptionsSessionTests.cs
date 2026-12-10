using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalOptionsSessionTests
{
    static TerminalOptionsStep Reload(TerminalOptions options) => new(TerminalOptionsStepKind.ReloadSettings, options);
    static TerminalOptionsStep Blink(TerminalOptions options) => new(TerminalOptionsStepKind.SetCursorBlink, options);

    sealed class RecordingTarget : ITerminalOptionsTarget
    {
        readonly List<TerminalOptionsStep> steps = [];
        public TerminalOptionsStep? FailOn { get; set; }

        public void Apply(TerminalOptionsStep step)
        {
            steps.Add(step);
            if (step == FailOn) throw new InvalidOperationException("Renderer unavailable.");
        }

        public void AssertSteps(params TerminalOptionsStep[] expected)
        {
            CollectionAssert.AreEqual(expected, steps);
            steps.Clear();
        }
    }

    [TestMethod]
    public async Task ResolvesSnapshotFromCoordinatorAndSkipsUnchangedTerminalSettings()
    {
        var store = await SettingsStore.OpenAsync(null);
        var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        coord.SetIntenseTextStyle(IntenseTextStyle.All);
        coord.SetScrollbarVisibility(ScrollbarVisibility.Hidden);
        coord.SetCursorShape(CursorShape.Bar);

        var resolved = TerminalOptions.Resolve(coord, BuiltInTerminalSchemes.Latte);
        Assert.AreEqual(coord.ResolvedFont, resolved.Font);
        Assert.AreEqual(BuiltInTerminalSchemes.Latte, resolved.Scheme);
        Assert.AreEqual(CursorShape.Bar, resolved.Cursor);
        Assert.IsNull(resolved.Blink);
        Assert.IsTrue(resolved.BlinkEnabled);
        Assert.AreEqual(ScrollbarVisibility.Hidden, resolved.Scrollbar);
        Assert.AreEqual(IntenseTextStyle.All, resolved.IntenseTextStyle);

        var defaults = TerminalOptions.Default;
        Assert.AreEqual(IntenseTextStyle.Bright, defaults.IntenseTextStyle);
        Assert.AreEqual(ScrollbarVisibility.Visible, defaults.Scrollbar);
        Assert.AreEqual(CursorShape.Vintage, defaults.Cursor);
        Assert.IsNull(defaults.Blink);
        Assert.IsTrue(defaults.BlinkEnabled);
        Assert.IsFalse((defaults with { Blink = false }).BlinkEnabled);

        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, TerminalOptionsDispatchMode.Live, resolved);

        Assert.IsFalse(session.Apply(resolved with { }));
        Assert.IsTrue(coord.SetBackdrop(WindowBackdrop.None));
        Assert.IsFalse(session.Apply(TerminalOptions.Resolve(coord, BuiltInTerminalSchemes.Latte)));
        target.AssertSteps();
    }

    [TestMethod]
    [DataRow(TerminalOptionsDispatchMode.Live)]
    [DataRow(TerminalOptionsDispatchMode.Preview)]
    public void EachVisualControlEditReloadsOnce(TerminalOptionsDispatchMode mode)
    {
        var current = TerminalOptions.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, mode, mode == TerminalOptionsDispatchMode.Live ? current : null);
        if (mode == TerminalOptionsDispatchMode.Preview)
        {
            Assert.IsTrue(session.Apply(current));
            target.AssertSteps(Reload(current));
        }
        Func<TerminalOptions, TerminalOptions>[] edits = [
            s => s with { Font = s.Font with { Families = ["Consolas"] } },
            s => s with { Font = s.Font with { Size = 16.5m } },
            s => s with { Font = s.Font with { Features = new() { ["calt"] = 0 } } },
            s => s with { Font = s.Font with { Axes = new() { ["wght"] = 650 } } },
            s => s with { Font = s.Font with { Weight = 600 } },
            s => s with { Font = s.Font with { CellHeight = "1.2" } },
            s => s with { Font = s.Font with { CellWidth = "0.9" } },
            s => s with { Font = s.Font with { BuiltinGlyphs = false } },
            s => s with { Font = s.Font with { ColorGlyphs = false } },
            s => s with { Cursor = CursorShape.Underscore },
            s => s with { IntenseTextStyle = IntenseTextStyle.All },
            s => s with { Scrollbar = ScrollbarVisibility.Hidden },
            s => s with { Scrollbar = ScrollbarVisibility.Always },
            s => s with { Scrollbar = ScrollbarVisibility.Visible, Font = s.Font with { Size = 18m } }
        ];
        foreach (var edit in edits)
        {
            current = edit(current);
            Assert.IsTrue(session.Apply(current));
            target.AssertSteps(Reload(current));
        }

        var scheme = current with { Scheme = BuiltInTerminalSchemes.Latte };
        Assert.IsTrue(session.Apply(scheme));
        if (mode == TerminalOptionsDispatchMode.Live) target.AssertSteps(Reload(scheme), Blink(scheme));
        else target.AssertSteps(Reload(scheme));
    }

    [TestMethod]
    public void BlinkOnlyEditsNeverReloadAndAnUnspecifiedPreferenceDoesNotSetBlink()
    {
        var initial = TerminalOptions.Default;
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, TerminalOptionsDispatchMode.Live, initial);

        Assert.IsTrue(session.Apply(initial with { Blink = false }));
        target.AssertSteps(Blink(initial with { Blink = false }));
        Assert.IsTrue(session.Apply(initial with { Blink = true }));
        target.AssertSteps(Blink(initial with { Blink = true }));
        Assert.IsFalse(session.Apply(initial));
        target.AssertSteps();

        var scheme = initial with { Scheme = BuiltInTerminalSchemes.Latte };
        Assert.IsTrue(session.Apply(scheme));
        target.AssertSteps(Reload(scheme));
    }

    [TestMethod]
    public void PreviewMountsOnceAndReloadsOnlyWhenTheRenderedBlinkChanges()
    {
        var initial = TerminalOptions.Default;
        var target = new RecordingTarget();
        var preview = new TerminalOptionsSession(target, TerminalOptionsDispatchMode.Preview);

        Assert.IsTrue(preview.Apply(initial));
        target.AssertSteps(Reload(initial));
        Assert.IsFalse(preview.Apply(initial));
        // Unspecified and explicit on differ for a live program, but paint the same specimen.
        Assert.IsFalse(preview.Apply(initial with { Blink = true }));
        target.AssertSteps();

        var steady = initial with { Blink = false };
        Assert.IsTrue(preview.Apply(steady));
        target.AssertSteps(Reload(steady));
        Assert.IsTrue(preview.Apply(initial));
        target.AssertSteps(Reload(initial));
    }

    [TestMethod]
    public void PreviewReloadsForPaletteColorsButNotSchemeIdentity()
    {
        var initial = TerminalOptions.Default;
        var target = new RecordingTarget();
        var preview = new TerminalOptionsSession(target, TerminalOptionsDispatchMode.Preview);
        preview.Apply(initial);
        target.AssertSteps(Reload(initial));

        var alias = initial with { Scheme = initial.Scheme with { Name = "Alias", Ansi = initial.Scheme.Ansi.ToArray() } };
        Assert.IsFalse(preview.Apply(alias));
        target.AssertSteps();

        var changed = alias.Scheme.Ansi.ToArray();
        changed[0] = new Rgb(1, 2, 3);
        var recolored = alias with { Scheme = alias.Scheme with { Ansi = changed } };
        Assert.IsTrue(preview.Apply(recolored));
        target.AssertSteps(Reload(recolored));
    }

    [TestMethod]
    public void LiveSessionRequiresTheMountedSnapshot()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new TerminalOptionsSession(new RecordingTarget(), TerminalOptionsDispatchMode.Live));
    }

    [TestMethod]
    public void FailedControlEditRetriesTheEntireSnapshot()
    {
        var initial = TerminalOptions.Default with { Blink = true };
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, TerminalOptionsDispatchMode.Live, initial);

        var next = initial with { Scrollbar = ScrollbarVisibility.Hidden, Blink = false };
        target.FailOn = Reload(next);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        target.AssertSteps(Reload(next));
        target.FailOn = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(Reload(next), Blink(next));
        Assert.IsFalse(session.Apply(next));
        target.AssertSteps();
    }

    [TestMethod]
    [DataRow(false)] // A control edit combined with an explicit blink change.
    [DataRow(true)]  // A scheme change must reapply even the same explicit preference.
    public void FailedBlinkAfterSuccessfulReloadRetriesOnlyBlink(bool changeScheme)
    {
        var initial = TerminalOptions.Default with { Blink = true };
        var next = changeScheme
            ? initial with { Scheme = BuiltInTerminalSchemes.Latte }
            : initial with { Font = initial.Font with { Size = 18m }, Blink = false };
        var blink = Blink(next);
        var target = new RecordingTarget { FailOn = blink };
        var session = new TerminalOptionsSession(target, TerminalOptionsDispatchMode.Live, initial);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        target.AssertSteps(Reload(next), blink);

        target.FailOn = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(blink);
        Assert.IsFalse(session.Apply(next));
        target.AssertSteps();
    }
}
