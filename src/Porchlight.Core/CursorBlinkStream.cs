namespace Porchlight.Core;

/// Adds one-shot renderer-local cursor blink edits at safe VT boundaries.
/// Start after the renderer is installed, before giving Render to the attachment reader.
/// A plain-text prompt may defer a blink request: the program can still repeat its last graphic (REP).
/// An explicit program blink mode or cursor style takes precedence at dispatch.
public sealed class CursorBlinkStream(Action<char[]> render, bool? initialCursorBlink)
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
                    mode = !closed && boundary.Safe ? TakePending() : null;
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
            int cut = boundary.Advance(chars);
            bool? mode;
            lock (requests)
            {
                if (closed) return;
                // A superseded edit is consumed without rendering; a deferred one stays pending.
                mode = started && cut != Boundary.Deferred ? TakePending() : null;
            }
            if (cut >= 0 && mode.HasValue) render(Insert(chars, cut, CursorBlinkMode(mode.Value)));
            else if (chars.Length != 0) render(chars);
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

        public static ulong Of(string sequence)
        {
            var id = new VtIdBuilder();
            for (int i = 0; i < sequence.Length - 1; ++i) id.AddIntermediate(sequence[i]);
            return id.Finalize(sequence[^1]);
        }
    }

    // Tracks VT framing, REP safety and program cursor choices, not screen state.
    sealed class Boundary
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
        bool vt52Escape, blinkLocked, repeatable;
        public const int Deferred = -1;
        const int Superseded = -2;

        public bool Safe => state == State.Ground && !repeatable && !blinkLocked;
        static bool Graphic(char c) => c >= ' ' && c is not (>= '\x7f' and <= '\u009f');

        public int Advance(ReadOnlySpan<char> chars)
        {
            int first = Safe ? 0 : Deferred;
            int commandStart = Superseded; // can't insert before a partial command from an earlier frame
            for (int i = 0; i < chars.Length; ++i)
            {
                char c = chars[i];
                if (state == State.Ground && Graphic(c))
                {
                    // A graphic replaces the REP cache. Insert before it, but never inside a surrogate pair.
                    if (first == Deferred && !blinkLocked && !char.IsLowSurrogate(c)) first = i;
                    repeatable = true;
                }
                else
                {
                    if (c == '\x1b' || (acceptC1 == true && c == '\u009b'))
                        commandStart = state == State.Ground ? i : Superseded;
                    bool programChoseCursor = Step(c);
                    if (programChoseCursor && first == Deferred && !blinkLocked) first = commandStart;
                }
                if (first == Deferred && Safe) first = i + 1;
            }
            return first;
        }

        // True when a program cursor choice dispatches: insert before it or retire the older edit.
        bool Step(char c)
        {
            if (state == State.Vt52) { StepVt52(c); return false; }
            if (c is '\x18' or '\x1a') { state = State.Ground; repeatable = false; return false; }
            if (c is >= '\u0080' and <= '\u009f')
            {
                if (acceptC1 == null) { blinkLocked = true; return false; }
                if (acceptC1 == false) return false;
                BeginEscape();
                c = (char)(c - 0x40); // enabled C1 dispatches as ESC + final
            }
            if (c == '\x1b') { BeginEscape(); return false; }
            if (state == State.Osc && c == '\a') state = State.Ground;
            if (c < ' ' || c == '\x7f')
            {
                if (state == State.Ground) repeatable = false;
                return false;
            }

            switch (state)
            {
                case State.Escape:
                    if (c is >= ' ' and <= '/') { escapeId.AddIntermediate(c); break; }
                    if (escapeId.IsEmpty && c == '[') { state = State.Csi; csi.Start(); break; }
                    return DispatchEscape(c);

                case State.Csi:
                    if (c < '@') { csi.Collect(c); break; }
                    ulong id = csi.Finalize(c);
                    if (csi.EntersVt52(id)) { state = State.Vt52; vt52Escape = false; }
                    else
                    {
                        state = State.Ground;
                        if (csi.InvokesMacro(id)) { blinkLocked = true; acceptC1 = null; }
                        else if (csi.PlainDispatch) repeatable = false;
                    }
                    return csi.SetsBlink(id);
            }
            return false;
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

        bool DispatchEscape(char c)
        {
            ulong id = escapeId.Finalize(c);
            state = State.Ground;
            if (escapeId.IsEmpty && c is ']' or 'P' or 'X' or '^' or '_')
            {
                state = c == ']' ? State.Osc : State.String;
                return false;
            }
            if (id == RisId) acceptC1 = false;
            else if (id == AcceptC1Id || id == Iso2022Id) acceptC1 = true;
            else if (id == Utf8Id) acceptC1 = false;
            else if (escapeId.IsEmpty && c == '<') blinkLocked = false;
            repeatable = false;
            return id == RisId;
        }
    }

    sealed class CsiAccumulator
    {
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

        public bool EntersVt52(ulong finalizedId) =>
            PlainDispatch && finalizedId == DecRstId && HasMode(2);

        public bool InvokesMacro(ulong finalizedId) =>
            PlainDispatch && finalizedId == DecInvmId;

        public bool SetsBlink(ulong finalizedId) => PlainDispatch && (
            (finalizedId == DecSetId || finalizedId == DecRstId) ? HasMode(12) :
            finalizedId == DecScusrId && parameters[0] <= 6);
    }
}
