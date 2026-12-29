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
            throw new InvalidOperationException("User input requires the UI thread.");
    }

    private bool CanPaste => !disposed && !faulted && sink is not null && !IsHidden && IsInputEnabled
        && InputMode != TerminalInputMode.Disabled && (presentation is null || viewport is not null)
        && surface.State.Phase == TerminalPhase.Live;

    private bool CanType => CanPaste && HasFocus && IsWindowActive;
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
        return text.Length != 0 && SendInput(null, Encoding.UTF8.GetBytes(text), null);
    }

    internal bool CommitPaste(string text, long generation)
        => SendInput(null, Encoding.UTF8.GetBytes(text), generation);

    private TerminalInputCoordinator? Keyboard()
    {
        RequireUIThread(uiThread);
        lock (gate)
        {
            if (!CanType) return null;
            return input ??= new(this, keyboardLayout, inputGeneration);
        }
    }

    internal bool KeyDown(KeyStroke key) => Keyboard()?.KeyDown(key) ?? false;
    internal bool KeyUp(KeyStroke key) => Keyboard()?.KeyUp(key) ?? false;
    internal bool CharacterReceived(char character, byte scanCode, bool extended = false, ushort repeatCount = 1)
        => Keyboard()?.CharacterReceived(character, scanCode, extended, repeatCount) ?? false;

    internal void SendKey(long generation, KeyEvent key, ReadOnlySpan<byte> text)
        => SendInput(key, text, generation);

    private bool SendInput(KeyEvent? key, ReadOnlySpan<byte> text, long? generation)
    {
        ITerminalByteSink target;
        byte[] encoded;
        lock (gate)
        {
            if (!CanSend(generation)) return false;
            target = sink!;
            encoded = key.HasValue
                ? surface.EncodeKey(key.Value, text, InputMode == TerminalInputMode.Win32WhenRequested)
                : surface.EncodePaste(text);
            if (encoded.Length == 0) return false;
            // Win32 and Kitty can report releases and lone modifiers even in history.
            if (key is not { Action: KeyAction.Release } && key is not { Code: PhysicalKey.ControlLeft
                or PhysicalKey.ControlRight or PhysicalKey.ShiftLeft or PhysicalKey.ShiftRight or PhysicalKey.AltLeft
                or PhysicalKey.AltRight or PhysicalKey.CapsLock or PhysicalKey.NumLock or PhysicalKey.ScrollLock })
            {
                try { Changed(surface.ScrollTo(ulong.MaxValue)); }
                catch (InvalidOperationException) when (faulted) { return false; }
            }
        }
        target.SendUserInput(encoded, key.HasValue ? TerminalUserInputKind.Keyboard : TerminalUserInputKind.Paste);
        return true;
    }
}
