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
    private ulong inputEpoch;

    // RIS can complete under the native lock before the writer has returned
    // to managed code. A late notification must not retire newer presses.
    private void ObserveInputReset()
    {
        if (disposed || faulted) return;
        var epoch = surface.ResetEpoch;
        if (inputEpoch == epoch) return;
        inputEpoch = epoch;
        InvalidateScreen();
    }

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
            Version++;
        }

        internal bool Remove(EventHandler<T>? handler)
        {
            if (handler is null || handler != Handler) return false;
            Handler = null;
            Version++;
            return true;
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
        add { RequireUIThread(uiThread); clipboard.Add(value); UpdateProgramWrites(); }
        remove { RequireUIThread(uiThread); if (clipboard.Remove(value)) UpdateProgramWrites(); }
    }

    internal bool AllowOsc52ClipboardWrite
    {
        get;
        set
        {
            RequireUIThread(uiThread);
            field = value;
            UpdateProgramWrites();
        }
    }

    // Native focus and live phase change under the surface lock, including
    // adoption with a live suffix. Configure only the host-side prerequisites.
    private void UpdateProgramWrites()
    {
        lock (gate)
            if (!disposed) surface.AllowProgramWrites(!faulted && AllowOsc52ClipboardWrite &&
                WritableSink is not null && clipboard.Handler is not null);
    }

    private void DeliverProgramWrite()
    {
        RequireUIThread(uiThread);
        if (!AllowOsc52ClipboardWrite || clipboard.Handler is not { } handler) return;
        if (pointerCopy != PointerCopy.Idle)
        {
            pointerCopy = PointerCopy.ProgramWakeup;
            return;
        }
        NativeMethods.Status status;
        NativeMethods.RequestDisposition disposition;
        string text;
        lock (gate)
        {
            if (!CanType) return;
            status = surface.TakeRequest(NativeMethods.RequestKind.ProgramWrite, out disposition, out text);
        }
        if (status == NativeMethods.Status.Faulted) Fault();
        if (status != NativeMethods.Status.Ok || disposition == NativeMethods.RequestDisposition.Absent) return;
        handler(requestSender, new(TerminalClipboardWriteOrigin.Program,
            disposition == NativeMethods.RequestDisposition.Clear ? null : text));
    }

    internal readonly record struct ShortcutState(long CopyVersion, long PasteVersion, bool PasteBlocked);

    internal bool RequestCopy(long generation, bool shift, long registration)
    {
        if (registration != clipboard.Version) return true;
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
        try
        {
            InterruptComposition();
            if (registration == clipboard.Version && generation == inputGeneration)
                handler(requestSender, new(TerminalClipboardWriteOrigin.User, text));
        }
        finally { Changed(changed); }
        return true;
    }

    private void InvalidateInput()
    {
        // A worker can reset or retire the stream. Drop the entire generation
        // without touching the UI-owned coordinator or waiting for a UI tick.
        preedit = null;
        preeditRevision = 0;
        inputGeneration++;
        input = null;
    }

    internal bool RequestPaste(long generation, bool shift, ShortcutState shortcuts)
    {
        if (shortcuts.PasteVersion != paste.Version) return true;
        if (paste.Handler is null) return false;
        if (shortcuts.PasteBlocked || composition is { Pending: true })
        {
            InterruptComposition();
            return true;
        }
        var original = composition;
        if (!RequestPaste(generation, shift, TerminalPasteTrigger.Keyboard)) return false;
        if (original == composition) InterruptComposition();
        return true;
    }

    private bool RequestPaste(long generation, bool shift, TerminalPasteTrigger trigger, PasteLifetime? staged = null)
    {
        if (paste.Handler is not { } handler) return false;
        PasteLifetime lifetime;
        lock (gate)
        {
            if (!CanSend(generation)) return false;
            lifetime = new(generation, paste.Version, surface.ResetEpoch);
            if (staged.HasValue && lifetime != staged.Value) return false;
        }
        var args = new TerminalPasteRequestedEventArgs(this, lifetime, trigger, shift);
        try { handler(requestSender, args); }
        finally { args.EndDispatch(); }
        return args.Handled;
    }

    // The controller owns the rejected bytes. The public decision is just a weak,
    // single-use identity; it cannot supply replacement text or authorize a different view.
    private sealed record PendingPaste(TerminalPasteConfirmation Decision, byte[] Text, long? Registration, ulong ResetEpoch);
    private PendingPaste? pendingPaste;

    internal TerminalPasteResult TryPaste(string text, PasteLifetime? request = null)
    {
        RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(text);
        return SendPaste(text, request);
    }

    private bool CanConfirm(PendingPaste rejected) => CanPaste
        && (rejected.Registration is null || rejected.Registration == paste.Version)
        && rejected.ResetEpoch == surface.ResetEpoch;

    internal bool IsPastePending(TerminalPasteConfirmation decision)
    {
        lock (gate) return pendingPaste?.Decision == decision && CanConfirm(pendingPaste);
    }

    internal TerminalPasteResult ConfirmPaste(TerminalPasteConfirmation decision)
    {
        try { return SendPaste(decision: decision); }
        finally { DismissPaste(decision); } // A throwing flush also consumes consent.
    }

    internal void DismissPaste(TerminalPasteConfirmation decision)
    {
        lock (gate) if (pendingPaste?.Decision == decision) pendingPaste = null;
    }

    private bool PasteEligible(PasteLifetime? request, TerminalPasteConfirmation? decision)
    {
        if (decision is not null) return pendingPaste?.Decision == decision && CanConfirm(pendingPaste);
        return CanSend(request?.Generation) && (request is not { } ticket ||
            (ticket.Registration == paste.Version && ticket.ResetEpoch == surface.ResetEpoch));
    }

    private TerminalPasteResult SendPaste(string? initialText = null, PasteLifetime? request = null,
        TerminalPasteConfirmation? decision = null)
    {
        ulong epoch;
        lock (gate)
        {
            if (!PasteEligible(request, decision)) return TerminalPasteResult.Ineligible;
            epoch = surface.ResetEpoch;
        }
        var flush = FlushComposition();
        if (flush == Flush.Composing && composition is { Pending: false })
        {
            if (decision is not null || initialText?.Length > 0) InterruptComposition();
            if (composition is not { Pending: true } && (initialText == "" || !IsComposing)) flush = Flush.Idle;
        }
        ITerminalByteSink target;
        byte[] encoded;
        ChangedFlags changed = 0;
        bool ready = false;
        lock (gate)
        {
            if (flush != Flush.Idle || !PasteEligible(request, decision) || surface.ResetEpoch != epoch)
                return TerminalPasteResult.Ineligible;
            if (initialText == "") return TerminalPasteResult.Empty;
            var text = decision is null ? Encoding.UTF8.GetBytes(initialText!) : pendingPaste!.Text;
            pendingPaste = null;
            target = sink!;
            var status = surface.EncodePaste(text, confirmed: decision is not null, out encoded);
            if (status != NativeMethods.Status.Faulted)
            {
                // A worker can deliver RIS even between the encoder's sizing and final calls.
                if (epoch != surface.ResetEpoch) return TerminalPasteResult.Ineligible;
                if (status == NativeMethods.Status.Rejected)
                {
                    pendingPaste = new(new(this), text, request?.Registration, epoch);
                    return TerminalPasteResult.Unsafe(pendingPaste.Decision);
                }
                if (encoded.Length == 0) return TerminalPasteResult.Ineligible;
                ready = surface.TryScrollToBottom(out changed);
            }
        }
        if (!ready)
        {
            Fault();
            return TerminalPasteResult.Ineligible;
        }
        Submit(target, encoded, TerminalUserInputKind.Paste, changed);
        return TerminalPasteResult.Sent;
    }

    private TerminalInputCoordinator? Keyboard(out bool canType, out Flush flush)
    {
        RequireUIThread(uiThread);
        long generation;
        flush = Flush.Idle;
        lock (gate)
        {
            ObserveInputReset();
            canType = CanType;
            if (inCompositionSession || (draining && pendingDeliveries.Count != 0 && !IsComposing)) return null;
            if (!canType) return EffectiveFocus && (clipboard.Handler is not null || claimedShortcuts.Count > 0)
                ? CurrentKeyboard() : null;
            if (focus == Focus.Reported && compositionPlatform is null) return CurrentKeyboard();
            generation = inputGeneration;
        }
        // FINISH can beat the UI dispatch. Publish layout and focus first,
        // but never carry this keystroke across a reentrant loss and regain.
        if (focus != Focus.Reported) ReconcileViewState();
        flush = FlushComposition();
        lock (gate)
        {
            ObserveInputReset();
            return CanSend(generation) ? CurrentKeyboard() : null;
        }
    }

    private TerminalInputCoordinator CurrentKeyboard() => input ??= new(this, keyboardLayout, inputGeneration, post, claimedShortcuts);

    internal bool KeyDown(KeyStroke key)
    {
        // A prefix delivery can replace even a handler with the same delegate.
        var copyVersion = clipboard.Version;
        var pasteVersion = paste.Version;
        var keyboard = Keyboard(out var canType, out var flush);
        return keyboard?.KeyDown(key, canType, new(copyVersion, pasteVersion,
            flush is Flush.Refused or Flush.Unresolved)) ?? false;
    }

    internal bool KeyUp(KeyStroke key) => Keyboard(out _, out _)?.KeyUp(key) ?? false;
    internal bool CharacterReceived(char character, byte scanCode, bool extended = false, ushort repeatCount = 1)
    {
        var keyboard = Keyboard(out var canType, out _);
        return keyboard is not null && (canType || scanCode != 0)
            && keyboard.CharacterReceived(character, scanCode, extended, repeatCount);
    }

    internal (bool Sent, KeyOutcome Outcome) SendKey(long generation, KeyEvent key, ReadOnlySpan<byte> text)
    {
        ITerminalByteSink target;
        byte[] encoded;
        var outcome = KeyOutcome.None;
        ChangedFlags changed = 0;
        lock (gate)
        {
            ObserveInputReset();
            if (!CanSend(generation)) return default;
            target = sink!;
            try
            {
                encoded = surface.EncodeKey(key, text, inputMode == TerminalInputMode.Win32WhenRequested, out outcome);
                if (encoded.Length == 0 || inputEpoch != surface.ResetEpoch) return (false, outcome);
                if (outcome.HasFlag(KeyOutcome.ScrollToBottom))
                    changed = surface.ScrollTo(ulong.MaxValue);
            }
            catch (InvalidOperationException) when (faulted) { return default; }
        }
        Submit(target, encoded, TerminalUserInputKind.Keyboard, changed);
        return (true, outcome);
    }

    private void Submit(ITerminalByteSink target, byte[] encoded, TerminalUserInputKind kind, ChangedFlags changed)
    {
        // The scroll notification may synchronously revoke the destination or handler.
        // Submit the committed record first and publish the scroll even if the sink throws.
        try { target.SendUserInput(encoded, kind); }
        finally { Changed(changed); }
    }
}
