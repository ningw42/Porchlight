using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalAppearanceSessionTests
{
    sealed class RecordingTarget : ITerminalAppearanceTarget
    {
        readonly List<AppearanceStep> steps = [];
        public Func<AppearanceStep, Exception?>? Fault { get; set; }

        public void Apply(AppearanceStep step)
        {
            steps.Add(step);
            if (Fault?.Invoke(step) is { } ex)
                throw ex;
        }

        public void AssertSteps(params AppearanceStep[] expected)
        {
            var actual = steps.ToArray();
            steps.Clear();
            CollectionAssert.AreEqual(expected, actual);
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
        var session = new TerminalAppearanceSession(target, resolved, AppearanceDispatchMode.Incremental);

        Assert.IsFalse(session.Apply(resolved with { }));
        target.AssertSteps();

        session.Revoke();
        Assert.IsFalse(session.Apply(resolved with { IntenseTextStyle = IntenseTextStyle.None }));
        target.AssertSteps();
    }

    [TestMethod]
    public void IncrementalModeDispatchesNarrowUpdatesInOrderAndEscalatesNonCarvedOutFields()
    {
        var initial = TerminalAppearance.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, initial, AppearanceDispatchMode.Incremental);

        // Font family/feature edits stay in place without resetting zoom.
        var familyEdit = initial with { Font = initial.Font with { Families = ["Consolas"] } };
        Assert.IsTrue(session.Apply(familyEdit));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshFont, initial, familyEdit, ResetZoom: false));

        // Font size edits stay in place and reset zoom.
        var sizeEdit = familyEdit with { Font = familyEdit.Font with { Size = 16m } };
        Assert.IsTrue(session.Apply(sizeEdit));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshFont, familyEdit, sizeEdit, ResetZoom: true));

        // Scrollbar-only edit stays in place.
        var scrollbarEdit = sizeEdit with { Scrollbar = ScrollbarVisibility.Hidden };
        Assert.IsTrue(session.Apply(scrollbarEdit));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, sizeEdit, scrollbarEdit));

        // Combined narrow edits emit RefreshFont -> RefreshScrollbar -> SetCursorBlink in deterministic order.
        var combinedNarrow = scrollbarEdit with {
            Font = scrollbarEdit.Font with { Weight = 600 },
            Scrollbar = ScrollbarVisibility.Always,
            Blink = true
        };
        Assert.IsTrue(session.Apply(combinedNarrow));
        var afterFont = scrollbarEdit with { Font = combinedNarrow.Font };
        var afterScrollbar = afterFont with { Scrollbar = ScrollbarVisibility.Always };
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.RefreshFont, scrollbarEdit, afterFont, ResetZoom: false),
            new AppearanceStep(AppearanceStepKind.RefreshScrollbar, afterFont, afterScrollbar),
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, afterScrollbar, combinedNarrow));

        // IntenseTextStyle-only edit escalates to ReloadSettings without spurious SetCursorBlink (even when Blink is explicit).
        var intenseEdit = combinedNarrow with { IntenseTextStyle = IntenseTextStyle.All };
        Assert.IsTrue(session.Apply(intenseEdit));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, combinedNarrow, intenseEdit));

        // Story 19: after an intense-text-style edit, pure feature/family and scrollbar edits keep preserving zoom (ResetZoom=false / RefreshScrollbar),
        // while a font-size edit explicitly resets zoom (ResetZoom=true).
        var featureAfterIntense = intenseEdit with {
            Font = intenseEdit.Font with { Features = new(StringComparer.Ordinal) { ["calt"] = 0 } }
        };
        Assert.IsTrue(session.Apply(featureAfterIntense));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshFont, intenseEdit, featureAfterIntense, ResetZoom: false));

        var familyAfterIntense = featureAfterIntense with {
            Font = featureAfterIntense.Font with { Families = ["Cascadia Code"] }
        };
        Assert.IsTrue(session.Apply(familyAfterIntense));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshFont, featureAfterIntense, familyAfterIntense, ResetZoom: false));

        var scrollbarAfterIntense = familyAfterIntense with { Scrollbar = ScrollbarVisibility.Hidden };
        Assert.IsTrue(session.Apply(scrollbarAfterIntense));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, familyAfterIntense, scrollbarAfterIntense));

        var sizeAfterIntense = scrollbarAfterIntense with { Font = scrollbarAfterIntense.Font with { Size = 18m } };
        Assert.IsTrue(session.Apply(sizeAfterIntense));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshFont, scrollbarAfterIntense, sizeAfterIntense, ResetZoom: true));

        // Cursor, cell-metric, and glyph-flag edits also escalate to ReloadSettings without spurious SetCursorBlink.
        var current = sizeAfterIntense;
        Func<TerminalAppearance, TerminalAppearance>[] escalations = [
            s => s with { Cursor = CursorShape.Underscore },
            s => s with { Font = s.Font with { CellHeight = "1.2" } },
            s => s with { Font = s.Font with { CellWidth = "0.9" } },
            s => s with { Font = s.Font with { BuiltinGlyphs = false } },
            s => s with { Font = s.Font with { ColorGlyphs = false } }
        ];
        foreach (var mutate in escalations)
        {
            var next = mutate(current);
            Assert.IsTrue(session.Apply(next));
            target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, current, next));
            current = next;
        }
    }

    [TestMethod]
    public void IncrementalReloadEmitsCursorBlinkOnlyWhenExplicitBlinkAndSchemeOrBlinkChanged()
    {
        // 1. Scheme change with null Blink leaves blink untouched.
        var initial = TerminalAppearance.Default;
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, initial, AppearanceDispatchMode.Incremental);

        var schemeWithNullBlink = initial with { Scheme = BuiltInTerminalSchemes.Latte };
        Assert.IsTrue(session.Apply(schemeWithNullBlink));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, initial, schemeWithNullBlink));

        // 2. IntenseTextStyle + explicit Blink change emits ReloadSettings then SetCursorBlink.
        var intenseAndBlink = schemeWithNullBlink with { IntenseTextStyle = IntenseTextStyle.Bold, Blink = false };
        Assert.IsTrue(session.Apply(intenseAndBlink));
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeWithNullBlink, intenseAndBlink),
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, intenseAndBlink with { Blink = null }, intenseAndBlink));

        // 3. Scheme change with unchanged explicit Blink=false re-applies SetCursorBlink.
        var schemeWithExplicitBlink = intenseAndBlink with { Scheme = BuiltInTerminalSchemes.Dark[1] };
        Assert.IsTrue(session.Apply(schemeWithExplicitBlink));
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.ReloadSettings, intenseAndBlink, schemeWithExplicitBlink),
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, schemeWithExplicitBlink with { Blink = null }, schemeWithExplicitBlink));

        // 4. Cursor change with unchanged explicit Blink=false does NOT re-emit SetCursorBlink.
        var cursorOnly = schemeWithExplicitBlink with { Cursor = CursorShape.Bar };
        Assert.IsTrue(session.Apply(cursorOnly));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeWithExplicitBlink, cursorOnly));
    }

    [TestMethod]
    public void ScrollbarOnlyModeCoalescesInitialMountAndNonScrollbarEditsWhileRefreshingScrollbarInPlace()
    {
        var initial = TerminalAppearance.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, initial: null, AppearanceDispatchMode.ScrollbarOnly);

        // Initial mount emits a single ReloadSettings with Previous=null (no separate SetCursorBlink).
        Assert.IsTrue(session.Apply(initial));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, null, initial));

        // Unchanged returns false.
        Assert.IsFalse(session.Apply(initial with { }));
        target.AssertSteps();

        // Scrollbar-only update stays in place.
        var scrollbarEdit = initial with { Scrollbar = ScrollbarVisibility.Hidden };
        Assert.IsTrue(session.Apply(scrollbarEdit));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, initial, scrollbarEdit));

        // Font, Blink, IntenseTextStyle, and combined non-scrollbar + scrollbar changes coalesce into one ReloadSettings.
        var current = scrollbarEdit;
        Func<TerminalAppearance, TerminalAppearance>[] reloads = [
            s => s with { Font = s.Font with { Size = 18m } },
            s => s with { Blink = true },
            s => s with { IntenseTextStyle = IntenseTextStyle.None },
            s => s with { IntenseTextStyle = IntenseTextStyle.All, Scrollbar = ScrollbarVisibility.Always },
            s => s with { Scheme = BuiltInTerminalSchemes.Latte, Cursor = CursorShape.FilledBox, Font = s.Font with { Families = ["Consolas"] } }
        ];
        foreach (var mutate in reloads)
        {
            var next = mutate(current);
            Assert.IsTrue(session.Apply(next));
            target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, current, next));
            current = next;
        }
    }

    [TestMethod]
    public void PartialMultiStepFailurePreservesCommittedStepsForRetry()
    {
        // 1. RefreshFont succeeds, RefreshScrollbar throws -> retry skips RefreshFont and runs remaining steps.
        var initial = TerminalAppearance.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, initial, AppearanceDispatchMode.Incremental);
        var next = initial with {
            Font = initial.Font with { Size = 18m },
            Scrollbar = ScrollbarVisibility.Hidden,
            Blink = true
        };
        var afterFont = initial with { Font = next.Font };
        var afterScrollbar = afterFont with { Scrollbar = ScrollbarVisibility.Hidden };

        target.Fault = step => step.Kind == AppearanceStepKind.RefreshScrollbar ? new InvalidOperationException("scrollbar failed") : null;
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.RefreshFont, initial, afterFont, ResetZoom: true),
            new AppearanceStep(AppearanceStepKind.RefreshScrollbar, afterFont, afterScrollbar));

        target.Fault = null;
        Assert.IsTrue(session.Apply(next));
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.RefreshScrollbar, afterFont, afterScrollbar),
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, afterScrollbar, next));

        // 2. ReloadSettings succeeds on scheme change with unchanged explicit Blink, SetCursorBlink throws -> retry runs only SetCursorBlink.
        var schemeNext = next with { Scheme = BuiltInTerminalSchemes.Latte };
        target.Fault = step => step.Kind == AppearanceStepKind.SetCursorBlink ? new InvalidOperationException("blink failed") : null;
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(schemeNext));
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.ReloadSettings, next, schemeNext),
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, schemeNext with { Blink = null }, schemeNext));

        target.Fault = null;
        Assert.IsTrue(session.Apply(schemeNext));
        target.AssertSteps(
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, schemeNext with { Blink = null }, schemeNext));

        // 3. ReloadSettings fails on IntenseTextStyle edit -> retry replays ReloadSettings from exact previous state.
        var intenseNext = schemeNext with { IntenseTextStyle = IntenseTextStyle.None };
        target.Fault = _ => new InvalidOperationException("reload failed");
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(intenseNext));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeNext, intenseNext));

        target.Fault = null;
        Assert.IsTrue(session.Apply(intenseNext));
        target.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeNext, intenseNext));

        // 4. ScrollbarOnly failure keeps previous snapshot intact for retry (including null initial mount).
        var previewTarget = new RecordingTarget {
            Fault = _ => new InvalidOperationException("preview failed")
        };
        var previewSession = new TerminalAppearanceSession(previewTarget, initial: null, AppearanceDispatchMode.ScrollbarOnly);
        Assert.ThrowsExactly<InvalidOperationException>(() => previewSession.Apply(initial));
        previewTarget.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, null, initial));

        previewTarget.Fault = null;
        Assert.IsTrue(previewSession.Apply(initial));
        previewTarget.AssertSteps(new AppearanceStep(AppearanceStepKind.ReloadSettings, null, initial));
    }
}
