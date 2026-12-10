using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalAppearanceSessionTests
{
    abstract record Step;
    sealed record Reload(TerminalAppearance Appearance) : Step;
    sealed record Blink(bool Enabled) : Step;

    sealed class RecordingTarget : ITerminalAppearanceTarget
    {
        readonly List<Step> steps = [];
        public Step? FailOn { get; set; }

        public void ReloadSettings(TerminalAppearance appearance) => Record(new Reload(appearance));
        public void SetCursorBlink(bool enabled) => Record(new Blink(enabled));

        void Record(Step step)
        {
            steps.Add(step);
            if (step == FailOn) throw new InvalidOperationException("Renderer unavailable.");
        }

        public void AssertSteps(params Step[] expected)
        {
            CollectionAssert.AreEqual(expected, steps);
            steps.Clear();
        }
    }

    [TestMethod]
    public async Task ResolvesSnapshotFromCoordinatorSkipsUnchangedAndStopsAfterRevoke()
    {
        var store = await SettingsStore.OpenAsync(null);
        var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        coord.SetIntenseTextStyle(IntenseTextStyle.All);
        coord.SetScrollbarVisibility(ScrollbarVisibility.Hidden);
        coord.SetCursorShape(CursorShape.Bar);

        var resolved = TerminalAppearance.Resolve(coord, BuiltInTerminalSchemes.Latte);
        Assert.AreEqual(coord.ResolvedFont, resolved.Font);
        Assert.AreEqual(BuiltInTerminalSchemes.Latte, resolved.Scheme);
        Assert.AreEqual(CursorShape.Bar, resolved.Cursor);
        Assert.IsNull(resolved.Blink);
        Assert.IsTrue(resolved.BlinkEnabled);
        Assert.AreEqual(ScrollbarVisibility.Hidden, resolved.Scrollbar);
        Assert.AreEqual(IntenseTextStyle.All, resolved.IntenseTextStyle);

        var defaults = TerminalAppearance.Default;
        Assert.AreEqual(IntenseTextStyle.Bright, defaults.IntenseTextStyle);
        Assert.AreEqual(ScrollbarVisibility.Visible, defaults.Scrollbar);
        Assert.AreEqual(CursorShape.Vintage, defaults.Cursor);
        Assert.IsNull(defaults.Blink);
        Assert.IsTrue(defaults.BlinkEnabled);
        Assert.IsFalse((defaults with { Blink = false }).BlinkEnabled);

        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, resolved);

        Assert.IsFalse(session.Apply(resolved with { }));
        Assert.IsTrue(coord.SetBackdrop(WindowBackdrop.None));
        Assert.IsFalse(session.Apply(TerminalAppearance.Resolve(coord, BuiltInTerminalSchemes.Latte)));
        target.AssertSteps();

        session.Revoke();
        Assert.IsFalse(session.Apply(resolved with { IntenseTextStyle = IntenseTextStyle.None }));
        target.AssertSteps();
    }

    [TestMethod]
    public void ControlEditsEachReloadOnceWithoutReapplyingUnchangedBlink()
    {
        var current = TerminalAppearance.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, current);
        Func<TerminalAppearance, TerminalAppearance>[] edits = [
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
            target.AssertSteps(new Reload(current));
        }
    }

    [TestMethod]
    public void BlinkOnlyEditsNeverReloadAndAnUnspecifiedPreferenceDoesNotSetBlink()
    {
        var initial = TerminalAppearance.Default;
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, initial);

        Assert.IsTrue(session.Apply(initial with { Blink = false }));
        target.AssertSteps(new Blink(false));
        Assert.IsTrue(session.Apply(initial with { Blink = true }));
        target.AssertSteps(new Blink(true));
        Assert.IsFalse(session.Apply(initial));
        target.AssertSteps();

        var scheme = initial with { Scheme = BuiltInTerminalSchemes.Latte };
        Assert.IsTrue(session.Apply(scheme));
        target.AssertSteps(new Reload(scheme));
    }

    [TestMethod]
    public void FailedMountAndFailedControlEditRetryTheEntireSnapshot()
    {
        var initial = TerminalAppearance.Default with { Blink = true };
        var target = new RecordingTarget { FailOn = new Reload(initial) };
        var session = new TerminalAppearanceSession(target, initial: null);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(initial));
        target.AssertSteps(new Reload(initial));
        target.FailOn = null;
        Assert.IsTrue(session.Apply(initial));
        target.AssertSteps(new Reload(initial));

        var next = initial with { Scrollbar = ScrollbarVisibility.Hidden, Blink = false };
        target.FailOn = new Reload(next);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        target.AssertSteps(new Reload(next));
        target.FailOn = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(new Reload(next), new Blink(false));
        Assert.IsFalse(session.Apply(next));
        target.AssertSteps();
    }

    [TestMethod]
    [DataRow(false)] // A control edit combined with an explicit blink change.
    [DataRow(true)]  // A scheme change must reapply even the same explicit preference.
    public void FailedBlinkAfterSuccessfulReloadRetriesOnlyBlink(bool changeScheme)
    {
        var initial = TerminalAppearance.Default with { Blink = true };
        var next = changeScheme
            ? initial with { Scheme = BuiltInTerminalSchemes.Latte }
            : initial with { Font = initial.Font with { Size = 18m }, Blink = false };
        var blink = new Blink(next.BlinkEnabled);
        var target = new RecordingTarget { FailOn = blink };
        var session = new TerminalAppearanceSession(target, initial);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        target.AssertSteps(new Reload(next), blink);

        target.FailOn = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(blink);
        Assert.IsFalse(session.Apply(next));
        target.AssertSteps();
    }
}
