using System.Text;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController
{
    private readonly IKeyboardLayout keyboardLayout;
    // A focus change drops encoder and composition state, not a physical key
    // still held after a claimed shortcut. Only UI input touches this set.
    private readonly HashSet<int> claimedShortcuts = [];
    private TerminalInputCoordinator? input;
    private long inputGeneration;

    internal static void RequireUIThread(int uiThread)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
            throw new InvalidOperationException("Terminal view operations require the UI thread.");
    }

    private bool LiveTransport => WritableSink is not null
        && surface.State.Phase == TerminalPhase.Live;
    private bool CanPaste => CanReceiveInput && LiveTransport;
    private bool CanType => EffectiveFocus && LiveTransport;
    private bool CanSend(long? generation) => generation is long expected
        ? expected == inputGeneration && CanType
        : CanPaste;

    // Only the UI thread can change a registration. A ticket keeps its version,
    // not the delegate (which would keep the host and destination alive).
    private sealed class Registration<T> where T : EventArgs
    {
        internal EventHandler<T>? Handler { get; private set; }
        internal long Version { get; private set; }

        internal void Add(EventHandler<T>? handler)
        {
            if (handler is null) return;
            if (Handler is not null || !handler.HasSingleTarget)
                throw new InvalidOperationException("A terminal request must have a single handler.");
            Handler = handler;
        }

        internal void Remove(EventHandler<T>? handler)
        {
            if (handler is null || handler != Handler) return;
            Handler = null;
            Version++;
        }
    }

    private readonly Registration<TerminalPasteRequestedEventArgs> paste = new();
    private readonly Registration<TerminalClipboardWriteRequestedEventArgs> clipboard = new();

    internal event EventHandler<TerminalPasteRequestedEventArgs>? PasteRequested
    {
        add { RequireUIThread(uiThread); paste.Add(value); }
        remove { RequireUIThread(uiThread); paste.Remove(value); }
    }

    internal event EventHandler<TerminalClipboardWriteRequestedEventArgs>? ClipboardWriteRequested
    {
        add { RequireUIThread(uiThread); clipboard.Add(value); }
        remove { RequireUIThread(uiThread); clipboard.Remove(value); }
    }

    internal bool RequestCopy(long generation, bool shift)
    {
        if (clipboard.Handler is not { } handler) return false;
        string text;
        ChangedFlags changed;
        NativeMethods.Status status;
        lock (gate)
        {
            if (generation != inputGeneration || !EffectiveFocus || !CanInteractWithScreen) return false;
            status = surface.CopySelection(clear: !shift, out text, out changed);
        }
        // Only successful, empty captures may fall through to the interrupt.
        if (status == NativeMethods.Status.Faulted) Fault();
        if (text.Length == 0)
        {
            Changed(changed);
            return status != NativeMethods.Status.Ok;
        }
        try { handler(requestSender, new(TerminalClipboardWriteOrigin.User, text)); }
        finally { Changed(changed); }
        return true;
    }

    private void InvalidateInput()
    {
        // A worker can reset or retire the stream. Drop the entire generation
        // without touching the UI-owned coordinator or waiting for a UI tick.
        inputGeneration++;
        input = null;
    }

    internal bool RequestPaste(long generation, bool shift)
        => RequestPaste(new RequestLifetime(generation, paste.Version), shift, TerminalPasteTrigger.Keyboard);

    private bool RequestPaste(RequestLifetime lifetime, bool shift, TerminalPasteTrigger trigger)
    {
        if (paste.Handler is not { } handler || lifetime.Registration != paste.Version) return false;
        lock (gate) if (!CanSend(lifetime.Generation)) return false;
        var args = new TerminalPasteRequestedEventArgs(this, lifetime, trigger, shift);
        try { handler(requestSender, args); }
        finally { args.EndDispatch(); }
        return args.Handled;
    }

    internal bool TryPaste(string text)
    {
        RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(text);
        ObjectDisposedException.ThrowIf(disposed, this);
        return text.Length != 0 && SendInput(null, Encoding.UTF8.GetBytes(text), null).Sent;
    }

    internal bool CommitPaste(string text, RequestLifetime lifetime)
        => lifetime.Registration == paste.Version && SendInput(null, Encoding.UTF8.GetBytes(text), lifetime.Generation).Sent;

    private TerminalInputCoordinator? Keyboard(out bool canType)
    {
        RequireUIThread(uiThread);
        long generation;
        lock (gate)
        {
            canType = CanType;
            if (!canType) return EffectiveFocus && (clipboard.Handler is not null || claimedShortcuts.Count > 0)
                ? CurrentKeyboard() : null;
            if (focus == Focus.Reported) return CurrentKeyboard();
            generation = inputGeneration;
        }
        // FINISH can beat the UI dispatch. Publish layout and focus first,
        // but never carry this keystroke across a reentrant loss and regain.
        ReconcileViewState();
        lock (gate) return CanSend(generation) ? CurrentKeyboard() : null;
    }

    private TerminalInputCoordinator CurrentKeyboard() => input ??= new(this, keyboardLayout, inputGeneration, post, claimedShortcuts);

    internal bool KeyDown(KeyStroke key) => Keyboard(out var canType)?.KeyDown(key, canType) ?? false;
    internal bool KeyUp(KeyStroke key) => Keyboard(out _)?.KeyUp(key) ?? false;
    internal bool CharacterReceived(char character, byte scanCode, bool extended = false, ushort repeatCount = 1)
    {
        var keyboard = Keyboard(out var canType);
        return keyboard is not null && (canType || scanCode != 0)
            && keyboard.CharacterReceived(character, scanCode, extended, repeatCount);
    }

    internal (bool Sent, KeyOutcome Outcome) SendKey(long generation, KeyEvent key, ReadOnlySpan<byte> text)
        => SendInput(key, text, generation);

    private (bool Sent, KeyOutcome Outcome) SendInput(KeyEvent? key, ReadOnlySpan<byte> text, long? generation)
    {
        ITerminalByteSink target;
        byte[] encoded;
        var outcome = KeyOutcome.None;
        ChangedFlags changed = 0;
        lock (gate)
        {
            if (!CanSend(generation)) return default;
            target = sink!;
            try
            {
                encoded = key.HasValue
                    ? surface.EncodeKey(key.Value, text, inputMode == TerminalInputMode.Win32WhenRequested, out outcome)
                    : surface.EncodePaste(text);
                if (encoded.Length == 0) return (false, outcome);
                if (!key.HasValue || outcome.HasFlag(KeyOutcome.ScrollToBottom))
                    changed = surface.ScrollTo(ulong.MaxValue);
            }
            catch (InvalidOperationException) when (faulted) { return default; }
        }
        // The scroll notification may synchronously revoke the destination or handler.
        // Submit the committed record first and publish the scroll even if the sink throws.
        try { target.SendUserInput(encoded, key.HasValue ? TerminalUserInputKind.Keyboard : TerminalUserInputKind.Paste); }
        finally { Changed(changed); }
        return (true, outcome);
    }
}
