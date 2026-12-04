using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalAppearanceSessionTests
{
    sealed class RecordingTarget : ITerminalAppearanceTarget
    {
        public List<AppearanceStep> Steps { get; } = [];
        public Func<AppearanceStep, Exception?>? Fault { get; set; }

        public void Apply(AppearanceStep step)
        {
            Steps.Add(step);
            if (Fault?.Invoke(step) is { } ex)
                throw ex;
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
        Assert.IsEmpty(target.Steps);

        session.Revoke();
        Assert.IsFalse(session.Apply(resolved with { IntenseTextStyle = IntenseTextStyle.None }));
        Assert.IsEmpty(target.Steps);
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
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshFont, initial, familyEdit, ResetZoom: false), target.Steps[0]);

        // Font size edits stay in place and reset zoom.
        target.Steps.Clear();
        var sizeEdit = familyEdit with { Font = familyEdit.Font with { Size = 16m } };
        Assert.IsTrue(session.Apply(sizeEdit));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshFont, familyEdit, sizeEdit, ResetZoom: true), target.Steps[0]);

        // Scrollbar-only edit stays in place.
        target.Steps.Clear();
        var scrollbarEdit = sizeEdit with { Scrollbar = ScrollbarVisibility.Hidden };
        Assert.IsTrue(session.Apply(scrollbarEdit));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, sizeEdit, scrollbarEdit), target.Steps[0]);

        // Combined narrow edits emit RefreshFont -> RefreshScrollbar -> SetCursorBlink in deterministic order.
        target.Steps.Clear();
        var combinedNarrow = scrollbarEdit with {
            Font = scrollbarEdit.Font with { Weight = 600 },
            Scrollbar = ScrollbarVisibility.Always,
            Blink = true
        };
        Assert.IsTrue(session.Apply(combinedNarrow));
        Assert.HasCount(3, target.Steps);
        var afterFont = scrollbarEdit with { Font = combinedNarrow.Font };
        var afterScrollbar = afterFont with { Scrollbar = ScrollbarVisibility.Always };
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshFont, scrollbarEdit, afterFont, ResetZoom: false), target.Steps[0]);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, afterFont, afterScrollbar), target.Steps[1]);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.SetCursorBlink, afterScrollbar, combinedNarrow), target.Steps[2]);

        // IntenseTextStyle-only edit escalates to ReloadSettings without spurious SetCursorBlink (even when Blink is explicit).
        target.Steps.Clear();
        var intenseEdit = combinedNarrow with { IntenseTextStyle = IntenseTextStyle.All };
        Assert.IsTrue(session.Apply(intenseEdit));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, combinedNarrow, intenseEdit), target.Steps[0]);

        // Cursor, cell-metric, and glyph-flag edits also escalate to ReloadSettings without spurious SetCursorBlink.
        var current = intenseEdit;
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
            target.Steps.Clear();
            Assert.IsTrue(session.Apply(next));
            Assert.HasCount(1, target.Steps);
            Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, current, next), target.Steps[0]);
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
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, initial, schemeWithNullBlink), target.Steps[0]);

        // 2. IntenseTextStyle + explicit Blink change emits ReloadSettings then SetCursorBlink.
        target.Steps.Clear();
        var intenseAndBlink = schemeWithNullBlink with { IntenseTextStyle = IntenseTextStyle.Bold, Blink = false };
        Assert.IsTrue(session.Apply(intenseAndBlink));
        Assert.HasCount(2, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeWithNullBlink, intenseAndBlink), target.Steps[0]);
        Assert.AreEqual(
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, intenseAndBlink with { Blink = null }, intenseAndBlink),
            target.Steps[1]);

        // 3. Scheme change with unchanged explicit Blink=false re-applies SetCursorBlink.
        target.Steps.Clear();
        var schemeWithExplicitBlink = intenseAndBlink with { Scheme = BuiltInTerminalSchemes.Dark[1] };
        Assert.IsTrue(session.Apply(schemeWithExplicitBlink));
        Assert.HasCount(2, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, intenseAndBlink, schemeWithExplicitBlink), target.Steps[0]);
        Assert.AreEqual(
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, schemeWithExplicitBlink with { Blink = null }, schemeWithExplicitBlink),
            target.Steps[1]);

        // 4. Cursor change with unchanged explicit Blink=false does NOT re-emit SetCursorBlink.
        target.Steps.Clear();
        var cursorOnly = schemeWithExplicitBlink with { Cursor = CursorShape.Bar };
        Assert.IsTrue(session.Apply(cursorOnly));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeWithExplicitBlink, cursorOnly), target.Steps[0]);
    }

    [TestMethod]
    public void ScrollbarOnlyModeCoalescesInitialMountAndNonScrollbarEditsWhileRefreshingScrollbarInPlace()
    {
        var initial = TerminalAppearance.Default with { Blink = false };
        var target = new RecordingTarget();
        var session = new TerminalAppearanceSession(target, initial: null, AppearanceDispatchMode.ScrollbarOnly);

        // Initial mount emits a single ReloadSettings with Previous=null (no separate SetCursorBlink).
        Assert.IsTrue(session.Apply(initial));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, null, initial), target.Steps[0]);

        // Unchanged returns false.
        target.Steps.Clear();
        Assert.IsFalse(session.Apply(initial with { }));
        Assert.IsEmpty(target.Steps);

        // Scrollbar-only update stays in place.
        var scrollbarEdit = initial with { Scrollbar = ScrollbarVisibility.Hidden };
        Assert.IsTrue(session.Apply(scrollbarEdit));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, initial, scrollbarEdit), target.Steps[0]);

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
            target.Steps.Clear();
            Assert.IsTrue(session.Apply(next));
            Assert.HasCount(1, target.Steps);
            Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, current, next), target.Steps[0]);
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

        target.Fault = step => step.Kind == AppearanceStepKind.RefreshScrollbar ? new InvalidOperationException("scrollbar failed") : null;
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(next));
        Assert.HasCount(2, target.Steps);
        Assert.AreEqual(AppearanceStepKind.RefreshFont, target.Steps[0].Kind);
        Assert.AreEqual(AppearanceStepKind.RefreshScrollbar, target.Steps[1].Kind);

        target.Steps.Clear();
        target.Fault = null;
        Assert.IsTrue(session.Apply(next));
        Assert.HasCount(2, target.Steps);
        var afterFont = initial with { Font = next.Font };
        var afterScrollbar = afterFont with { Scrollbar = ScrollbarVisibility.Hidden };
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.RefreshScrollbar, afterFont, afterScrollbar), target.Steps[0]);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.SetCursorBlink, afterScrollbar, next), target.Steps[1]);

        // 2. ReloadSettings succeeds on scheme change with unchanged explicit Blink, SetCursorBlink throws -> retry runs only SetCursorBlink.
        target.Steps.Clear();
        var schemeNext = next with { Scheme = BuiltInTerminalSchemes.Latte };
        target.Fault = step => step.Kind == AppearanceStepKind.SetCursorBlink ? new InvalidOperationException("blink failed") : null;
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(schemeNext));
        Assert.HasCount(2, target.Steps);
        Assert.AreEqual(AppearanceStepKind.ReloadSettings, target.Steps[0].Kind);
        Assert.AreEqual(AppearanceStepKind.SetCursorBlink, target.Steps[1].Kind);

        target.Steps.Clear();
        target.Fault = null;
        Assert.IsTrue(session.Apply(schemeNext));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(
            new AppearanceStep(AppearanceStepKind.SetCursorBlink, schemeNext with { Blink = null }, schemeNext),
            target.Steps[0]);

        // 3. ReloadSettings fails on IntenseTextStyle edit -> retry replays ReloadSettings from exact previous state.
        target.Steps.Clear();
        var intenseNext = schemeNext with { IntenseTextStyle = IntenseTextStyle.None };
        target.Fault = _ => new InvalidOperationException("reload failed");
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Apply(intenseNext));
        Assert.HasCount(1, target.Steps);

        target.Steps.Clear();
        target.Fault = null;
        Assert.IsTrue(session.Apply(intenseNext));
        Assert.HasCount(1, target.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, schemeNext, intenseNext), target.Steps[0]);

        // 4. ScrollbarOnly failure keeps previous snapshot intact for retry (including null initial mount).
        var previewTarget = new RecordingTarget {
            Fault = _ => new InvalidOperationException("preview failed")
        };
        var previewSession = new TerminalAppearanceSession(previewTarget, initial: null, AppearanceDispatchMode.ScrollbarOnly);
        Assert.ThrowsExactly<InvalidOperationException>(() => previewSession.Apply(initial));
        previewTarget.Steps.Clear();
        previewTarget.Fault = null;
        Assert.IsTrue(previewSession.Apply(initial));
        Assert.HasCount(1, previewTarget.Steps);
        Assert.AreEqual(new AppearanceStep(AppearanceStepKind.ReloadSettings, null, initial), previewTarget.Steps[0]);
    }
}
