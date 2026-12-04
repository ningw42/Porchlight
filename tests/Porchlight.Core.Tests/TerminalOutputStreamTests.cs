using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalOutputStreamTests
{
    const string On = "\x1b[?12h", Off = "\x1b[?12l";
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    static async Task<(TerminalOutputStream stream, List<string> calls)> StartRecording()
    {
        var calls = new List<string>();
        var stream = new TerminalOutputStream(c => calls.Add(new(c)), null);
        await stream.StartAsync();
        return (stream, calls);
    }

    static async Task AssertAllSplitsAsync(string input, string expected, int firstSplit = 1, bool includeSingleChar = false)
    {
        for (int split = firstSplit; split < input.Length; split++)
        {
            var (stream, calls) = await StartRecording();
            stream.Render(input[..split].ToCharArray());
            stream.Render(input[split..].ToCharArray());
            Assert.AreEqual(expected, string.Concat(calls), $"split={split}");
        }
        if (includeSingleChar)
        {
            var (single, singleCalls) = await StartRecording();
            foreach (char c in input) single.Render([c]);
            Assert.AreEqual(expected, string.Concat(singleCalls), "char-by-char");
        }
    }

    [TestMethod]
    public async Task DropsXtwinopsWindowResizeAndPreservesAdjacentOutput()
    {
        var (stream, calls) = await StartRecording();
        stream.Render("before\x1b[8;59;248tafter".ToCharArray());
        CollectionAssert.AreEqual(new[] { "beforeafter" }, calls);
    }

    [TestMethod]
    [DataRow("\x1b[8;59;248t")]
    [DataRow("\x1b[8;120;200t")]
    [DataRow("\x1b[08;24;80t")]
    [DataRow("\x1b[8t")]
    [DataRow("\x1b[8;24t")]
    [DataRow("\x1b[8;;80t")]
    [DataRow("\x1b[8;24;80;99t")]
    [DataRow("\x1b[8;\u009b24;80t")] // disabled C1 ignored inside CSI
    public async Task DropsSplitXtwinopsWindowResizeAcrossEveryBoundary(string sequence) =>
        await AssertAllSplitsAsync("before" + sequence + "after", "beforeafter", includeSingleChar: true);

    [TestMethod]
    [DataRow("\x1b 7", "\u009b8;59;248t")]
    [DataRow("\x1b%@", "\u009b08;24;80t")]
    public async Task DropsEightBitC1WindowResizeWhenC1ControlsAreEnabled(string setup, string sequence) =>
        await AssertAllSplitsAsync(setup + "before" + sequence + "after", setup + "beforeafter", firstSplit: setup.Length);

    [TestMethod]
    [DataRow("", "\u009b8;59;248t")] // C1 ignored by default
    [DataRow("\x1b 7\x1b%G", "\u009b8;59;248t")] // UTF-8 mode disables C1
    [DataRow("\x1b%@\u001bc", "\u009b8;59;248t")] // RIS disables C1
    [DataRow("\x1b G", "\u009b8;59;248t")] // S8C1T changes replies, not output parsing
    public async Task PreservesEightBitC1BytesWhenC1ControlsAreDisabled(string setup, string sequence)
    {
        string input = setup + "before" + sequence + "after";
        var (stream, calls) = await StartRecording();
        stream.Render(input.ToCharArray());
        Assert.AreEqual(input, string.Concat(calls));
        await AssertAllSplitsAsync(input, input, firstSplit: Math.Max(1, setup.Length));
    }

    [TestMethod]
    [DataRow("\x1b[14t")]
    [DataRow("\x1b[14;2t")]
    [DataRow("\x1b[16t")]
    [DataRow("\x1b[18t")]
    [DataRow("\x1b[1t")]
    [DataRow("\x1b[2t")]
    [DataRow("\x1b[7t")]
    [DataRow("\x1b[22;0t")]
    [DataRow("\x1b[23;0t")]
    [DataRow("\x1b[t")]
    [DataRow("\x1b[;8;24;80t")]
    [DataRow("\x1b[80;24;80t")]
    [DataRow("\x1b[8m")]
    [DataRow("\x1b[8;1H")]
    [DataRow("\x1b[8C")]
    [DataRow("\x1b[?8;24;80t")]
    [DataRow("\x1b[>8;24;80t")]
    [DataRow("\x1b[8;24;80$t")]
    [DataRow("\x1b[8:0;24;80t")]
    [DataRow("\x1b[8;24;80:1t")]
    [DataRow("\x1b]0;8;24;80t\a")]
    [DataRow("\x1bP1;0q8;24;80t\x1b\\")]
    [DataRow("\x1b[?2l\x1b[8;24;80t\x1b<")] // VT52 treats ESC [ as non-CSI
    public async Task PreservesSizeQueriesAndUnrelatedSequencesUnchanged(string sequence)
    {
        string input = "A" + sequence + "B";
        var (whole, wholeCalls) = await StartRecording();
        whole.Render(input.ToCharArray());
        CollectionAssert.AreEqual(new[] { input }, wholeCalls);
        await AssertAllSplitsAsync(input, input);
    }

    [TestMethod]
    public async Task DropsResizeAfterReturningFromVt52ToAnsi()
    {
        var (stream, calls) = await StartRecording();
        // VT52 ESC Y consumes coordinates, ESC SP < has an intermediate, and CAN cancels ESC; none exit VT52 early.
        stream.Render("\x1b[?2l\x1bY <\x1b <\x1b\u0018<\x1b[8;24;80t\x1b<\x1b[8;59;248tdone".ToCharArray());
        Assert.AreEqual("\x1b[?2l\x1bY <\x1b <\x1b\u0018<\x1b[8;24;80t\x1b<done", string.Concat(calls));
    }

    [TestMethod]
    [DataRow("\x1b\u2500")] // stray non-ASCII ESC final returns to ANSI ground in Windows Terminal
    [DataRow("\x1b[\u2500")] // stray non-ASCII CSI final returns to ANSI ground in Windows Terminal
    [DataRow("\x1b[4*z")] // DECINVM locks optional blink edits, but must not fail open for resize filtering
    public async Task NonAsciiFinalsAndMacrosDoNotBypassSubsequentResizeFiltering(string prefix)
    {
        var (stream, calls) = await StartRecording();
        stream.Render((prefix + "A\x1b[8;59;248tB\x1b[?40hC").ToCharArray());
        Assert.AreEqual(prefix + "ABC", string.Concat(calls));
    }

    [TestMethod]
    public async Task BlocksNonAsciiPackedFinalThatMatchesDecSetId()
    {
        // Windows Terminal VTIDBuilder::Finalize('\u683f') == ('h' << 8) | '?' == VTID("?h").
        var (only40, only40Calls) = await StartRecording();
        only40.Render("A\x1b[40\u683fB".ToCharArray());
        string outOnly40 = string.Concat(only40Calls);
        Assert.IsFalse(outOnly40.Contains('\u683f'), "Packed DECSET ?40 final must not reach the renderer.");
        Assert.IsTrue(outOnly40.EndsWith("\u0018B", StringComparison.Ordinal), $"Unexpected output: {outOnly40}");

        var (withSibling, siblingCalls) = await StartRecording();
        withSibling.Render("A\x1b[40;25\u683fB".ToCharArray());
        string outSibling = string.Concat(siblingCalls);
        Assert.IsFalse(outSibling.Contains('\u683f'));
        Assert.IsTrue(outSibling.EndsWith("\u0018\x1b[?25hB", StringComparison.Ordinal), $"Unexpected output: {outSibling}");
    }

    [TestMethod]
    [DataRow("\x1b[?40h", "")]
    [DataRow("\x1b[?040h", "")]
    [DataRow("\x1b[?40;40h", "")]
    [DataRow("\x1b[?;40h", "")]
    [DataRow("\x1b[?40;25h", "\x1b[?25h")]
    [DataRow("\x1b[?25;40h", "\x1b[?25h")]
    [DataRow("\x1b[?40;3h", "\x1b[?3h")]
    [DataRow("\x1b[?1049;40;2004h", "\x1b[?1049;2004h")]
    [DataRow("\x1b[?1;040;1006;40;2004h", "\x1b[?1;1006;2004h")]
    public async Task StripsAllowDeccolmModeAcrossEverySplitBoundary(string sequence, string expectedSequence) =>
        await AssertAllSplitsAsync("before" + sequence + "after", "before" + expectedSequence + "after", includeSingleChar: true);

    [TestMethod]
    public async Task StripsEightBitC1AllowDeccolmWhenC1ControlsAreEnabled()
    {
        var (stream, calls) = await StartRecording();
        stream.Render("\x1b 7A\u009b?40hB\u009b?40;25hC".ToCharArray());
        Assert.AreEqual("\x1b 7AB\x1b[?25hC", string.Concat(calls));
    }

    [TestMethod]
    public async Task DeccolmStrippingHonorsNative32ParameterLimitWithoutPromotingOverflow()
    {
        // Mode 40 at index 31 (32nd parameter) is active in Windows Terminal; index 32 (999) is overflow and must NOT be promoted.
        var leading31 = string.Join(';', Enumerable.Range(1, 31));
        var (active, activeCalls) = await StartRecording();
        active.Render($"\x1b[?{leading31};40;999h".ToCharArray());
        Assert.AreEqual($"\x1b[?{leading31}h", string.Concat(activeCalls));

        // Mode 40 at index 32 (33rd parameter) is ignored by Windows Terminal; pass through untouched.
        var leading32 = string.Join(';', Enumerable.Range(1, 32));
        var overflowSeq = $"\x1b[?{leading32};40h";
        var (ignored, ignoredCalls) = await StartRecording();
        ignored.Render(overflowSeq.ToCharArray());
        Assert.AreEqual(overflowSeq, string.Concat(ignoredCalls));
    }

    [TestMethod]
    [DataRow("\x1b[?40l")]
    [DataRow("\x1b[?40$p")]
    [DataRow("\x1b[?3h")]
    [DataRow("\x1b[?3l")]
    [DataRow("\x1b[?40:1h")]
    [DataRow("\x1b[40h")]
    public async Task PreservesSafeDeccolmLookalikesUnchanged(string sequence)
    {
        string input = "A" + sequence + "B";
        var (stream, calls) = await StartRecording();
        stream.Render(input.ToCharArray());
        CollectionAssert.AreEqual(new[] { input }, calls);
        await AssertAllSplitsAsync(input, input);
    }

    [TestMethod]
    [DataRow("A\x1b[8;\r24;\a80\x7ftB", "A\x1b[8;\r24;\a80\x7f\u0018B")]
    [DataRow("A\x1b\r[8;24;80tB", "A\x1b\r[8;24;80\u0018B")]
    [DataRow("A\x1b[?40;\r25\x7fhB", "A\x1b[?40;\r25\x7f\u0018\x1b[?25hB")]
    [DataRow("A\x1b[?40;\rhB", "A\x1b[?40;\r\u0018B")]
    [DataRow("A\x1b[8;\u001824;80tB", "A\x1b[8;\u001824;80tB")] // CAN aborts CSI before 't'
    [DataRow("A\x1b[8;\u001a24;80tB", "A\x1b[8;\u001a24;80tB")] // SUB aborts CSI before 't'
    public async Task PreservesEmbeddedC0ControlsAndCancelsSuppressedSequencesBeforeDispatch(string input, string expected) =>
        await AssertAllSplitsAsync(input, expected);

    [TestMethod]
    [DataRow("\x1b]0;title\x1b[8;24;80tHello", "\x1b]0;title\x18Hello")]
    [DataRow("\x1bP1;0qABC\x1b[8;24;80tHello", "\x1bP1;0qABC\x18Hello")]
    [DataRow("\x1b_apc\x1b[8;24;80tHello", "\x1b_apc\x18Hello")]
    [DataRow("\x1b[31\x1b[8;24;80tHello", "\x1b[31\x18Hello")]
    [DataRow("\x1b(\x1b[8;24;80tHello", "\x1b(\x18Hello")]
    [DataRow("\x1b\x1b[8;24;80tHello", "\x1b\x18Hello")]
    [DataRow("\x1b]0;title\x1b[?40hHello", "\x1b]0;title\x18Hello")]
    [DataRow("\x1b]0;title\x1b[?40;25hHello", "\x1b]0;title\x1b[?25hHello")]
    [DataRow("\x1b]0;title\x1b[?40;\r25hHello", "\x1b]0;title\x1b[?40;\r25\u0018\x1b[?25hHello")]
    [DataRow("\x1b 7\x1b]0;title\u009b8;24;80tHello", "\x1b 7\x1b]0;title\x18Hello")]
    public async Task CancelsInterruptedSequenceWhenSuppressedResizeAbortsIt(string input, string expected) =>
        await AssertAllSplitsAsync(input, expected);

    [TestMethod]
    public async Task EmbeddedC0InsideBenignCandidateExecutesImmediatelyWithoutReordering()
    {
        // Whole benign CUP with embedded CR passes through untouched with exact array identity.
        var wholeCalls = new List<char[]>();
        var whole = new TerminalOutputStream(wholeCalls.Add, null);
        await whole.StartAsync();
        var wholeInput = "A\x1b[8;\r1H".ToCharArray();
        whole.Render(wholeInput);
        Assert.HasCount(1, wholeCalls);
        Assert.AreSame(wholeInput, wholeCalls[0]);

        // Split benign CUP starting with '8': prefix+CR reach the renderer on frame 1 before any suffix,
        // and concatenated output equals the original sequence verbatim.
        var (cup, cupCalls) = await StartRecording();
        cup.Render("A\x1b[8;\r".ToCharArray());
        CollectionAssert.AreEqual(new[] { "A\x1b[8;\r" }, cupCalls);
        cup.Render("1H".ToCharArray());
        CollectionAssert.AreEqual(new[] { "A\x1b[8;\r", "1H" }, cupCalls);
        Assert.AreEqual("A\x1b[8;\r1H", string.Concat(cupCalls));
        await AssertAllSplitsAsync("A\x1b[8;\r1H", "A\x1b[8;\r1H");

        // Interrupted OSC + benign split CUP with embedded CR: forwarded verbatim on frame 1 and overall.
        var (osc, oscCalls) = await StartRecording();
        osc.Render("\x1b]0;title\x1b[8;\r".ToCharArray());
        CollectionAssert.AreEqual(new[] { "\x1b]0;title\x1b[8;\r" }, oscCalls);
        osc.Render("1H".ToCharArray());
        CollectionAssert.AreEqual(new[] { "\x1b]0;title\x1b[8;\r", "1H" }, oscCalls);
        Assert.AreEqual("\x1b]0;title\x1b[8;\r1H", string.Concat(oscCalls));
        await AssertAllSplitsAsync("\x1b]0;title\x1b[8;\r1H", "\x1b]0;title\x1b[8;\r1H");

        // Wire seam: embedded CR reaches the renderer BEFORE original bytes are credited with no suffix arriving.
        using var peer = new Peer(); await using var core = await peer.Connect();
        var wireCalls = new List<string>();
        var wireStream = new TerminalOutputStream(c => wireCalls.Add(new(c)), null);
        await wireStream.StartAsync();
        var lease = await peer.Attach(core, wireStream.Render);
        byte[] prefix = "A\x1b[8;\r"u8.ToArray();
        await peer.Write(4, 0, prefix);
        await peer.Credit(4, prefix.Length);
        CollectionAssert.AreEqual(new[] { "A\x1b[8;\r" }, wireCalls);
        byte[] suffix = "1H"u8.ToArray();
        await peer.Write(4, 0, suffix);
        await peer.Credit(4, suffix.Length);
        CollectionAssert.AreEqual(new[] { "A\x1b[8;\r", "1H" }, wireCalls);
        await wireStream.CloseAsync(); await peer.Detach(lease, 4);
    }

    [TestMethod]
    public async Task OversizedResizeCandidateStaysBoundedAndCancelsBeforeDispatch()
    {
        var pad = new string('0', 2000);
        var (xtwinops, xCalls) = await StartRecording();
        xtwinops.Render(("\x1b[8;" + pad).ToCharArray());
        Assert.IsNotEmpty(xCalls, "Oversized candidate should flush rather than buffer unboundedly.");
        xtwinops.Render(";80tDone".ToCharArray());
        string xOut = string.Concat(xCalls);
        Assert.IsTrue(xOut.EndsWith("\u0018Done", StringComparison.Ordinal), $"Unexpected output tail: {xOut[^20..]}");
        Assert.IsFalse(xOut.Contains('t'), "Final 't' must never reach the renderer.");

        var (deccolm, dCalls) = await StartRecording();
        deccolm.Render(("\x1b[?40;" + pad).ToCharArray());
        Assert.IsNotEmpty(dCalls);
        deccolm.Render(";25hDone".ToCharArray());
        string dOut = string.Concat(dCalls);
        Assert.IsTrue(dOut.EndsWith("\u0018\x1b[?25hDone", StringComparison.Ordinal), $"Unexpected output tail: {dOut[^30..]}");

        // Unchanged continuation chunk after hitting the candidate cap preserves exact array identity.
        var rawCalls = new List<char[]>();
        var passthrough = new TerminalOutputStream(rawCalls.Add, null);
        await passthrough.StartAsync();
        passthrough.Render(("\x1b[8;" + pad).ToCharArray());
        var continuation = ";80m".ToCharArray();
        passthrough.Render(continuation);
        Assert.AreSame(continuation, rawCalls[^1]);
    }

    [TestMethod]
    public async Task DroppedResizeDoesNotClearRepAndCombinedDeccolmBlinkKeepsBlinkPrecedence()
    {
        // Dropped resize never reaches the renderer, so the prior graphic stays repeatable until REP runs.
        var (repStream, repCalls) = await StartRecording();
        repStream.Render("X".ToCharArray());
        await repStream.SetCursorBlinkAsync(false);
        repStream.Render("\x1b[8;59;248t".ToCharArray());
        repStream.Render("\x1b[3b".ToCharArray());
        CollectionAssert.AreEqual(new[] { "X", "\x1b[3b" + Off }, repCalls);

        // If a split dropped resize was the only thing deferring an idle blink edit, flush the edit once back in ground.
        var (flushStream, flushCalls) = await StartRecording();
        flushStream.Render("\x1b[H\x1b[8;59".ToCharArray());
        await flushStream.SetCursorBlinkAsync(false);
        flushStream.Render(";248t".ToCharArray());
        CollectionAssert.AreEqual(new[] { "\x1b[H", Off }, flushCalls);

        // Combined DECSET 40 + 12 strips 40 while preserving program blink precedence over an older user Off.
        var (combo, comboCalls) = await StartRecording();
        combo.Render("prompt".ToCharArray());
        await combo.SetCursorBlinkAsync(false);
        combo.Render("\x1b[?40;12h\x1b[?12$p".ToCharArray());
        CollectionAssert.AreEqual(new[] { "prompt", Off + On + "\x1b[?12$p" }, comboCalls);

        // DECSET 12 with an embedded CR passes through unchanged after the older deferred user Off.
        var (crBlink, crBlinkCalls) = await StartRecording();
        crBlink.Render("prompt".ToCharArray());
        await crBlink.SetCursorBlinkAsync(false);
        crBlink.Render("\x1b[?12;\rh".ToCharArray());
        CollectionAssert.AreEqual(new[] { "prompt", Off + "\x1b[?12;\rh" }, crBlinkCalls);

        // Empty input without a pending blink edit does not invoke the renderer.
        var (empty, emptyCalls) = await StartRecording();
        empty.Render([]);
        Assert.IsEmpty(emptyCalls);

        // Split DECSET 40 + 12 supersedes an edit requested mid-sequence.
        var (splitCombo, splitComboCalls) = await StartRecording();
        splitCombo.Render("X\x1b[?40;1".ToCharArray());
        await splitCombo.SetCursorBlinkAsync(false);
        splitCombo.Render("2h".ToCharArray());
        Assert.AreEqual("X" + On, string.Concat(splitComboCalls));
    }

    [TestMethod]
    public async Task InitialModeIsOptionalAndPreStartRequestsCoalesce()
    {
        var calls = new List<string>();
        var untouched = new TerminalOutputStream(c => calls.Add(new(c)), null);
        await untouched.StartAsync();
        untouched.Render("prompt".ToCharArray());
        await untouched.StartAsync();
        CollectionAssert.AreEqual(new[] { "prompt" }, calls);

        calls.Clear();
        var pending = new TerminalOutputStream(c => calls.Add(new(c)), true);
        await pending.SetCursorBlinkAsync(false);
        Assert.IsEmpty(calls);
        await pending.StartAsync(); await pending.StartAsync();
        CollectionAssert.AreEqual(new[] { Off }, calls);

        calls.Clear();
        var closed = new TerminalOutputStream(c => calls.Add(new(c)), true);
        await closed.CloseAsync(); await closed.StartAsync();
        await closed.SetCursorBlinkAsync(false); closed.Render("too late".ToCharArray());
        Assert.IsEmpty(calls);
    }

    [TestMethod]
    public async Task IdleEditNeedsNoMoreDataAndDoesNotReassertOverApplications()
    {
        var calls = new List<char[]>();
        var stream = new TerminalOutputStream(calls.Add, false);
        await stream.StartAsync();
        var prompt = "$ \x1b[?25l\x1b[1 q".ToCharArray();
        stream.Render(prompt);
        await stream.SetCursorBlinkAsync(true);
        var app = (Off + "\x1b[2 q\x1b[?25h\x1b[?12$p").ToCharArray();
        stream.Render(app);
        CollectionAssert.AreEqual(new[] { Off, new string(prompt), On, new string(app) }, calls.Select(c => new string(c)).ToArray());
        Assert.AreSame(prompt, calls[1]); Assert.AreSame(app, calls[3]);
    }

    [TestMethod]
    public async Task SplitProgramBlinkOnWinsOverAnOlderDeferredOff()
    {
        var (stream, calls) = await StartRecording();
        stream.Render("prompt".ToCharArray());
        await stream.SetCursorBlinkAsync(false);
        stream.Render("\x1b[?1".ToCharArray());
        const string suffixAndQuery = "2h\x1b[?12$p";
        stream.Render(suffixAndQuery.ToCharArray());
        Assert.AreEqual("prompt\x1b[?1" + suffixAndQuery, string.Concat(calls));
    }

    [TestMethod]
    [DataRow("\x1b[?25;0012;1h")]
    [DataRow("\x1b[?1;12l")]
    [DataRow("\x1b[ q")]
    [DataRow("\x1b[3;99 q")]
    [DataRow("\x1b[6 q")]
    [DataRow("\u001bc")] // RIS
    public async Task EarlierEditCanPrecedeACompleteProgramCursorCommand(string command)
    {
        var (stream, calls) = await StartRecording();
        stream.Render("prompt".ToCharArray());
        await stream.SetCursorBlinkAsync(false);
        stream.Render((command + "\x1b[?12$p").ToCharArray());
        CollectionAssert.AreEqual(new[] { "prompt", Off + command + "\x1b[?12$p" }, calls);
    }

    [TestMethod]
    [DataRow("", "\x1b[?25;0012;1h")]
    [DataRow("", "\x1b[?1;12l")]
    [DataRow("", "\x1b[5 q")]
    [DataRow("", "\u001bc")]
    [DataRow("\x1b 7", "\u009b?12h")]
    public async Task ProgramCursorDispatchSupersedesEditsInsideItsSequenceButNotAfterIt(string setup, string command)
    {
        for (int split = 1; split < command.Length; split++)
        {
            var (stream, calls) = await StartRecording();
            string prefix = setup + "X" + command[..split], suffix = command[split..] + "\x1b[?12$pY";
            stream.Render(prefix.ToCharArray());
            await stream.SetCursorBlinkAsync(true); await stream.SetCursorBlinkAsync(false);
            stream.Render(suffix.ToCharArray());
            // A new request after the dispatch still takes effect, but cannot steal Y from REP.
            await stream.SetCursorBlinkAsync(true);
            stream.Render("\x1b[3b".ToCharArray());
            Assert.AreEqual(prefix + suffix + "\x1b[3b" + On, string.Concat(calls), $"split={split}");
        }
    }

    [TestMethod]
    public async Task CursorCommandInterruptingAnOscCannotAcceptAnEditBeforeItsEscape()
    {
        var (stream, calls) = await StartRecording();
        const string prefix = "X\x1b]0;title";
        stream.Render(prefix.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        stream.Render(On.ToCharArray());
        CollectionAssert.AreEqual(new[] { prefix, On }, calls);
    }

    [TestMethod]
    [DataRow("\x1b]0;[?12h \u009b2 q", "\a")]
    [DataRow("\x1b[?25;120", "h")]
    [DataRow("\x1b[12", "h")]
    [DataRow("\x1b[?12$", "p")]
    [DataRow("\x1b[7 ", "q")]
    [DataRow("\x1b[?1 ", "q")]
    [DataRow("\x1b[1  ", "q")]
    public async Task CursorLookalikesDoNotCancelTheRequest(string prefix, string final)
    {
        var (stream, calls) = await StartRecording();
        stream.Render(prefix.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        stream.Render(final.ToCharArray());
        Assert.AreEqual(prefix + final + Off, string.Concat(calls));
    }

    [TestMethod, DataRow(31), DataRow(32)]
    public async Task OnlyPrivateModesWithinTheNativeParameterLimitCount(int precedingModes)
    {
        var (stream, calls) = await StartRecording();
        var prefix = "\x1b[?" + new string(';', precedingModes) + "12";
        stream.Render(prefix.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        stream.Render(['h']);
        Assert.AreEqual(prefix + (precedingModes == 31 ? "h" : "h" + Off), string.Concat(calls));
    }

    [TestMethod]
    [DataRow("\x1b[4;1H")] // the three-frame split-CUP reproduction
    [DataRow("\x1b[?1;2:3 $p")]
    [DataRow("\x1b[1\x7f;\a2m")]
    [DataRow("\x1b(0")]
    [DataRow("\x1b#\u007f8")]
    [DataRow("\x1b]8;id=keep;https://host/path\x1b\\")]
    [DataRow("\x1b]8;;\x1b\\")]
    [DataRow("\x1b]0;title\a")]
    [DataRow("\x1bP1;0qABC\aDEF\x1b\\")]
    [DataRow("\x1bXpayload\a\x1b\\")]
    [DataRow("\x1b^payload\a\x1b\\")]
    [DataRow("\x1b_payload\a\x1b\\")]
    [DataRow("\x1b]0;title\x1b[4;1H")] // ESC aborts the OSC; it also starts the next CSI
    [DataRow("\x1bPignored\x1b]8;;url\a")]
    [DataRow("\x1b]0;title\u009cstill OSC\a")] // Windows ignores C1 by default, even ST
    [DataRow("\x1b]0;title\x18")]
    [DataRow("\x1bP1;2\x1a")]
    [DataRow("\x1b^private\x18")]
    [DataRow("\x1b[4;\x1a")]
    public async Task DeferredEditNeverConsumesAnyPartOfTheRemoteSequence(string sequence)
    {
        // Request a change after EVERY incomplete prefix; newer edits replace it.
        for (int split = 1; split < sequence.Length; split++)
        {
            var (stream, calls) = await StartRecording();
            string prefix = sequence[..split];
            stream.Render(prefix.ToCharArray());
            await stream.SetCursorBlinkAsync(true); await stream.SetCursorBlinkAsync(false);
            Assert.IsFalse(string.Concat(calls).Contains(Off, StringComparison.Ordinal), $"early inject split={split}");
            // Frames don't need to end in ground; a safe cut inside one suffices.
            string next = On + "text\x1b[4;";
            stream.Render((sequence[split..] + next).ToCharArray());
            Assert.AreEqual(sequence + Off + next, string.Concat(calls), $"split={split}");
        }
    }

    [TestMethod]
    [DataRow("\x1b 7", "\u0090$qm\u009c")]
    [DataRow("\x1b%@", "\u009d8;;url\u009c")]
    [DataRow("\x1b 7", "\u009b4;1H")]
    [DataRow("\x1b 7", "\u0098sos\u009c")]
    [DataRow("\x1b 7", "\u009eprivate\u009c")]
    [DataRow("\x1b 7", "\u009fapplication\u009c")]
    [DataRow("\x1b 7\x1b%G", "\x1b]8;;\u009cignored\a")]
    [DataRow("\x1b%@\u001bc", "\x1b]8;;\u009cignored\a")]
    [DataRow("\x1b G", "\x1b]8;;\u009cignored\a")] // S8C1T changes replies, not the output parser
    public async Task C1IntroducersAndTerminatorsObeyTheControlsReceiveMode(string setup, string sequence)
    {
        var (stream, calls) = await StartRecording();
        var prefix = setup + sequence[..^1];
        stream.Render(prefix.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        Assert.IsFalse(string.Concat(calls).Contains(Off, StringComparison.Ordinal));
        stream.Render((sequence[^1] + "text").ToCharArray());
        Assert.AreEqual(setup + sequence + Off + "text", string.Concat(calls));
    }

    [TestMethod, DataRow("\x1bO"), DataRow("\x1bN"), DataRow("\x1b 7\u008f")]
    public async Task SingleShiftNeedsTheNextGraphicButNotTheNextControl(string shift)
    {
        var (stream, calls) = await StartRecording();
        stream.Render(shift.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        CollectionAssert.AreEqual(new[] { shift, Off }, calls);
    }

    [TestMethod]
    public async Task SingleShiftOnOutputDoesNotSwallowTheFollowingOsc()
    {
        var (stream, calls) = await StartRecording();
        const string prefix = "\x1bO\x1b]8;;somewhere";
        stream.Render(prefix.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        stream.Render("\x1b\\X".ToCharArray());
        CollectionAssert.AreEqual(new[] { prefix, "\x1b\\" + Off + "X" }, calls);
    }

    [TestMethod]
    [DataRow("\x1b[?25;0002;1l", "\x1bY <")] // VT52 direct cursor address
    [DataRow("\x1b[4*z", "macro could end in an unknown parser mode")]
    public async Task UnknownOrVt52ModeCannotTurnLocalCsiIntoPrintedText(string change, string extra)
    {
        var (stream, calls) = await StartRecording();
        stream.Render(change.ToCharArray()); await stream.SetCursorBlinkAsync(false);
        stream.Render(extra.ToCharArray()); stream.Render(['\x1b']);
        Assert.IsFalse(string.Concat(calls).Contains(Off, StringComparison.Ordinal));
        stream.Render("<prompt".ToCharArray());
        Assert.AreEqual(change + extra + "\x1b<" + Off + "prompt", string.Concat(calls));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ActiveCloseRevokesQueuedEditsAndAsynchronouslyJoinsNativeOutput(bool local)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = new List<string>();
        var stream = new TerminalOutputStream(c => {
            calls.Add(new(c)); entered.SetResult();
            if (!release.Wait(Limit)) throw new TimeoutException();
        }, local ? true : null);
        var start = stream.StartAsync();
        Task painting = local ? start : Task.Run(() => stream.Render("prompt".ToCharArray()));
        await entered.Task.WaitAsync(Limit);
        Task update = stream.SetCursorBlinkAsync(false);
        Task remote = Task.Run(() => stream.Render("late".ToCharArray()));
        Task close = stream.CloseAsync();
        try { Assert.IsFalse(close.IsCompleted); await stream.SetCursorBlinkAsync(true).WaitAsync(Limit); }
        finally { release.Set(); }
        await Task.WhenAll(close, remote, painting, update).WaitAsync(Limit);
        CollectionAssert.AreEqual(new[] { local ? On : "prompt" }, calls);
    }

    [TestMethod]
    public async Task EditFromWithinNativeRenderDoesNotReenterItOrWaitForMoreTraffic()
    {
        var calls = new List<string>();
        TerminalOutputStream stream = null!;
        Task edit = Task.CompletedTask;
        stream = new(c => {
            calls.Add(new(c));
            if (calls.Count == 1)
            {
                _ = stream.SetCursorBlinkAsync(false);
                edit = stream.SetCursorBlinkAsync(true);
                Assert.IsFalse(edit.IsCompleted);
                CollectionAssert.AreEqual(new[] { "prompt\r" }, calls);
            }
        }, null);
        await stream.StartAsync();
        await Task.Run(() => stream.Render("prompt\r".ToCharArray())).WaitAsync(Limit);
        await edit.WaitAsync(Limit);
        CollectionAssert.AreEqual(new[] { "prompt\r", On }, calls);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("\u009c")] // ignored C1 does not dispatch on a fresh output parser
    [DataRow("\x1b[?12:3h")] // rejected DECSET and DECSCUSR do not choose blink or clear REP
    [DataRow("\x1b[1:2 q")]
    [DataRow("\x1b[?12?h")]
    [DataRow("\x1b[3:4b")] // unsupported subparameters: no dispatch epilogue
    [DataRow("\x1b[1??b")] // ignored malformed CSI does not dispatch at all
    [DataRow("\x1b[ $2m")]
    public async Task PlainPromptCanStillBeRepeatedAfterAToggle(string ignored)
    {
        var (stream, calls) = await StartRecording();
        stream.Render("test:Y".ToCharArray()); await stream.SetCursorBlinkAsync(true);
        stream.Render((ignored + "\x1b[").ToCharArray()); await stream.SetCursorBlinkAsync(false);
        // Y is still repeatable: in particular, never inject on the idle prompt,
        // before the split REP, or after a malformed sequence that preserves Y.
        stream.Render("3b".ToCharArray());
        Assert.AreEqual("test:Y" + ignored + "\x1b[3b" + Off, string.Concat(calls));
    }

    [TestMethod, DataRow("prompt ", "x"), DataRow("prompt ", "\ud83c\udf31"), DataRow("\ud83c", "\udf31x")]
    public async Task NextGraphicSupersedesTheOldOneWithoutSplittingASurrogatePair(string first, string more)
    {
        var (stream, calls) = await StartRecording();
        stream.Render(first.ToCharArray());
        await stream.SetCursorBlinkAsync(false);
        stream.Render((more + "\x1b[3b").ToCharArray());
        string next = char.IsLowSurrogate(more[0]) ? more[..1] + Off + more[1..] : Off + more;
        CollectionAssert.AreEqual(new[] { first, next + "\x1b[3b" }, calls);
    }

    [TestMethod]
    [DataRow("\r")]
    [DataRow("\x18")]
    [DataRow("\x1b[3J")]
    [DataRow("\x1b]8;;url\a")]
    [DataRow("\x1bPqdata\x1b\\")]
    [DataRow("\x1b(0")]
    public async Task KnownDispatchReleasesIdleEditAfterTheAction(string action)
    {
        var (stream, calls) = await StartRecording();
        stream.Render("X".ToCharArray()); await stream.SetCursorBlinkAsync(false);
        stream.Render(action.ToCharArray());
        CollectionAssert.AreEqual(new[] { "X", action + Off }, calls);
    }

    [TestMethod]
    public async Task SplitQueryRepliesRemainOneSynchronousAutomaticFrameBeforeCredit()
    {
        using var peer = new Peer(); await using var core = await peer.Connect();
        var calls = new List<string>(); TerminalAttachment? lease = null;
        var stream = new TerminalOutputStream(c => {
            string text = new(c); calls.Add(text);
            if (text.EndsWith('n')) lease!.Input("\x1b[3;4R\x1b[3;4R"u8, synchronousReply: true);
        }, null);
        await stream.StartAsync(); lease = await peer.Attach(core, stream.Render);
        await peer.Write(4, 0, "\x1b[6"u8.ToArray()); await peer.Credit(4, 3);
        await stream.SetCursorBlinkAsync(false);
        byte[] suffix = "n\x1b[6n"u8.ToArray(); await peer.Write(4, 0, suffix);
        CollectionAssert.AreEqual("\x1b[3;4R\x1b[3;4R"u8.ToArray(), await peer.Expect(4, 6));
        await peer.Credit(4, suffix.Length); await peer.Fence();
        CollectionAssert.AreEqual(new[] { "\x1b[6", "n" + Off + "\x1b[6n" }, calls);
        await stream.CloseAsync(); await peer.Detach(lease, 4);
    }

    [TestMethod]
    public async Task SplitResizeRequestCreditsOriginalBytesAndPreservesSizeQueryReplyAndInput()
    {
        using var peer = new Peer(); await using var core = await peer.Connect();
        var calls = new List<string>(); TerminalAttachment? lease = null;
        var stream = new TerminalOutputStream(c => {
            string text = new(c); calls.Add(text);
            if (text.Contains("\x1b[18t", StringComparison.Ordinal))
                lease!.Input("\x1b[8;30;80t"u8, synchronousReply: true);
        }, null);
        await stream.StartAsync(); lease = await peer.Attach(core, stream.Render);

        byte[] part1 = "hi\x1b[8;59"u8.ToArray();
        await peer.Write(4, 0, part1);
        await peer.Credit(4, part1.Length);

        byte[] part2 = ";248t\x1b[18tok"u8.ToArray();
        await peer.Write(4, 0, part2);
        CollectionAssert.AreEqual("\x1b[8;30;80t"u8.ToArray(), await peer.Expect(4, 6));
        await peer.Credit(4, part2.Length);

        byte[] deccolm1 = "\x1b[?40;"u8.ToArray();
        await peer.Write(4, 0, deccolm1);
        await peer.Credit(4, deccolm1.Length);

        byte[] deccolm2 = "25h\x1b[?3h!"u8.ToArray();
        await peer.Write(4, 0, deccolm2);
        await peer.Credit(4, deccolm2.Length);

        lease.Input("typed"u8);
        CollectionAssert.AreEqual("typed"u8.ToArray(), await peer.Expect(4, 0));
        await peer.Fence();
        CollectionAssert.AreEqual(new[] { "hi", "\x1b[18tok", "\x1b[?25h\x1b[?3h!" }, calls);
        await stream.CloseAsync(); await peer.Detach(lease, 4);
    }

    [TestMethod]
    public async Task FailedIdleBlinkPreservesPendingForNextSafeOpportunityWithoutResurrectingSupersededOrClosedRequests()
    {
        // 1. Failing once on an idle write leaves the requested blink deliverable on the next safe Render.
        int attempts = 0;
        var delivered = new List<string>();
        var stream = new TerminalOutputStream(c => {
            if (++attempts == 1) throw new InvalidOperationException("transient native failure");
            delivered.Add(new(c));
        }, null);
        await stream.StartAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => stream.SetCursorBlinkAsync(false).WaitAsync(Limit));
        Assert.IsEmpty(delivered);
        stream.Render("ok".ToCharArray());
        CollectionAssert.AreEqual(new[] { Off + "ok" }, delivered);

        // 2. A newer SetCursorBlinkAsync arriving during a failing idle write wins and is never overwritten.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var supersededDelivered = new List<string>();
        int supersededAttempts = 0;
        var supersededStream = new TerminalOutputStream(c => {
            if (++supersededAttempts == 1)
            {
                entered.SetResult();
                if (!release.Wait(Limit)) throw new TimeoutException();
                throw new InvalidOperationException("stale idle failure");
            }
            supersededDelivered.Add(new(c));
        }, null);
        await supersededStream.StartAsync();

        Task staleFail = supersededStream.SetCursorBlinkAsync(false);
        await entered.Task.WaitAsync(Limit);
        Task newerWin = supersededStream.SetCursorBlinkAsync(true);
        release.Set();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => staleFail.WaitAsync(Limit));
        await newerWin.WaitAsync(Limit);
        CollectionAssert.AreEqual(new[] { On }, supersededDelivered);

        // 3. Closing while an idle write is failing never resurrects pending.
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var closeRelease = new ManualResetEventSlim();
        var closedDelivered = new List<string>();
        int closeAttempts = 0;
        var closingStream = new TerminalOutputStream(c => {
            if (++closeAttempts == 1)
            {
                closeEntered.SetResult();
                if (!closeRelease.Wait(Limit)) throw new TimeoutException();
                throw new InvalidOperationException("closing idle failure");
            }
            closedDelivered.Add(new(c));
        }, null);
        await closingStream.StartAsync();

        Task closingFail = closingStream.SetCursorBlinkAsync(false);
        await closeEntered.Task.WaitAsync(Limit);
        Task closeTask = closingStream.CloseAsync();
        closeRelease.Set();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => closingFail.WaitAsync(Limit));
        await closeTask.WaitAsync(Limit);
        closingStream.Render("after-close".ToCharArray());
        Assert.IsEmpty(closedDelivered);

        // 4. Remote Render failure propagates directly without retrying remote data.
        int remoteAttempts = 0;
        var remoteStream = new TerminalOutputStream(_ => {
            remoteAttempts++;
            throw new InvalidOperationException("remote render failure");
        }, null);
        await remoteStream.StartAsync();
        Assert.ThrowsExactly<InvalidOperationException>(() => remoteStream.Render("data".ToCharArray()));
        Assert.AreEqual(1, remoteAttempts);
    }
}
