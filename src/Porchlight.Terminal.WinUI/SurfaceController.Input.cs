using System.Text;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController
{
    private readonly IKeyboardLayout keyboardLayout;
    private TerminalInputCoordinator? input;
    private long inputGeneration;

    internal static void RequireUIThread(int uiThread)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
            throw new InvalidOperationException("Terminal view operations require the UI thread.");
    }

    private bool LiveTransport => sink is not null && inputMode != TerminalInputMode.Disabled
        && surface.State.Phase == TerminalPhase.Live;
    private bool CanPaste => CanReceiveInput && LiveTransport;
    private bool CanType => EffectiveFocus && LiveTransport;
    private bool CanSend(long? generation) => generation is long expected
        ? expected == inputGeneration && CanType
        : CanPaste;

    internal event EventHandler<TerminalPasteRequestedEventArgs>? PasteRequested;

    private void InvalidateInput()
    {
        // A worker can reset or retire the stream. Drop the entire generation
        // without touching the UI-owned coordinator or waiting for a UI tick.
        lock (gate)
        {
            inputGeneration++;
            input = null;
        }
    }

    internal bool RequestPaste(long generation, bool shift)
    {
        TerminalPasteRequestedEventArgs args;
        lock (gate)
        {
            if (!CanSend(generation)) return false;
            args = new(this, inputGeneration, shift);
        }
        PasteRequested?.Invoke(this, args);
        return args.Handled;
    }

    internal bool TryPaste(string text)
    {
        RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(text);
        ObjectDisposedException.ThrowIf(disposed, this);
        return text.Length != 0 && SendInput(null, Encoding.UTF8.GetBytes(text), null).Sent;
    }

    internal bool CommitPaste(string text, long generation)
        => SendInput(null, Encoding.UTF8.GetBytes(text), generation).Sent;

    private TerminalInputCoordinator? Keyboard()
    {
        RequireUIThread(uiThread);
        long generation;
        lock (gate)
        {
            if (!CanType) return null;
            if (focus == Focus.Reported) return CurrentKeyboard();
            generation = inputGeneration;
        }
        // FINISH can beat the UI dispatch. Publish layout and focus first,
        // but never carry this keystroke across a reentrant loss and regain.
        ReconcileViewState();
        lock (gate) return CanSend(generation) ? CurrentKeyboard() : null;
    }

    private TerminalInputCoordinator CurrentKeyboard() => input ??= new(this, keyboardLayout, inputGeneration, post);

    internal bool KeyDown(KeyStroke key) => Keyboard()?.KeyDown(key) ?? false;
    internal bool KeyUp(KeyStroke key) => Keyboard()?.KeyUp(key) ?? false;
    internal bool CharacterReceived(char character, byte scanCode, bool extended = false, ushort repeatCount = 1)
        => Keyboard()?.CharacterReceived(character, scanCode, extended, repeatCount) ?? false;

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
        Changed(changed);
        target.SendUserInput(encoded, key.HasValue ? TerminalUserInputKind.Keyboard : TerminalUserInputKind.Paste);
        return (true, outcome);
    }
}
