namespace Porchlight.Core;

/// Filters unsafe program-issued window resize sequences and injects one-shot local
/// DEC mode 12 requests on a single Windows Terminal output stream.
/// Start after the renderer is installed, before giving Render to the attachment reader.
/// A plain-text prompt may defer a blink request: the program can still repeat its last graphic (REP).
/// An explicit program blink mode or cursor style takes precedence at dispatch.
public sealed class TerminalOutputStream(Action<char[]> render, bool? initialCursorBlink)
{
    readonly Boundary boundary = new();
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
                    mode = boundary.Safe ? TakePending() : null;
                }
                if (mode.HasValue) render(CursorBlinkMode(mode.Value).ToCharArray());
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
            var (modified, cut) = boundary.Process(chars);
            bool? mode;
            lock (requests)
            {
                if (closed) return;
                mode = started && cut != Boundary.Deferred ? TakePending() : null;
            }
            if (!modified)
            {
                if (cut >= 0 && mode.HasValue) chars = Insert(chars, cut, CursorBlinkMode(mode.Value));
                else if (chars.Length == 0) return;
                render(chars);
                return;
            }
            var filtered = boundary.Output;
            if (cut >= 0 && mode.HasValue) render(Insert(filtered, cut, CursorBlinkMode(mode.Value)));
            else if (filtered.Length != 0) render(filtered.ToArray());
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

    // Output VT recognizer and resize-request filter mirroring
    // winui3-terminal 7a83c0f, src/terminal/parser/stateMachine.cpp.
    sealed class Boundary
    {
        const int MaxCandidateLength = 1024;
        enum State { Ground, Escape, Csi, Osc, String, Opaque }
        State state;
        char intermediate; // sole ESC intermediate, or '\0' / multiple
        bool? acceptC1 = false;
        readonly CsiAccumulator csi = new();
        bool opaqueEscape, opaqueUnknownC1, repeatable;
        readonly List<char> candidate = new(32);
        readonly List<char> output = new();
        bool buffering, candidateInterrupted, candidateFlushed;
        public const int Deferred = -1;
        const int Superseded = -2;

        public bool Safe => state == State.Ground && !repeatable;
        public ReadOnlySpan<char> Output => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(output);
        static bool Graphic(char c) => c >= ' ' && c is not (>= '\x7f' and <= '\u009f');

        public (bool Modified, int Cut) Process(ReadOnlySpan<char> chars)
        {
            output.Clear();
            bool modified = buffering || candidateFlushed;
            int first = Safe ? 0 : Deferred;
            int commandStart = Superseded; // can't insert before a partial command from an earlier frame

            for (int i = 0; i < chars.Length; ++i)
            {
                char c = chars[i];
                if (state == State.Opaque)
                {
                    output.Add(c);
                    if (opaqueEscape && c == '<')
                    {
                        state = State.Ground;
                        if (opaqueUnknownC1) acceptC1 = null;
                        repeatable = true;
                    }
                    opaqueEscape = c == '\x1b';
                    continue;
                }

                if (state == State.Ground && Graphic(c))
                {
                    if (first == Deferred && !char.IsLowSurrogate(c)) first = output.Count;
                    output.Add(c);
                    repeatable = true;
                    continue;
                }

                if (c is '\x18' or '\x1a') // CAN, SUB execute from any ANSI state
                {
                    if (buffering) FlushCandidate();
                    candidateFlushed = false;
                    candidateInterrupted = false;
                    output.Add(c);
                    state = State.Ground;
                    repeatable = false;
                    if (first == Deferred && Safe) first = output.Count;
                    continue;
                }

                if (c is >= '\u0080' and <= '\u009f')
                {
                    if (acceptC1 == null)
                    {
                        if (buffering) FlushCandidate();
                        candidateFlushed = false;
                        candidateInterrupted = false;
                        output.Add(c);
                        EnterOpaque(unknownC1: true);
                        continue;
                    }
                    if (acceptC1 == false)
                    {
                        if (buffering) BufferChar(c, ref commandStart);
                        else output.Add(c);
                        continue;
                    }
                    char sevenBit = (char)(c - 0x40);
                    if (sevenBit == '[')
                    {
                        StartCandidate(c, ref commandStart);
                        state = State.Csi;
                        intermediate = '\0';
                        csi.Start();
                        continue;
                    }
                    if (buffering) FlushCandidate();
                    candidateFlushed = false;
                    candidateInterrupted = false;
                    commandStart = state == State.Ground ? output.Count : Superseded;
                    output.Add(c);
                    BeginEscape();
                    DispatchEscape(sevenBit);
                    if (first == Deferred && Safe) first = output.Count;
                    continue;
                }

                if (c == '\x1b')
                {
                    StartCandidate(c, ref commandStart);
                    BeginEscape();
                    continue;
                }

                if (state == State.Osc && c == '\a')
                {
                    output.Add(c);
                    state = State.Ground;
                    repeatable = false;
                    if (first == Deferred && Safe) first = output.Count;
                    continue;
                }

                if (c < ' ' || c == '\x7f')
                {
                    if (buffering) BufferChar(c, ref commandStart);
                    else
                    {
                        output.Add(c);
                        if (state == State.Ground) repeatable = false;
                        if (first == Deferred && Safe) first = output.Count;
                    }
                    continue;
                }

                switch (state)
                {
                    case State.Escape:
                        if (c is >= ' ' and <= '/')
                        {
                            intermediate = intermediate == '\0' ? c : '\uffff';
                            if (buffering) FlushCandidate();
                            candidateFlushed = false;
                            candidateInterrupted = false;
                            output.Add(c);
                            break;
                        }
                        if (intermediate == '\0' && c == '[')
                        {
                            state = State.Csi;
                            csi.Start();
                            if (buffering) BufferChar(c, ref commandStart);
                            else output.Add(c);
                            break;
                        }
                        bool ris = intermediate == '\0' && c == 'c';
                        if (ris && first == Deferred) first = candidateFlushed ? Superseded : commandStart;
                        if (buffering) FlushCandidate();
                        candidateFlushed = false;
                        candidateInterrupted = false;
                        output.Add(c);
                        DispatchEscape(c);
                        if (first == Deferred && Safe) first = output.Count;
                        break;

                    case State.Csi:
                        if (c < '@')
                        {
                            csi.Collect(c);
                            if (buffering)
                            {
                                BufferChar(c, ref commandStart);
                                if (buffering && !csi.CanBeResizeCandidate) FlushCandidate();
                            }
                            else output.Add(c);
                            break;
                        }
                        if (csi.IsWindowResize(c))
                        {
                            modified = true;
                            DropCandidate(emitCan: candidateInterrupted || candidateFlushed);
                            state = State.Ground;
                            if (first == Deferred && Safe) first = output.Count;
                            break;
                        }
                        if (csi.HasDeccolmEnable(c))
                        {
                            modified = true;
                            bool hasRemaining = csi.TryFormatWithoutDeccolm(out string rewritten);
                            if (csi.SetsBlink(c) && first == Deferred)
                                first = candidateFlushed ? Superseded : commandStart;
                            bool needCan = candidateFlushed || (candidateInterrupted && (!hasRemaining || CandidateHasEmbeddedC0()));
                            DropCandidate(emitCan: needCan);
                            if (hasRemaining)
                            {
                                for (int j = 0; j < rewritten.Length; ++j) output.Add(rewritten[j]);
                                repeatable = false;
                            }
                            state = State.Ground;
                            if (first == Deferred && Safe) first = output.Count;
                            break;
                        }
                        if (csi.SetsBlink(c) && first == Deferred)
                            first = candidateFlushed ? Superseded : commandStart;
                        if (buffering) FlushCandidate();
                        candidateFlushed = false;
                        candidateInterrupted = false;
                        output.Add(c);
                        if (c > '~' || csi.EntersOpaque(c))
                            EnterOpaque(unknownC1: c > '~' || csi.EntersUnknownC1Opaque(c));
                        else
                        {
                            state = State.Ground;
                            if (csi.PlainDispatch) repeatable = false;
                        }
                        if (first == Deferred && Safe) first = output.Count;
                        break;

                    default:
                        output.Add(c);
                        break;
                }
            }

            if (buffering) modified = true;
            return (modified, first);
        }

        void BeginEscape() { state = State.Escape; intermediate = '\0'; }

        void EnterOpaque(bool unknownC1)
        {
            state = State.Opaque;
            opaqueEscape = false;
            opaqueUnknownC1 = unknownC1;
        }

        void DispatchEscape(char c)
        {
            state = State.Ground;
            if (c > '~') { EnterOpaque(unknownC1: true); return; }
            if (intermediate == '\0')
            {
                state = c switch { '[' => State.Csi, ']' => State.Osc,
                    'P' or 'X' or '^' or '_' => State.String, _ => State.Ground };
                if (c == 'c') acceptC1 = false;
                if (state == State.Csi) csi.Start();
            }
            else if ((intermediate, c) is (' ', '7') or ('%', '@')) acceptC1 = true;
            else if (intermediate == '%' && c == 'G') acceptC1 = false;
            if (state == State.Ground) repeatable = false;
        }

        void StartCandidate(char c, ref int commandStart)
        {
            if (buffering) FlushCandidate();
            bool interrupted = state != State.Ground || candidateFlushed;
            buffering = true;
            candidateFlushed = false;
            candidateInterrupted = interrupted;
            commandStart = !interrupted ? output.Count : Superseded;
            candidate.Add(c);
        }

        void BufferChar(char c, ref int commandStart)
        {
            if (candidate.Count < MaxCandidateLength) { candidate.Add(c); return; }
            FlushCandidate();
            candidateFlushed = true;
            commandStart = Superseded;
            output.Add(c);
        }

        void FlushCandidate()
        {
            for (int j = 0; j < candidate.Count; ++j) output.Add(candidate[j]);
            candidate.Clear();
            buffering = false;
        }

        bool CandidateHasEmbeddedC0()
        {
            for (int j = 0; j < candidate.Count; ++j)
                if (candidate[j] < ' ' && candidate[j] != '\x1b') return true;
            return false;
        }

        void DropCandidate(bool emitCan)
        {
            bool emittedControl = false;
            if (emitCan) { output.Add('\x18'); emittedControl = true; }
            for (int j = 0; j < candidate.Count; ++j)
            {
                char ch = candidate[j];
                if (ch < ' ' && ch != '\x1b') { output.Add(ch); emittedControl = true; }
            }
            candidate.Clear();
            buffering = false;
            candidateFlushed = false;
            candidateInterrupted = false;
            if (emittedControl) repeatable = false;
        }
    }

    sealed class CsiAccumulator
    {
        enum Syntax { Start, Params, Intermediates, Uncertain }
        Syntax syntax;
        char modifier; // sole private prefix or intermediate; multiple never match our commands
        readonly int[] parameters = new int[32]; // native MAX_PARAMETER_COUNT; overflow parameters are ignored
        int index;

        public void Start() { syntax = Syntax.Start; modifier = '\0'; index = 0; parameters[0] = 0; }

        public void Collect(char c)
        {
            if (syntax == Syntax.Uncertain) return;
            if (c is >= ' ' and <= '/' || (syntax == Syntax.Start && c is >= '<' and <= '?'))
            {
                modifier = modifier == '\0' ? c : '\uffff';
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
        bool HasMode(int mode) => parameters.AsSpan(0, Count).Contains(mode);

        public bool CanBeResizeCandidate => syntax switch
        {
            Syntax.Start => true,
            Syntax.Params when modifier == '\0' => index == 0 ? parameters[0] is 0 or 8 : parameters[0] == 8,
            Syntax.Params when modifier == '?' => index < parameters.Length || HasMode(40),
            _ => false
        };

        public bool IsWindowResize(char final) =>
            PlainDispatch && modifier == '\0' && final == 't' && parameters[0] == 8;

        public bool HasDeccolmEnable(char final) =>
            PlainDispatch && modifier == '?' && final == 'h' && HasMode(40);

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

        public bool EntersOpaque(char final) => PlainDispatch && (modifier, final) switch {
            ('?', 'l') => HasMode(2), // DECRST 2: VT52
            ('*', 'z') => true, // DECINVM: arbitrary macro
            _ => false
        };
        public bool EntersUnknownC1Opaque(char final) => PlainDispatch && modifier == '*' && final == 'z';
        public bool SetsBlink(char final) => PlainDispatch && (modifier, final) switch {
            ('?', 'h' or 'l') => HasMode(12),
            (' ', 'q') => parameters[0] <= 6, // DECSCUSR uses the first parameter; omitted = user default
            _ => false
        };
    }
}
