using System.Runtime.InteropServices;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController
{
    private readonly ICompositionPlatform? compositionPlatform;
    private CompositionClient? composition;
    private long? unavailableGeneration;
    private ICompositionLease? compositionLease;
    private readonly Queue<Delivery> pendingDeliveries = new();
    private int editSessionDepth;
    private bool InCompositionSession => editSessionDepth != 0;
    private bool draining, compositionFault;
    private PreeditSnapshot? preedit;
    private ulong preeditRevision;
    private readonly record struct Delivery(ITerminalByteSink Target, ulong Epoch, byte[] Bytes, ChangedFlags Changed);

    // One client per transitory context. Workers invalidate its generation or
    // epoch, but only the UI thread reads or writes the document and lease.
    internal sealed class CompositionClient(SurfaceController owner, long generation, ulong epoch)
    {
        private int active;
        private bool pending, writing, interrupt;
        internal long Generation => generation;
        internal ulong Epoch => epoch;
        internal bool Active => active > 0;
        internal bool Pending => pending;
        internal bool IsCurrent => owner.IsCurrentClient(this);

        // True asks the adapter to schedule one asynchronous write session.
        internal bool StartComposition()
        {
            if (writing || !IsCurrent) return false;
            active++;
            return EndEdit();
        }

        internal bool EndComposition()
        {
            if (writing || !IsCurrent || active == 0) return false;
            return --active == 0 && EndEdit();
        }

        internal bool EndEdit(bool inWriteSession = false)
        {
            if (writing || inWriteSession || pending || !IsCurrent) return false;
            return pending = true;
        }

        // The adapter supplies operations on this document only. The write guard
        // is local: cleanup of a retired document may pump the replacement's sinks.
        internal void UpdateInSession(Func<TransitoryDocument> read, Func<int, int> deletePrefix, Action erase)
        {
            if (writing) return;
            writing = true;
            try { owner.UpdateComposition(this, read, deletePrefix, erase); }
            finally { writing = false; }
        }

        internal bool TakePendingEdit()
        {
            if (!pending) return false;
            pending = false;
            return true;
        }

        internal void Unavailable()
        {
            if (!IsCurrent) return;
            owner.unavailableGeneration = generation;
            owner.RevokeComposition(this);
            System.Diagnostics.Trace.TraceWarning("IME composition unavailable: context retired");
            ScheduleDrain();
        }

        internal bool Interrupted => interrupt;

        internal void Interrupt()
        {
            // A pending edit may include a finalized prefix. Only the granted
            // write session knows where the cancellable suffix begins.
            if (pending) interrupt = true;
            else owner.RevokeComposition(this);
        }

        internal TextExtent? Measure(int start, int end, Viewport? panel = null) => owner.MeasureComposition(this, start, end, panel);
        internal void ScheduleDrain() => owner.PostCompositionDrain();
    }

    private void PostCompositionDrain() => post(DrainComposition);

    private bool IsCurrentClient(CompositionClient client)
    {
        lock (gate) return OwnsComposition(client);
    }

    // Check identity, generation and epoch together under gate.
    private bool OwnsComposition(CompositionClient client) => composition == client && CanSend(client.Generation)
        && focus == Focus.Reported && client.Epoch == surface.ResetEpoch;

    private void UpdateComposition(CompositionClient client, Func<TransitoryDocument> read, Func<int, int> deletePrefix, Action erase)
    {
        editSessionDepth++;
        try
        {
            if (!client.IsCurrent) { erase(); return; }
            if (!client.TakePendingEdit()) return; // A synchronous request already retired it.
            var edit = CompositionNormalizer.Normalize(read(), client.Active);
            bool accepted;
            lock (gate)
            {
                accepted = OwnsComposition(client) && edit is { } value && Stage(client.Epoch, value);
                if (!accepted) RevokeCurrentClient(client);
            }
            if (!accepted) { erase(); return; }
            bool failed = edit?.Committed is { } prefix && deletePrefix(prefix.Length) != prefix.Length;
            if (failed || client.Interrupted) RevokeComposition(client);
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidCastException or InvalidOperationException)
        {
            // The CLR translates some HRESULTs (e.g. E_INVALIDARG) to managed
            // exceptions. An unreadable or partially erased context is not reusable.
            // The adapter still posts the drain for any accepted prefix.
            RevokeComposition(client);
        }
        finally { editSessionDepth--; }
    }

    private void RevokeComposition(CompositionClient client)
    {
        lock (gate) RevokeCurrentClient(client);
    }

    private void RevokeCurrentClient(CompositionClient client)
    {
        if (!OwnsComposition(client)) return;
        composition = null;
        if (preedit is not null && !compositionFault) Stage(client.Epoch, default);
    }

    // A pointer press can publish focus for its click-through report before
    // the input child is settled. Retry on GotFocus, never on each keystroke.
    internal void ConfirmKeyboardFocus()
    {
        RequireUIThread(uiThread);
        if (!HasFocus) HasFocus = true;
        else if (unavailableGeneration is not null)
        {
            unavailableGeneration = null;
            ReconcileComposition();
        }
    }

    private void ReconcileComposition()
    {
        if (compositionPlatform is null || InCompositionSession || composition?.IsCurrent == true) return;
        var previous = compositionLease;
        compositionLease = null;
        composition = null;
        previous?.Dispose();
        CompositionClient client;
        lock (gate)
        {
            ObserveInputReset();
            if (composition is not null || !CanType || focus != Focus.Reported || unavailableGeneration == inputGeneration) return;
            composition = client = new(this, inputGeneration, inputEpoch);
        }
        ICompositionLease? activated;
        int? failure = null;
        try { activated = compositionPlatform.Activate(client); }
        catch (COMException error) { activated = null; failure = error.HResult; }
        // Activation may pump focus loss and install a different context.
        if (!client.IsCurrent) activated?.Dispose();
        else if (activated is not null) compositionLease = activated;
        else
        {
            unavailableGeneration = inputGeneration;
            composition = null;
            System.Diagnostics.Trace.TraceWarning($"IME composition unavailable: status={failure?.ToString("X8") ?? "unavailable"}");
        }
    }

    // Called under gate. After native acceptance even a preview-only change
    // must have a reserved delivery slot, before deleting the prefix.
    private bool Stage(ulong epoch, NormalizedEdit edit)
    {
        pendingDeliveries.EnsureCapacity(pendingDeliveries.Count + 1);
        var status = surface.ApplyComposition(epoch, edit, out var bytes, out var result);
        if (status == Status.Faulted) compositionFault = true;
        if (status != Status.Ok) return false;
        preedit = edit.Next;
        preeditRevision = result.PreeditRevision;
        pendingDeliveries.Enqueue(new(sink!, epoch, bytes, result.Changed));
        return true;
    }

    // Null means layout is pending. A known offscreen range instead has
    // a successful, clipped empty extent from the native layout.
    private TextExtent? MeasureComposition(CompositionClient client, int start, int end, Viewport? panel)
    {
        lock (gate)
        {
            if (client.Pending || InCompositionSession || !OwnsComposition(client) || PresentedTextBasis is not { } basis ||
                basis.Viewport != viewport || (panel is not null && panel != viewport)) return null;
            return SurfaceHandle.MeasureComposition(basis, client.Epoch, preeditRevision, preedit, start, end);
        }
    }

    internal void NotifyCompositionLayout()
    {
        if (!InCompositionSession && HasCompositionClient) compositionLease?.NotifyLayoutChanged();
    }

    private void InterruptComposition()
    {
        if (composition is { } client && (client.Pending || client.Active || preedit is not null))
            client.Interrupt();
        DrainComposition();
    }

    // Ownership is independent of whether a synchronous flush was possible.
    internal bool HasCompositionClient => composition?.IsCurrent == true;
    // A known interim block can outlive the last composition notification.
    // Once a new edit is pending the old preview no longer proves ownership.
    internal bool IsComposing => composition is { } client &&
        (client.Active || (!client.Pending && preedit is not null)) && client.IsCurrent;

    private void ResetCompositionSnapshot()
    {
        preedit = null;
        preeditRevision = 0;
    }

    // Only edit sessions exclude host callbacks. During a drain, reentrant
    // keyboard events still route normally but cannot authorize a paste.
    private bool CanDispatchKeyboard => !InCompositionSession;

    private bool FlushComposition(string site, bool interrupt = false)
    {
        if (compositionPlatform is null) return true;
        if (draining || InCompositionSession) return false;
        DrainComposition();
        if (composition is not { } client) return true;
        if (compositionLease is not { } lease) return false; // Activate can reenter.
        if (client.Pending && !client.Active)
        {
            var result = lease.RequestSynchronousEdit();
            DrainComposition();
            string status = $"site={site}, active=false, pending=true, request={result.RequestHResult:X8}, " +
                $"session={result.SessionHResult?.ToString("X8") ?? "unavailable"}";
            if (!result.Granted)
            {
                System.Diagnostics.Trace.TraceWarning($"IME synchronous edit refused: {status}");
                return false;
            }
            System.Diagnostics.Trace.TraceInformation($"IME synchronous edit granted: {status}");
            if (!client.IsCurrent) return false;
        }
        if (client.Pending) return false;
        if (!interrupt || !IsComposing) return true;
        InterruptComposition();
        return composition is null || (compositionLease is not null && !composition.Pending && !IsComposing);
    }

    private void DrainComposition()
    {
        if (draining || InCompositionSession) return;
        draining = true;
        bool finished = false;
        try
        {
            do
            {
                while (pendingDeliveries.TryDequeue(out var record)) DeliverComposition(record);
                if (compositionFault)
                {
                    compositionFault = false;
                    Fault();
                }
                // A replacement activation may synchronously accept an edit.
                // Keep the same non-recursive drain until that work is published too.
                ReconcileComposition();
            } while (pendingDeliveries.Count != 0 || compositionFault);
            finished = true;
        }
        finally
        {
            draining = false;
            // A throwing sink may have pumped the next record's wakeup.
            if (!finished) post(DrainComposition);
        }
    }

    private void DeliverComposition(Delivery record)
    {
        lock (gate)
        {
            if (disposed || faulted || !ReferenceEquals(record.Target, sink) || !LiveTransport) return;
            var stamp = surface.InputStamp;
            if (stamp.Faulted) compositionFault = true;
            if (compositionFault || record.Epoch != stamp.Epoch) return;
        }
        if (record.Bytes.Length == 0) Changed(record.Changed);
        else Submit(record.Target, record.Bytes, TerminalUserInputKind.Keyboard, record.Changed);
        // An empty document can resolve a pending query without drawing a frame.
        if (record.Changed == 0) NotifyCompositionLayout();
    }
}
