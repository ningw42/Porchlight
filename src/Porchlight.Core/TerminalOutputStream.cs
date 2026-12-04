using System.Runtime.InteropServices;

namespace Porchlight.Core;

/// Filters direct program-issued window resize sequences (XTWINOPS CSI 8;...t and DECSET ?40)
/// and injects one-shot local DEC mode 12 requests on a single Windows Terminal output stream.
/// Does not intercept renderer-internal VT420 macro playback (DECDMAC/DECINVM).
/// Start after the renderer is installed, before giving Render to the attachment reader.
/// A plain-text prompt may defer a blink request: the program can still repeat its last graphic (REP).
/// An explicit program blink mode or cursor style takes precedence at dispatch.
public sealed class TerminalOutputStream(Action<char[]> render, bool? initialCursorBlink)
{
    readonly OutputParser parser = new();
    // Only the reader and the idle worker take the writer. A UI/native callback can
    // request a change or begin close without synchronously waiting on native output.
    readonly SemaphoreSlim writer = new(1, 1);
    readonly object requests = new();
    bool started, closed;
    bool? pending = initialCursorBlink;
    Task? queuedIdle;

    public Task StartAsync()
    {
        lock (requests)
        {
            if (closed) return Task.CompletedTask;
            started = true;
            return ScheduleIdle();
        }
    }

    // Completion means the idle attempt finished; a partial VT or repeatable graphic may defer delivery.
    public Task SetCursorBlinkAsync(bool enabled)
    {
        lock (requests)
        {
            if (closed) return Task.CompletedTask;
            pending = enabled;
            return ScheduleIdle();
        }
    }

    Task ScheduleIdle() // under requests; at most one waiting worker, no polling
    {
        if (!started || !pending.HasValue) return Task.CompletedTask;
        return queuedIdle ??= Task.Run(async () =>
        {
            await writer.WaitAsync().ConfigureAwait(false);
            try
            {
                bool? mode;
                lock (requests)
                {
                    queuedIdle = null;
                    mode = !closed && parser.Safe ? TakePending() : null;
                }
                if (mode.HasValue)
                {
                    try { render(CursorBlinkMode(mode.Value).ToCharArray()); }
                    catch
                    {
                        lock (requests)
                        {
                            // Preserve a failed idle blink for the next safe opportunity unless
                            // the stream closed or a newer SetCursorBlinkAsync superseded it.
                            if (!closed && !pending.HasValue) pending = mode;
                        }
                        throw;
                    }
                }
            }
            finally { writer.Release(); }
        });
    }

    bool? TakePending() { var value = pending; pending = null; return value; }
    public static string CursorBlinkMode(bool blink) => blink ? "\x1b[?12h" : "\x1b[?12l";

    public void Render(char[] chars)
    {
        writer.Wait(); // the pipe reader's callback, and its render credit, stay synchronous
        try
        {
            lock (requests) if (closed) return;
            var (modified, cut) = parser.Process(chars);
            bool? mode;
            lock (requests)
            {
                if (closed) return;
                mode = started && cut != OutputParser.Deferred ? TakePending() : null;
            }
            ReadOnlySpan<char> source = modified ? parser.Output : chars;
            if (cut >= 0 && mode.HasValue) render(Insert(source, cut, CursorBlinkMode(mode.Value)));
            else if (!source.IsEmpty) render(modified ? source.ToArray() : chars);
        }
        finally { writer.Release(); }
    }

    static char[] Insert(ReadOnlySpan<char> source, int cut, string insert)
    {
        // One native write per remote callback, including when a safe boundary
        // occurs *inside* the buffer. Do not separate or reschedule its replies.
        var combined = new char[source.Length + insert.Length];
        source[..cut].CopyTo(combined);
        insert.CopyTo(combined.AsSpan(cut));
        source[cut..].CopyTo(combined.AsSpan(cut + insert.Length));
        return combined;
    }

    public async Task CloseAsync()
    {
        lock (requests) { closed = true; pending = null; }
        // A callback already committed to render may still be using the control.
        await writer.WaitAsync().ConfigureAwait(false);
        writer.Release();
    }

    // Mirrors Windows Terminal's VTIDBuilder (src/terminal/adapter/DispatchTypes.hpp).
    struct VtIdBuilder
    {
        ulong accumulator;
        int shift;

        public void Clear() { accumulator = 0; shift = 0; }
        public void AddIntermediate(char c)
        {
            if (shift + 16 >= 64) accumulator = 0;
            else { accumulator += (ulong)c << shift; shift += 8; }
        }
        public readonly ulong Finalize(char final) => accumulator + ((ulong)final << shift);
        public readonly bool IsEmpty => shift == 0;
        public readonly bool IsPrivateQuestion => shift == 8 && accumulator == '?';

        public static ulong Of(string sequence)
        {
            var id = new VtIdBuilder();
            for (int i = 0; i < sequence.Length - 1; ++i) id.AddIntermediate(sequence[i]);
            return id.Finalize(sequence[^1]);
        }
    }

    // Holds only an in-flight Escape or potentially-resize CSI sequence up to a fixed cap.
    // Executable C0 controls are emitted directly to output rather than held here.
    sealed class CandidateBuffer
    {
        const int MaxLength = 1024;
        readonly List<char> chars = new(32);

        public bool Active => chars.Count != 0;
        public bool Interrupted { get; private set; }

        public void Begin(char introducer, bool nonGround, List<char> output, ref int commandStart)
        {
            if (Active) FlushTo(output);
            Interrupted = nonGround;
            commandStart = !nonGround ? output.Count : OutputParser.Superseded;
            chars.Add(introducer);
        }

        public void Append(char c, List<char> output, ref int commandStart)
        {
            if (chars.Count < MaxLength) { chars.Add(c); return; }
            FlushTo(output);
            commandStart = OutputParser.Superseded;
            output.Add(c);
        }

        public void FlushTo(List<char> output)
        {
            for (int i = 0; i < chars.Count; ++i) output.Add(chars[i]);
            chars.Clear();
        }

        public void FlushAndReset(List<char> output)
        {
            if (Active) FlushTo(output);
            Interrupted = false;
        }

        public void Drop(List<char> output, bool emitCan)
        {
            if (emitCan) output.Add('\x18');
            chars.Clear();
            Interrupted = false;
        }
    }

    // Output VT parser and direct resize-request filter mirroring
    // winui3-terminal 7a83c0f, src/terminal/parser/stateMachine.cpp.
    sealed class OutputParser
    {
        static readonly ulong RisId = VtIdBuilder.Of("c");
        static readonly ulong AcceptC1Id = VtIdBuilder.Of(" 7");
        static readonly ulong Iso2022Id = VtIdBuilder.Of("%@");
        static readonly ulong Utf8Id = VtIdBuilder.Of("%G");

        enum State { Ground, Escape, Csi, Osc, String, Vt52 }
        State state;
        VtIdBuilder escapeId;
        bool? acceptC1 = false;
        readonly CsiAccumulator csi = new();
        readonly CandidateBuffer candidate = new();
        readonly List<char> output = new();
        bool vt52Escape, blinkLocked, repeatable;
        public const int Deferred = -1;
        public const int Superseded = -2;

        public bool Safe => state == State.Ground && !repeatable && !blinkLocked;
        public ReadOnlySpan<char> Output => CollectionsMarshal.AsSpan(output);
        static bool Graphic(char c) => c >= ' ' && c is not (>= '\x7f' and <= '\u009f');

        public (bool Modified, int Cut) Process(ReadOnlySpan<char> chars)
        {
            output.Clear();
            bool modified = candidate.Active;
            int first = Safe ? 0 : Deferred;
            int commandStart = Superseded; // can't insert before a partial command from an earlier frame

            for (int i = 0; i < chars.Length; ++i)
            {
                Step(chars[i], ref modified, ref first, ref commandStart);
                if (first == Deferred && Safe) first = output.Count;
            }

            if (candidate.Active) modified = true;
            return (modified, first);
        }

        void Step(char c, ref bool modified, ref int first, ref int commandStart)
        {
            if (state == State.Vt52)
            {
                output.Add(c);
                StepVt52(c);
                return;
            }

            if (state == State.Ground && Graphic(c))
            {
                if (first == Deferred && !blinkLocked && !char.IsLowSurrogate(c)) first = output.Count;
                output.Add(c);
                repeatable = true;
                return;
            }

            if (c is '\x18' or '\x1a') // CAN, SUB execute from any ANSI state
            {
                candidate.FlushAndReset(output);
                output.Add(c);
                state = State.Ground;
                repeatable = false;
                return;
            }

            if (c is >= '\u0080' and <= '\u009f')
            {
                if (acceptC1 == null)
                {
                    candidate.FlushAndReset(output);
                    output.Add(c);
                    blinkLocked = true;
                    return;
                }
                if (acceptC1 == false)
                {
                    if (candidate.Active) candidate.Append(c, output, ref commandStart);
                    else output.Add(c);
                    return;
                }
                char sevenBit = (char)(c - 0x40);
                if (sevenBit == '[')
                {
                    candidate.Begin(c, state != State.Ground, output, ref commandStart);
                    state = State.Csi;
                    escapeId.Clear();
                    csi.Start();
                    return;
                }
                candidate.FlushAndReset(output);
                output.Add(c);
                BeginEscape();
                DispatchEscape(sevenBit);
                return;
            }

            if (c == '\x1b')
            {
                candidate.Begin(c, state != State.Ground, output, ref commandStart);
                BeginEscape();
                return;
            }

            if (state == State.Osc && c == '\a')
            {
                output.Add(c);
                state = State.Ground;
                repeatable = false;
                return;
            }

            if (c < ' ' || c == '\x7f')
            {
                if (candidate.Active)
                {
                    if (c == '\x7f') { candidate.Append(c, output, ref commandStart); return; }
                    // Release the pending prefix in order so embedded C0 executes in its originating read
                    // without reordering benign sequences; if it later matches a resize, !candidate.Active
                    // cancels it with CAN before the final byte dispatches.
                    candidate.FlushAndReset(output);
                    output.Add(c);
                    return;
                }
                output.Add(c);
                if (state == State.Ground) repeatable = false;
                return;
            }

            switch (state)
            {
                case State.Escape:
                    if (c is >= ' ' and <= '/')
                    {
                        escapeId.AddIntermediate(c);
                        candidate.FlushAndReset(output);
                        output.Add(c);
                        break;
                    }
                    if (escapeId.IsEmpty && c == '[')
                    {
                        state = State.Csi;
                        csi.Start();
                        if (candidate.Active) candidate.Append(c, output, ref commandStart);
                        else output.Add(c);
                        break;
                    }
                    ulong escId = escapeId.Finalize(c);
                    if (escId == RisId && first == Deferred && !blinkLocked) first = commandStart;
                    candidate.FlushAndReset(output);
                    output.Add(c);
                    DispatchEscape(c);
                    break;

                case State.Csi:
                    if (c < '@')
                    {
                        csi.Collect(c);
                        if (candidate.Active)
                        {
                            candidate.Append(c, output, ref commandStart);
                            if (candidate.Active && !csi.CanBeResizeCandidate) candidate.FlushTo(output);
                        }
                        else output.Add(c);
                        break;
                    }
                    ulong csiId = csi.Finalize(c);
                    if (csi.IsWindowResize(csiId))
                    {
                        modified = true;
                        bool emitCan = !candidate.Active || candidate.Interrupted;
                        candidate.Drop(output, emitCan);
                        if (emitCan) repeatable = false;
                        state = State.Ground;
                        break;
                    }
                    if (csi.HasDeccolmEnable(csiId))
                    {
                        modified = true;
                        bool hasRemaining = csi.TryFormatWithoutDeccolm(out string rewritten);
                        if (csi.SetsBlink(csiId) && first == Deferred && !blinkLocked)
                            first = candidate.Active ? commandStart : Superseded;
                        bool emitCan = !candidate.Active || (candidate.Interrupted && !hasRemaining);
                        candidate.Drop(output, emitCan);
                        if (emitCan) repeatable = false;
                        if (hasRemaining)
                        {
                            for (int j = 0; j < rewritten.Length; ++j) output.Add(rewritten[j]);
                            repeatable = false;
                        }
                        state = State.Ground;
                        break;
                    }
                    if (csi.SetsBlink(csiId) && first == Deferred && !blinkLocked) first = commandStart;
                    candidate.FlushAndReset(output);
                    output.Add(c);
                    if (csi.EntersVt52(csiId))
                    {
                        state = State.Vt52;
                        vt52Escape = false;
                    }
                    else
                    {
                        state = State.Ground;
                        if (csi.InvokesMacro(csiId))
                        {
                            blinkLocked = true;
                            acceptC1 = null;
                        }
                        else if (csi.PlainDispatch) repeatable = false;
                    }
                    break;

                default:
                    output.Add(c);
                    break;
            }
        }

        void BeginEscape() { state = State.Escape; escapeId.Clear(); }

        void StepVt52(char c)
        {
            if (c is '\x18' or '\x1a') { vt52Escape = false; return; }
            if (c == '\x1b') { vt52Escape = true; return; }
            if (c < ' ' || c == '\x7f' || !vt52Escape) return;
            if (c is >= ' ' and <= '/') { vt52Escape = false; return; }
            vt52Escape = false;
            if (c == '<') { state = State.Ground; blinkLocked = false; repeatable = true; }
        }

        void DispatchEscape(char c)
        {
            ulong id = escapeId.Finalize(c);
            state = State.Ground;
            if (escapeId.IsEmpty && c is ']' or 'P' or 'X' or '^' or '_')
            {
                state = c == ']' ? State.Osc : State.String;
                return;
            }
            if (id == RisId) acceptC1 = false;
            else if (id == AcceptC1Id || id == Iso2022Id) acceptC1 = true;
            else if (id == Utf8Id) acceptC1 = false;
            else if (escapeId.IsEmpty && c == '<') blinkLocked = false;
            repeatable = false;
        }
    }

    sealed class CsiAccumulator
    {
        static readonly ulong WindowManipulationId = VtIdBuilder.Of("t");
        static readonly ulong DecSetId = VtIdBuilder.Of("?h");
        static readonly ulong DecRstId = VtIdBuilder.Of("?l");
        static readonly ulong DecScusrId = VtIdBuilder.Of(" q");
        static readonly ulong DecInvmId = VtIdBuilder.Of("*z");

        enum Syntax { Start, Params, Intermediates, Uncertain }
        Syntax syntax;
        VtIdBuilder id;
        readonly int[] parameters = new int[32]; // native MAX_PARAMETER_COUNT; overflow parameters are ignored
        int index;

        public void Start() { syntax = Syntax.Start; id.Clear(); index = 0; parameters[0] = 0; }

        public void Collect(char c)
        {
            if (syntax == Syntax.Uncertain) return;
            if (c is >= ' ' and <= '/' || (syntax == Syntax.Start && c is >= '<' and <= '?'))
            {
                id.AddIntermediate(c);
                syntax = c <= '/' ? Syntax.Intermediates : Syntax.Params;
            }
            else if (syntax != Syntax.Intermediates && (char.IsAsciiDigit(c) || c == ';'))
            {
                syntax = Syntax.Params;
                if (index == parameters.Length) return;
                if (c != ';') parameters[index] = Math.Min(65535, parameters[index] * 10 + c - '0');
                else if (++index < parameters.Length) parameters[index] = 0;
            }
            else syntax = Syntax.Uncertain;
        }

        int Count => Math.Min(index + 1, parameters.Length);
        public bool PlainDispatch => syntax != Syntax.Uncertain;
        public ulong Finalize(char final) => id.Finalize(final);
        bool HasMode(int mode) => parameters.AsSpan(0, Count).Contains(mode);

        public bool CanBeResizeCandidate => syntax switch
        {
            Syntax.Start => true,
            Syntax.Params when id.IsEmpty => index == 0 ? parameters[0] is 0 or 8 : parameters[0] == 8,
            Syntax.Params when id.IsPrivateQuestion => index < parameters.Length || HasMode(40),
            _ => false
        };

        public bool IsWindowResize(ulong finalizedId) =>
            PlainDispatch && finalizedId == WindowManipulationId && parameters[0] == 8;

        public bool HasDeccolmEnable(ulong finalizedId) =>
            PlainDispatch && finalizedId == DecSetId && HasMode(40);

        public bool TryFormatWithoutDeccolm(out string rewritten)
        {
            var kept = new List<int>(Count);
            for (int i = 0; i < Count; ++i)
            {
                int mode = parameters[i];
                if (mode is not (0 or 40)) kept.Add(mode);
            }
            if (kept.Count == 0) { rewritten = ""; return false; }
            rewritten = "\x1b[?" + string.Join(';', kept) + "h";
            return true;
        }

        public bool EntersVt52(ulong finalizedId) =>
            PlainDispatch && finalizedId == DecRstId && HasMode(2);

        public bool InvokesMacro(ulong finalizedId) =>
            PlainDispatch && finalizedId == DecInvmId;

        public bool SetsBlink(ulong finalizedId) => PlainDispatch && (
            (finalizedId == DecSetId || finalizedId == DecRstId) ? HasMode(12) :
            finalizedId == DecScusrId && parameters[0] <= 6);
    }
}
