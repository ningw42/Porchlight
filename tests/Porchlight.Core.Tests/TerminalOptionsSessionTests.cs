using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using System.Reflection;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalOptionsSessionTests
{
    abstract record Call;
    sealed record Reload(TerminalOptions Options) : Call;
    sealed record Blink(bool Enabled) : Call;
    sealed record Display(TerminalDisplay Value) : Call;
    static readonly Display Latte = new(new(new(76, 79, 105), new(239, 241, 245), new(220, 138, 120)));

    sealed class RecordingTarget : ITerminalOptionsTarget, ITerminalOutput
    {
        readonly List<Call> steps = [];
        public Call? FailOn { get; set; }

        public void ReloadSettings(TerminalOptions options) => Record(new Reload(options));
        public void SetCursorBlink(bool enabled) => Record(new Blink(enabled));
        public ITerminalAttachment? Attachment { get; set; }
        public void Write(ReadOnlySpan<byte> bytes) => Assert.Fail("Unexpected terminal output");
        public void UpdateDisplay(TerminalDisplay display)
        {
            Record(new Display(display));
            Attachment?.UpdateDisplay(display);
        }

        void Record(Call step)
        {
            steps.Add(step);
            if (step == FailOn) throw new InvalidOperationException("Renderer unavailable.");
        }

        public void AssertSteps(params Call[] expected)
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
        coord.SetCopyOnSelection(true);

        var resolved = TerminalOptions.Resolve(coord, BuiltInTerminalSchemes.Latte);
        Assert.AreEqual(coord.ResolvedFont, resolved.Font);
        Assert.AreEqual(BuiltInTerminalSchemes.Latte, resolved.Scheme);
        Assert.AreEqual(CursorShape.Bar, resolved.Cursor);
        Assert.IsNull(resolved.Blink);
        Assert.IsTrue(resolved.BlinkEnabled);
        Assert.AreEqual(ScrollbarVisibility.Hidden, resolved.Scrollbar);
        Assert.AreEqual(IntenseTextStyle.All, resolved.IntenseTextStyle);
        Assert.IsTrue(resolved.CopyOnSelection);
        Assert.IsFalse(resolved.AllowOsc52ClipboardWrite);

        var defaults = TerminalOptions.Default;
        Assert.AreEqual(IntenseTextStyle.Bright, defaults.IntenseTextStyle);
        Assert.IsFalse(defaults.CopyOnSelection);
        Assert.IsFalse(defaults.AllowOsc52ClipboardWrite);
        Assert.AreEqual(ScrollbarVisibility.Visible, defaults.Scrollbar);
        Assert.AreEqual(CursorShape.Vintage, defaults.Cursor);
        Assert.IsNull(defaults.Blink);
        Assert.IsTrue(defaults.BlinkEnabled);
        Assert.IsFalse((defaults with { Blink = false }).BlinkEnabled);

        coord.SetAllowOsc52ClipboardWrite(true);
        var optedIn = TerminalOptions.Resolve(coord, BuiltInTerminalSchemes.Latte);
        Assert.IsTrue(optedIn.AllowOsc52ClipboardWrite);

        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, optedIn);
        Assert.IsFalse(session.Apply(optedIn with { }));
        Assert.IsTrue(coord.SetBackdrop(WindowBackdrop.None));
        Assert.IsFalse(session.Apply(TerminalOptions.Resolve(coord, BuiltInTerminalSchemes.Latte)));
        target.AssertSteps();
    }

    [TestMethod]
    public async Task SystemThemeResolvesTheSameColorsForLaunchAndLiveViews()
    {
        var coordinator = new SettingsCoordinator(await SettingsStore.OpenAsync(null), LaunchAppearanceOverrides.None);
        var mux = new FakeMultiplexer(MultiplexerSnapshot.Connecting(0));
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, TerminalOptions.Default);
        var mocha = new TerminalDisplay(new(205, 214, 244), new(30, 30, 46), new(245, 224, 220));
        var initial = TerminalOptions.Default.Scheme.ToDisplay();
        mux.SetLaunchDisplay(initial);
        MachineId machine = new("alder");
        TerminalSessionId id = new("river");
        mux.Publish(mux.CurrentSnapshot.Next(default, [new(machine, "Home", true, MachineState.Connected, "", null, [])],
            [new(id, machine, "Shell")], [new(id, machine)], []));
        await using var attachment = mux.Attach(id, new(24, 80), target, initial);
        target.Attachment = attachment;
        Assert.AreEqual(mocha, mux.Displays[id]);
        foreach (bool light in new[] { true, false })
        {
            var options = TerminalOptions.Resolve(coordinator, coordinator.ResolveScheme(light));
            mux.SetLaunchDisplay(options.Scheme.ToDisplay());
            Assert.AreEqual(light ? Latte.Value : mocha, mux.LaunchDisplay);
            Assert.IsTrue(session.Apply(options));
            target.AssertSteps(new Reload(options), light ? Latte : new Display(mocha));
            Assert.AreEqual(mux.LaunchDisplay, mux.Displays[id]);
        }
        Assert.AreEqual(mocha with { Cell = new(9, 21) }, TerminalOptions.Default.Scheme.ToDisplay(new(9, 21)));
    }

    [TestMethod]
    public void EachLiveControlEditReloadsOnce()
    {
        var current = TerminalOptions.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, current);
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
            s => s with { CopyOnSelection = true },
            s => s with { CopyOnSelection = false },
            s => s with { AllowOsc52ClipboardWrite = true },
            s => s with { AllowOsc52ClipboardWrite = false },
            s => s with { Scrollbar = ScrollbarVisibility.Visible, Font = s.Font with { Size = 18m } }
        ];
        foreach (var edit in edits)
        {
            current = edit(current);
            Assert.IsTrue(session.Apply(current));
            target.AssertSteps(new Reload(current));
        }

        var selection = current with { Scheme = current.Scheme with { Selection = new(1, 2, 3) } };
        Assert.IsTrue(session.Apply(selection));
        target.AssertSteps(new Reload(selection), new Blink(false));

        var scheme = current with { Scheme = BuiltInTerminalSchemes.Latte };
        Assert.IsTrue(session.Apply(scheme));
        target.AssertSteps(new Reload(scheme), Latte, new Blink(false));
    }

    [TestMethod]
    public void BlinkOnlyEditsNeverReloadAndAnUnspecifiedPreferenceDoesNotSetBlink()
    {
        var initial = TerminalOptions.Default;
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, initial);

        Assert.IsTrue(session.Apply(initial with { Blink = false }));
        target.AssertSteps(new Blink(false));
        Assert.IsTrue(session.Apply(initial with { Blink = true }));
        target.AssertSteps(new Blink(true));
        Assert.IsFalse(session.Apply(initial));
        target.AssertSteps();

        var scheme = initial with { Scheme = BuiltInTerminalSchemes.Latte };
        Assert.IsTrue(session.Apply(scheme));
        target.AssertSteps(new Reload(scheme), Latte);
    }

    [TestMethod]
    public void EveryOptionHasAnExplicitPreviewComparisonCase()
    {
        var original = TerminalOptions.Default;
        (string Property, TerminalOptions Edited, bool SamePreview)[] cases = [
            (nameof(original.Font), original with { Font = original.Font with { Size = 24m } }, false),
            (nameof(original.Scheme), original with { Scheme = BuiltInTerminalSchemes.Latte }, false),
            (nameof(original.Cursor), original with { Cursor = CursorShape.Bar }, false),
            (nameof(original.Scrollbar), original with { Scrollbar = ScrollbarVisibility.Hidden }, false),
            (nameof(original.IntenseTextStyle), original with { IntenseTextStyle = IntenseTextStyle.All }, false),
            (nameof(original.CopyOnSelection), original with { CopyOnSelection = true }, true),
            (nameof(original.AllowOsc52ClipboardWrite), original with { AllowOsc52ClipboardWrite = true }, true),
            // Blink is a preference; the specimen renders only the derived BlinkEnabled.
            (nameof(original.Blink), original with { Blink = true }, true),
            (nameof(original.BlinkEnabled), original with { Blink = false }, false)
        ];
        var properties = typeof(TerminalOptions).GetProperties(BindingFlags.Instance | BindingFlags.Public);
        CollectionAssert.AreEquivalent(properties.Select(p => p.Name).ToArray(), cases.Select(c => c.Property).ToArray(),
            "Classify every public instance option by what the preview renders.");
        foreach (var (property, edited, samePreview) in cases)
            Assert.AreEqual(samePreview, original.RendersSamePreviewAs(edited), property);
    }

    [TestMethod]
    public void PreviewComparesEffectiveBlinkAndRejectsANullSnapshot()
    {
        var initial = TerminalOptions.Default;
        var blinking = initial with { Blink = true };
        var steady = initial with { Blink = false };
        Assert.IsTrue(blinking.RendersSamePreviewAs(initial));
        Assert.IsFalse(steady.RendersSamePreviewAs(initial));
        Assert.IsFalse(blinking.RendersSamePreviewAs(steady));
        Assert.IsTrue(steady.RendersSamePreviewAs(steady with { }));
        Assert.ThrowsExactly<ArgumentNullException>(() => initial.RendersSamePreviewAs(null!));
    }

    [TestMethod]
    public void PreviewComparesPaletteColorsButNotSchemeIdentity()
    {
        var original = TerminalOptions.Default;
        var scheme = original.Scheme;
        var alias = scheme with { Name = "Alias", Ansi = scheme.Ansi.ToArray() };
        Assert.IsTrue(original.RendersSamePreviewAs(original with { Scheme = alias }));

        var color = new Rgb(1, 2, 3);
        var ansi = scheme.Ansi.ToArray();
        ansi[0] = color;
        TerminalScheme[] recolored = [scheme with { Foreground = color }, scheme with { Background = color },
            scheme with { Cursor = color }, scheme with { Selection = color }, scheme with { Ansi = ansi }];
        foreach (var changed in recolored)
            Assert.IsFalse(original.RendersSamePreviewAs(original with { Scheme = changed }));
    }

    [TestMethod]
    public void LiveSessionRequiresTheMountedSnapshot()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new TerminalOptionsSession(new RecordingTarget(), null!));
    }

    [TestMethod]
    public void FailedControlEditRetriesTheEntireSnapshot()
    {
        var initial = TerminalOptions.Default with { Blink = true };
        var target = new RecordingTarget();
        var session = new TerminalOptionsSession(target, initial);

        var next = initial with { Scheme = BuiltInTerminalSchemes.Latte, Blink = false };
        target.FailOn = new Reload(next);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        target.AssertSteps(new Reload(next));
        target.FailOn = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(new Reload(next), Latte, new Blink(false));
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
        var blink = new Blink(next.BlinkEnabled);
        var target = new RecordingTarget { FailOn = blink };
        var session = new TerminalOptionsSession(target, initial);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        if (changeScheme) target.AssertSteps(new Reload(next), Latte, blink);
        else target.AssertSteps(new Reload(next), blink);

        target.FailOn = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(blink);
        Assert.IsFalse(session.Apply(next));
        target.AssertSteps();
    }
}
