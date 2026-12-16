namespace Porchlight.Core;

/// Adds one-shot renderer-local cursor blink edits at safe VT boundaries.
/// Start after the renderer is installed, before giving Render to the attachment reader.
/// A plain-text prompt may defer a blink request: the program can still repeat its last graphic (REP).
/// An explicit program blink mode or cursor style takes precedence at dispatch.
public sealed class CursorBlinkStream(Action<char[]> render, bool? initialCursorBlink)
{
    readonly Boundary boundary = new();
    // Only the lease renderer and the idle worker take the writer. A UI/native callback can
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
        writer.Wait(); // The attachment credits this chunk only after the callback returns.
        try
        {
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

    // Tracks VT framing, REP safety and program cursor choices, not screen state.
    sealed class Boundary
    {
        enum State { Ground, Escape, Csi, Osc, String, Opaque }
        State state;
        char intermediate; // sole ESC intermediate, '\0' for none, '\uffff' for multiple
        bool? acceptC1 = false;
        readonly CsiAccumulator csi = new();
        bool opaqueEscape, repeatable;
        public const int Deferred = -1;
        const int Superseded = -2;

        public bool Safe => state == State.Ground && !repeatable;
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
                    if (first == Deferred && !char.IsLowSurrogate(c)) first = i;
                    repeatable = true;
                }
                else
                {
                    if (c == '\x1b' || (acceptC1 == true && c == '\u009b'))
                        commandStart = state == State.Ground ? i : Superseded;
                    bool programChoseCursor = Step(c);
                    if (programChoseCursor && first == Deferred) first = commandStart;
                }
                if (first == Deferred && Safe) first = i + 1;
            }
            return first;
        }

        // True when a program cursor choice dispatches: insert before it or retire the older edit.
        bool Step(char c)
        {
            if (state == State.Opaque)
            {
                // Only a literal ESC < proves we are back in ANSI after VT52 or an unknown dispatch.
                if (opaqueEscape && c == '<') { state = State.Ground; acceptC1 = null; repeatable = true; }
                opaqueEscape = c == '\x1b';
                return false;
            }
            if (c is '\x18' or '\x1a') { state = State.Ground; repeatable = false; return false; }
            if (c is >= '\u0080' and <= '\u009f')
            {
                if (acceptC1 == null) { state = State.Opaque; return false; }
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
                    if (c is >= ' ' and <= '/') { intermediate = intermediate == '\0' ? c : '\uffff'; break; }
                    if (c > '~') { state = State.Opaque; break; }
                    state = State.Ground;
                    switch (intermediate, c)
                    {
                        case ('\0', '['): state = State.Csi; csi.Start(); return false;
                        case ('\0', ']'): state = State.Osc; return false;
                        case ('\0', 'P' or 'X' or '^' or '_'): state = State.String; return false;
                        case ('\0', 'c'): acceptC1 = false; repeatable = false; return true; // RIS resets the cursor too
                        case (' ', '7') or ('%', '@'): acceptC1 = true; break;
                        case ('%', 'G'): acceptC1 = false; break;
                    }
                    repeatable = false;
                    break;

                case State.Csi:
                    if (c < '@') { csi.Collect(c); break; }
                    state = c > '~' || csi.EntersOpaque(c) ? State.Opaque : State.Ground;
                    if (state == State.Ground && csi.PlainDispatch) repeatable = false;
                    return csi.SetsBlink(c);
            }
            return false;
        }

        void BeginEscape() { state = State.Escape; intermediate = '\0'; }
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
                if (c != ';') parameters[index] = Math.Min(13, parameters[index] * 10 + c - '0'); // only 0..12 matter
                else if (++index < parameters.Length) parameters[index] = 0;
            }
            else syntax = Syntax.Uncertain;
        }

        public bool PlainDispatch => syntax != Syntax.Uncertain;
        bool HasMode(int mode) => parameters.AsSpan(0, Math.Min(index + 1, parameters.Length)).Contains(mode);

        public bool EntersOpaque(char final) => PlainDispatch && (modifier, final) switch {
            ('?', 'l') => HasMode(2), // DECRST 2: VT52
            ('*', 'z') => true, // DECINVM: macro playback
            _ => false
        };

        public bool SetsBlink(char final) => PlainDispatch && (modifier, final) switch {
            ('?', 'h' or 'l') => HasMode(12),
            (' ', 'q') => parameters[0] <= 6, // DECSCUSR uses the first parameter
            _ => false
        };
    }
}
