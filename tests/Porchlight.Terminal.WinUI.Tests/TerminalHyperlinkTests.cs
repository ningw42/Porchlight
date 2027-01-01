using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;
using static Porchlight.Terminal.WinUI.NativeMethods.PointerButtons;

namespace Porchlight.Terminal.WinUI.Tests;

public partial class TerminalPointerTests
{
    private static readonly PointerSample Link = new(1, new(2, 8), Left, KeyModifiers.Ctrl);
    private static readonly byte[] LinkA = "\x1b[H\x1b]8;;https://a.test/\aLabel\x1b]8;;\a"u8.ToArray();
    private static readonly byte[] LinkB = "\x1b[H\x1b]8;;https://b.test/\aLabel\x1b]8;;\a"u8.ToArray();

    private bool BeginLink(SurfaceController view, PointerSample? press = null) =>
        view.PointerPressed(press ?? Link, () => Assert.Fail("Link must not take focus"), () => Capture(view));

    private static bool ReleaseLink(SurfaceController view, PointerSample? press = null) =>
        view.PointerUpdated((press ?? Link) with { Buttons = None, LeftReleased = true }, isRelease: true);

    [TestMethod]
    public void LinkRequiresAgreementWithTheCommittedFrameNotJustASuccessfulDraw()
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        var requests = new List<string>();
        view.HyperlinkRequested += (_, e) => { Assert.IsFalse(captured); requests.Add(e.Uri); };
        source.Write(LinkA);
        Draw();
        var frameA = view.PresentedState;
        source.Write(LinkB);
        void Stale()
        {
            Assert.AreEqual(frameA, view.PresentedState);
            Assert.IsTrue(BeginLink(view));
            Assert.IsFalse(captured);
            Assert.IsFalse(ReleaseLink(view));
            Assert.IsFalse(view.State.HasSelection);
        }
        Stale();
        display.AfterDraw = Stale;
        Draw();
        display.AfterDraw = null;
        Assert.IsTrue(BeginLink(view));
        Assert.IsTrue(captured);
        source.Write(LinkA);
        ReleaseLink(view);
        Assert.IsEmpty(requests);
        Draw();
        Assert.IsTrue(BeginLink(view));
        source.Write("\r\nUnrelated"u8);
        Assert.IsTrue(ReleaseLink(view));
        Assert.AreEqual("https://a.test/", requests.Single());
        Assert.IsFalse(view.HasFocus);
    }

    [TestMethod]
    public void StationaryLinkRefreshChangesCursorAndPixelsWithoutReportingMouseMotion()
    {
        var layout = new FakeKeyboardLayout();
        using var view = Create(layout);
        var sink = Reporting(view, "\x1b[?1003;1006h"u8);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        view.PointerEntered(Link with { Buttons = None, Modifiers = 0 });
        layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftShift;
        view.PointerModifiersChanged();
        sink.Binding.Write(LinkA);
        Draw();
        var before = display.Pixels;
        CollectionAssert.AreEqual(new[] { true }, platform.Hand);
        Draw();
        Assert.IsFalse(before.SequenceEqual(display.Pixels));
        view.PointerModifiersChanged();
        Dispatch();
        Assert.IsNull(display.Pending);
        layout.State = KeyboardState.LeftCtrl;
        view.PointerModifiersChanged();
        Draw();
        CollectionAssert.AreEqual(before, display.Pixels);
        layout.State |= KeyboardState.LeftShift;
        view.PointerModifiersChanged();
        view.PointerExited(1);
        CollectionAssert.AreEqual(new[] { true, false, true, false }, platform.Hand);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void LinkCaptureLossKeepsEvidenceButFailedPresentationRevokesItUntilRecovery()
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        var requests = new List<string>();
        view.HyperlinkRequested += (_, e) => requests.Add(e.Uri);
        Assert.IsTrue(BeginLink(view));
        view.PointerCanceled(1, captureLost: true);
        Assert.IsFalse(ReleaseLink(view));
        Assert.IsTrue(BeginLink(view));
        Assert.IsTrue(ReleaseLink(view));
        Assert.IsTrue(BeginLink(view));
        sink.Binding.Write(LinkB);
        display.AfterDraw = () => display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
        display.OnDispose = () =>
        {
            Assert.IsNull(view.PresentedState);
            Assert.IsFalse(captured);
            Assert.IsFalse(BeginLink(view));
        };
        Draw();
        display.AfterDraw = null;
        Assert.AreEqual(NativeMethods.FrameOutcome.Drawn, display.Last.Outcome);
        Assert.IsNull(view.PresentedState);
        display.OnDispose = null;
        Assert.IsFalse(ReleaseLink(view));
        Draw();
        Assert.IsTrue(display.Forced);
        Assert.IsTrue(BeginLink(view));
        Assert.IsTrue(ReleaseLink(view));
        CollectionAssert.AreEqual(new[] { "https://a.test/", "https://b.test/" }, requests);
    }

    [TestMethod]
    public void LinkGestureCannotFinishOnAnUncommittedFrameOrAcrossTeardown()
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        Assert.IsTrue(BeginLink(view));
        sink.Binding.Write("\r\nelsewhere"u8);
        display.AfterDraw = () =>
        {
            Assert.IsTrue(ReleaseLink(view));
            Assert.IsFalse(captured);
            view.SetViewport(null);
        };
        Draw();
        display.AfterDraw = null;
        Assert.IsNull(view.PresentedState);
        Assert.IsFalse(BeginLink(view));
        view.SetViewport(Panel);
        Draw();
        Assert.IsTrue(BeginLink(view));
        Assert.IsTrue(captured);
        view.IsHidden = true;
        Assert.IsFalse(captured);
    }

    [TestMethod]
    public void LinkModifiersRespectApplicationOwnershipAndMissingHandler()
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        sink.Binding.Write("\x1b[?1003;1006h"u8);
        int focuses = 0, activations = 0;
        void Report()
        {
            Assert.IsTrue(view.PointerPressed(Link, () => focuses++, () => Capture(view)));
            Assert.IsTrue(ReleaseLink(view));
        }
        Report();
        view.HyperlinkRequested += (_, _) => activations++;
        Report();
        var local = Link with { Modifiers = KeyModifiers.Ctrl | KeyModifiers.Shift };
        Assert.IsTrue(BeginLink(view, local));
        Assert.IsTrue(ReleaseLink(view, local));
        Assert.AreEqual(2, focuses);
        Assert.AreEqual(1, activations);
        CollectionAssert.AreEqual(new[] {
            "\x1b[<16;1;1M", "\x1b[<16;1;1m", "\x1b[<16;1;1M", "\x1b[<16;1;1m" }, sink.Packets);
    }

    [TestMethod]
    public void LinkMissNeverRetriesAfterFocusAndAltOrSuperCannotActivate()
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write("plain"u8);
        Draw();
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        int focuses = 0;
        foreach (var extra in new[] { (KeyModifiers)0, KeyModifiers.Alt, KeyModifiers.Super })
        {
            var press = Link with { Modifiers = KeyModifiers.Ctrl | extra };
            Assert.IsTrue(view.PointerPressed(press, () =>
            {
                focuses++;
                source.Write(LinkA);
                Draw();
            }, () => Capture(view)));
            Assert.IsTrue(ReleaseLink(view, press));
        }
        Assert.AreEqual(3, focuses);
    }

    [TestMethod]
    public void LinkCancellationCannotTurnIntoASelectionMousePacketOrLaterActivation()
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        void Interrupt(Action cancel)
        {
            Assert.IsTrue(BeginLink(view));
            Assert.IsTrue(captured);
            cancel();
            Dispatch();
            Assert.IsFalse(captured);
            Assert.IsFalse(ReleaseLink(view));
            Assert.IsFalse(view.State.HasSelection);
            Assert.IsEmpty(sink.Packets);
        }
        Interrupt(() => view.PointerUpdated(Link with { Position = new(view.State.CellSize.WidthPx + 2, 8) }, false));
        Interrupt(() => view.PointerExited(1));
        Interrupt(() => Wheel(view, -120));
        Interrupt(() => view.PointerUpdated(Link with { Buttons = None }, false));
        Interrupt(() => { sink.Binding.Write(LinkB); sink.Binding.Write(LinkA); });
        Interrupt(() => sink.Binding.Write([.. LinkB, .. LinkA]));
        Interrupt(() => sink.Binding.Write("\x1b[?2026h"u8));
        Assert.IsTrue(BeginLink(view));
        Assert.IsFalse(captured);
        sink.Binding.Write("\x1b[?2026l"u8);
        Draw();
        Interrupt(() => view.SetViewport(new(640, 200, 1, 1)));
    }

    [TestMethod]
    public void LinkRegistrationRevokesPendingAndCapturedClicksEvenIfReadded()
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        var count = 0;
        void Launch(object? sender, TerminalHyperlinkRequestedEventArgs e) => count++;
        void Replace()
        {
            view.HyperlinkRequested -= Launch;
            view.HyperlinkRequested += Launch;
        }
        view.HyperlinkRequested += Launch;
        Assert.ThrowsExactly<InvalidOperationException>(() => view.HyperlinkRequested += Launch);
        Assert.IsTrue(BeginLink(view));
        void Unrelated(object? sender, TerminalHyperlinkRequestedEventArgs e) => Assert.Fail();
        view.HyperlinkRequested -= Unrelated;
        Assert.IsTrue(captured);
        Assert.IsTrue(ReleaseLink(view));
        Assert.IsTrue(BeginLink(view));
        Replace();
        Assert.IsFalse(captured);
        Assert.IsFalse(ReleaseLink(view));
        foreach (Action revoke in new Action[] { Replace, () => { view.IsInputEnabled = false; view.IsInputEnabled = true; },
            () => { view.IsHidden = true; view.IsHidden = false; Draw(); }, () => OnWorker(sink.Binding.Reset),
            () => sink.Binding.Write("\x1b[?2026h"u8), view.Dispose })
        {
            sink.Binding.Write("\x1b[?2026l"u8);
            sink.Binding.Write(LinkA);
            Draw();
            Assert.IsTrue(view.PointerPressed(Link, () => Assert.Fail(), () => new PointerLease(revoke)));
            Assert.IsTrue(ReleaseLink(view));
        }
        Assert.AreEqual(1, count);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void LinkHoverEndsOnCaptureHoldCoverUnloadAndDisposal()
    {
        var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write(LinkA);
        Draw();
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        void Hover()
        {
            view.PointerUpdated(Link with { Buttons = None }, false);
            Assert.IsTrue(platform.Hand.Last());
        }
        Hover();
        Assert.IsTrue(BeginLink(view));
        Assert.IsFalse(platform.Hand.Last());
        view.PointerCanceled(1);
        Hover();
        source.Write("\x1b[?2026h"u8);
        Dispatch();
        Assert.IsFalse(platform.Hand.Last());
        source.Write("\x1b[?2026l"u8);
        Draw();
        Assert.IsTrue(platform.Hand.Last());
        view.IsInputEnabled = false;
        Assert.IsFalse(platform.Hand.Last());
        view.IsInputEnabled = true;
        Hover();
        view.SetViewport(null);
        Assert.IsFalse(platform.Hand.Last());
        view.SetViewport(Panel);
        Draw();
        Hover();
        view.Dispose();
        Assert.IsFalse(platform.Hand.Last());
    }

    [TestMethod]
    public void PlaygroundLinkPolicyRejectsMalformedUrisAndNeverRetriesOrReportsTargets()
    {
        var view = new object();
        var notices = new List<string>();
        var launches = new List<string>();
        var host = new PlaygroundHyperlinks(() => view, uri =>
        {
            launches.Add(uri.OriginalString);
            return Task.FromException<bool>(new InvalidOperationException(uri.OriginalString));
        }, notices.Add);
        string[] blocked = ["relative", "//example.org", "mailto:user@example.org", "ftp://example.org/",
            "file:///c:/sample", "https:///", "https://bad host", "http://a.test/\0b", "https://a.test/%zz",
            "https://a.test/ bad", " https://a.test/", "http://a.test/\r\n"];
        foreach (var raw in blocked) host.HyperlinkRequested(view, new(raw));
        Assert.IsEmpty(launches);
        CollectionAssert.AreEqual(Enumerable.Repeat("Link blocked", blocked.Length).ToArray(), notices);
        host.HyperlinkRequested(view, new("http://a.test:8080/path?q=1#part"));
        Assert.AreEqual("http://a.test:8080/path?q=1#part", launches.Single());
        Assert.AreEqual("Link failed", notices.Last());
    }

    [TestMethod]
    public void StationaryLinkHoverResumesAfterReleaseWithoutMouseMovement()
    {
        var layout = new FakeKeyboardLayout { State = KeyboardState.LeftCtrl };
        using var view = Create(layout);
        var sink = Reporting(view, LinkA);
        int requests = 0;
        view.HyperlinkRequested += (_, _) => requests++;
        view.PointerEntered(Link with { Buttons = None });
        Assert.IsTrue(BeginLink(view));
        Assert.IsFalse(platform.Hand.Last());
        Assert.IsTrue(ReleaseLink(view));
        layout.State = KeyboardState.None;
        view.PointerModifiersChanged();
        layout.State = KeyboardState.LeftCtrl;
        view.PointerModifiersChanged();
        Assert.IsTrue(platform.Hand.Last());
        Assert.AreEqual(1, requests);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void LinkCursorClearsEvenIfFocusRemapsBeforeRightPressRouting()
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        view.PointerEntered(Link with { Buttons = None });
        Assert.IsTrue(platform.Hand.Single());
        Assert.IsFalse(view.PointerPressed(Link with { Buttons = Right }, () =>
        {
            view.SetViewport(new(640, 200, 1, 1));
            Draw();
        }, () => Capture(view)));
        CollectionAssert.AreEqual(new[] { true, false }, platform.Hand);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InterruptedLinkCaptureAcquisitionCannotActivateOnRelease(bool wheel)
    {
        using var view = Create();
        var sink = Reporting(view, LinkA);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        Assert.IsTrue(view.PointerPressed(Link, () => Assert.Fail(), () =>
        {
            var lease = Capture(view);
            if (wheel) view.PointerWheel(Link, 120, horizontal: false);
            else view.PointerUpdated(Link with { Position = new(view.State.CellSize.WidthPx + 2, 8) }, false);
            return lease;
        }));
        Assert.IsFalse(captured);
        Assert.IsFalse(ReleaseLink(view));
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void UncapturedReleasesRestoreStationaryLinkHoverWithoutMouseMotion()
    {
        var layout = new FakeKeyboardLayout();
        using var view = Create(layout);
        var sink = Reporting(view, LinkA);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        var point = Link with { Buttons = None, Modifiers = 0 };
        view.PointerEntered(point);
        view.PointerPressed(point with { Buttons = Right }, () => { }, () => Capture(view));
        Assert.IsFalse(captured);
        view.PointerUpdated(point, isRelease: true);
        layout.State = KeyboardState.LeftCtrl;
        view.PointerModifiersChanged();
        CollectionAssert.AreEqual(new[] { true }, platform.Hand);
        Draw();
        var underlined = display.Pixels;

        sink.Binding.Write(LinkB);
        Assert.IsTrue(BeginLink(view)); // Stale: consumed without capture.
        Assert.IsFalse(captured);
        ReleaseLink(view);
        Assert.IsFalse(platform.Hand.Last());
        Draw();
        Assert.IsTrue(platform.Hand.Last());
        Draw();
        CollectionAssert.AreEqual(underlined, display.Pixels);

        Assert.IsTrue(BeginLink(view));
        view.PointerCanceled(1, captureLost: true);
        ReleaseLink(view);
        Assert.IsTrue(platform.Hand.Last());
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void FirstLinkCommitUsesLatestPointerAndModifiersDuringPriming(bool moveAway)
    {
        var layout = new FakeKeyboardLayout { State = KeyboardState.LeftCtrl };
        using var view = Create(layout);
        using var source = view.OpenReadOnly(TerminalStreamKind.VtRepaint);
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        source.Write(LinkA);
        var point = Link with { Buttons = None };
        view.PointerEntered(point);
        if (moveAway) Assert.IsFalse(view.PointerUpdated(point with { Position = new(160, 8) }, false));
        else
        {
            layout.State = KeyboardState.None;
            view.PointerModifiersChanged();
        }
        source.CommitInitialVt();
        Draw();
        Assert.IsEmpty(platform.Hand);
        Dispatch();
        Assert.IsNull(display.Pending);
        if (moveAway) view.PointerUpdated(point, false);
        else
        {
            layout.State = KeyboardState.LeftCtrl;
            view.PointerModifiersChanged();
        }
        CollectionAssert.AreEqual(new[] { true }, platform.Hand);
    }

    [TestMethod]
    public void WindowActivationResamplesStationaryLinkModifiersWithoutMotion()
    {
        var layout = new FakeKeyboardLayout { State = KeyboardState.LeftCtrl };
        using var view = Create(layout);
        var sink = Reporting(view, LinkA);
        view.IsWindowActive = true;
        view.HyperlinkRequested += (_, _) => Assert.Fail();
        view.PointerEntered(Link with { Buttons = None });
        view.IsWindowActive = false;
        layout.State = KeyboardState.None;
        view.IsWindowActive = true;
        CollectionAssert.AreEqual(new[] { true, false }, platform.Hand);
        layout.State = KeyboardState.LeftCtrl;
        view.IsWindowActive = true; // Root notification without an activation edge.
        CollectionAssert.AreEqual(new[] { true, false, true }, platform.Hand);
        Assert.IsEmpty(sink.Packets);
    }

    private static (List<string> Launches, List<string> Notices) RecordLinks(SurfaceController view, Func<object?> current)
    {
        var launches = new List<string>();
        var notices = new List<string>();
        var host = new PlaygroundHyperlinks(current, uri =>
        {
            launches.Add(uri.OriginalString);
            return Task.FromResult(true);
        }, notices.Add);
        view.HyperlinkRequested += host.HyperlinkRequested;
        return (launches, notices);
    }

    [TestMethod]
    public void PlaygroundMouseSampleRequiresShiftToOpenTheLinkWithoutReportingTheClick()
    {
        using var view = Create();
        var sample = OpenMouseSpecimen(view);
        var (launches, notices) = RecordLinks(view, () => view);
        Draw();
        var linkColumn = view.ReadViewportRow(0).IndexOf("Example site", StringComparison.Ordinal);
        Assert.IsTrue(linkColumn >= 0);
        var click = Link with { Position = new(linkColumn * view.State.CellSize.WidthPx + 2, 8) };
        Assert.IsTrue(view.PointerPressed(click, () => { }, () => Capture(view)));
        Assert.AreEqual("ESC[<16;18;1M", sample.LastPointerReport);
        Assert.AreEqual(11, sample.PointerBytes);
        Assert.IsTrue(ReleaseLink(view, click));
        Assert.AreEqual("ESC[<16;18;1m", sample.LastPointerReport);
        Assert.AreEqual(22, sample.PointerBytes);
        Assert.IsEmpty(launches);

        var local = click with { Modifiers = KeyModifiers.Ctrl | KeyModifiers.Shift };
        Assert.IsTrue(BeginLink(view, local));
        Assert.IsTrue(ReleaseLink(view, local));
        Assert.AreEqual("https://example.org/", launches.Single());
        CollectionAssert.AreEqual(new[] { "Link opened" }, notices);
        Assert.AreEqual(22, sample.PointerBytes);
        Assert.IsFalse(view.State.HasSelection);
    }

    [TestMethod]
    public void PlaygroundLinksLaunchOnlyAuthorizedTargetsFromTheCurrentView()
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        object current = view;
        var (launches, notices) = RecordLinks(view, () => current);
        source.Write(Specimen.Links);
        Draw();
        Assert.IsEmpty(launches);
        Assert.IsTrue(BeginLink(view));
        Assert.IsTrue(ReleaseLink(view));
        Assert.IsFalse(ReleaseLink(view));
        var file = Link with { Position = new(2, view.State.CellSize.HeightPx + 8) };
        Assert.IsTrue(BeginLink(view, file));
        Assert.IsTrue(ReleaseLink(view, file));
        Assert.IsFalse(view.State.HasSelection);
        Assert.IsTrue(view.PointerPressed(Link, () => Assert.Fail(), () => new PointerLease(() => current = new())));
        Assert.IsTrue(ReleaseLink(view));
        Assert.AreEqual("https://example.org/", launches.Single());
        CollectionAssert.AreEqual(new[] { "Link opened", "Link blocked" }, notices);
    }
}
