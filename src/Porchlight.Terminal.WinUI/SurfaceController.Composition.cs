using System.Runtime.InteropServices;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal interface ICompositionPlatform : IDisposable
{
    ICompositionLease? Activate(SurfaceController.CompositionClient client);
}

internal readonly record struct EditSessionResult(int Request, int? Session)
{
    internal bool Granted => Request >= 0 && Session >= 0;
}

internal interface ICompositionLease : IDisposable
{
    EditSessionResult RequestSynchronousEdit();
    void NotifyLayoutChanged();
}

internal sealed partial class SurfaceController
{
    private readonly ICompositionPlatform? compositionPlatform;
    private CompositionClient? composition;
    private long? unavailableGeneration;
    private ICompositionLease? compositionLease;
    private readonly Queue<Delivery> pendingDeliveries = new();
    private bool inCompositionSession, draining, compositionFault;
    private PreeditSnapshot? preedit;
    private ulong preeditRevision;
    private readonly record struct Delivery(ITerminalByteSink Target, ulong Epoch, byte[] Bytes, ChangedFlags Changed);

    // One client per transitory context. Workers invalidate its generation or
    // epoch, but only the UI thread reads or writes the document and lease.
    internal sealed class CompositionClient(SurfaceController owner, long generation, ulong epoch)
    {
        private int active;
        private bool pending, revoked, interrupt;
        private bool Writing => owner.inCompositionSession;
        internal bool Active => active > 0;
        internal bool Pending => pending;
        internal bool IsCurrent
        {
            get
            {
                lock (owner.gate) return !revoked && owner.composition == this && owner.CanSend(generation)
                    && owner.focus == Focus.Reported && epoch == owner.surface.ResetEpoch;
            }
        }

        // True asks the adapter to schedule one asynchronous write session.
        internal bool StartComposition()
        {
            if (Writing || !IsCurrent) return false;
            active++;
            return EndEdit();
        }

        internal bool EndComposition()
        {
            if (Writing || !IsCurrent || active == 0) return false;
            return --active == 0 && EndEdit();
        }

        internal bool EndEdit(bool inWriteSession = false)
        {
            if (Writing || inWriteSession || pending || !IsCurrent) return false;
            return pending = true;
        }

        // The adapter supplies operations on the granted document only. Null
        // deletes the whole document; a prefix delete returns the actual count.
        internal void UpdateInSession(Func<TransitoryDocument> read, Func<int?, int> delete)
        {
            if (Writing) return;
            owner.inCompositionSession = true;
            try
            {
                if (!IsCurrent) { delete(null); return; }
                if (!pending) return; // A synchronous request already retired it.
                pending = false;
                var edit = CompositionNormalizer.Normalize(read(), active != 0);
                Status status;
                lock (owner.gate)
                {
                    status = !IsCurrent ? Status.Cancelled : edit is null ? Status.InvalidArgument : owner.Stage(epoch, edit.Value);
                }
                if (status != Status.Ok)
                {
                    Revoke();
                    delete(null);
                    return;
                }
                if (edit?.Committed is { } prefix && delete(prefix.Length) != prefix.Length) Revoke();
                if (interrupt) Revoke();
            }
            catch (COMException)
            {
                // An unreadable or partially erased context is not reusable.
                // The adapter still posts the drain for any accepted prefix.
                Revoke();
            }
            finally { owner.inCompositionSession = false; }
        }

        internal void Interrupt()
        {
            // An unread edit may include a finalized prefix. Only the next
            // granted write session knows where the cancellable suffix begins.
            if (pending) interrupt = true;
            else Revoke();
        }

        private void Revoke()
        {
            lock (owner.gate)
            {
                if (!IsCurrent) return;
                revoked = true;
                if (owner.preedit is not null) owner.Stage(epoch, default);
            }
        }

        internal TextExtent? Measure(int start, int end) => owner.MeasureComposition(this, epoch, start, end);
        internal void ScheduleDrain() => owner.post(owner.DrainComposition);
    }

    private void ReconcileComposition()
    {
        if (compositionPlatform is null || inCompositionSession || composition?.IsCurrent == true) return;
        var previous = compositionLease;
        compositionLease = null;
        composition = null;
        previous?.Dispose();
        CompositionClient client;
        lock (gate)
        {
            if (composition is not null || !CanType || focus != Focus.Reported || unavailableGeneration == inputGeneration) return;
            composition = client = new(this, inputGeneration, surface.ResetEpoch);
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
    private Status Stage(ulong epoch, NormalizedEdit edit)
    {
        pendingDeliveries.EnsureCapacity(pendingDeliveries.Count + 1);
        var status = surface.ApplyComposition(epoch, edit, out var bytes, out var result);
        if (status == Status.Faulted) compositionFault = true;
        if (status == Status.Ok)
        {
            preedit = edit.Next;
            preeditRevision = result.PreeditRevision;
            pendingDeliveries.Enqueue(new(sink!, epoch, bytes, result.Changed));
        }
        return status;
    }

    // Null means layout is pending. A known offscreen range instead has
    // a successful, clipped empty extent from the native layout.
    private unsafe TextExtent? MeasureComposition(CompositionClient client, ulong epoch, int start, int end)
    {
        lock (gate)
        {
            if (client.Pending || inCompositionSession || !client.IsCurrent || PresentedTextBasis is not { } basis ||
                basis.Viewport != viewport) return null;
            var next = preedit;
            fixed (char* text = next?.Text)
            fixed (PreeditClause* clauses = next?.Clauses)
            {
                Preedit preview = next is null ? default : next.Pin(text, clauses);
                return MeasureText(basis, epoch, preeditRevision, next is null ? null : &preview,
                    (uint)start, (uint)end, out var extent) == Status.Ok ? extent : null;
            }
        }
    }

    private void NotifyCompositionLayout()
    {
        if (composition?.IsCurrent == true) compositionLease?.NotifyLayoutChanged();
    }

    private void InterruptComposition()
    {
        if (composition is not { } client || (!client.Active && preedit is null)) return;
        client.Interrupt();
        DrainComposition();
    }

    // Ownership is independent of whether a synchronous flush was possible.
    internal bool HasCompositionClient => composition?.IsCurrent == true;
    // A known interim block can outlive the last composition notification.
    // Once a new edit is pending the old preview no longer proves ownership.
    internal bool IsComposing => composition is { } client &&
        (client.Active || (!client.Pending && preedit is not null)) && client.IsCurrent;

    private enum Flush { Idle, Composing, Refused, Unresolved }

    private Flush FlushComposition()
    {
        if (compositionPlatform is null) return Flush.Idle;
        if (draining || inCompositionSession) return Flush.Unresolved;
        DrainComposition();
        if (composition is not { } client) return Flush.Idle;
        if (compositionLease is not { } lease) return Flush.Unresolved; // Activate can reenter.
        if (client.Active) return Flush.Composing;
        if (!client.Pending) return preedit is null ? Flush.Idle : Flush.Composing;
        var result = lease.RequestSynchronousEdit();
        DrainComposition();
        if (!client.IsCurrent) return Flush.Unresolved;
        if (!result.Granted)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"IME synchronous edit refused: request={result.Request:X8}, session={result.Session?.ToString("X8") ?? "unavailable"}");
            return Flush.Refused;
        }
        if (client.Pending) return Flush.Unresolved;
        return client.Active || preedit is not null ? Flush.Composing : Flush.Idle;
    }

    private void DrainComposition()
    {
        if (draining || inCompositionSession) return;
        draining = true;
        try
        {
            if (compositionFault)
            {
                compositionFault = false;
                Fault();
            }
            while (pendingDeliveries.TryDequeue(out var record))
            {
                lock (gate)
                {
                    if (disposed || faulted || !ReferenceEquals(record.Target, sink) || !LiveTransport ||
                        record.Epoch != surface.ResetEpoch) continue;
                }
                if (record.Bytes.Length == 0) Changed(record.Changed);
                else Submit(record.Target, record.Bytes, TerminalUserInputKind.Keyboard, record.Changed);
            }
        }
        finally
        {
            draining = false;
            ReconcileComposition();
            // A throwing sink may have pumped the next record's wakeup.
            if (pendingDeliveries.Count != 0) post(DrainComposition);
        }
    }
}
