using System.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.TextServices;
using static Porchlight.Terminal.WinUI.SurfaceController;
using static Windows.Win32.UI.TextServices.TF_CONTEXT_EDIT_CONTEXT_FLAGS;

namespace Porchlight.Terminal.WinUI;

internal readonly record struct TsfWindow(nint Input, Func<bool> HasFocus, Func<TsfLayout?> Layout);

internal sealed class WinUITsfPlatform(Func<TsfWindow?> bind) : ICompositionPlatform
{
    // CoCreateInstance returns the calling UI thread's shared manager. Balance
    // only our activation; another control may already own its focus on exit.
    internal static ITfThreadMgrEx ThreadManager() => Create<ITfThreadMgrEx>(PInvoke.CLSID_TF_ThreadMgr);
    internal static T Create<T>(Guid clsid) => (T)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true)!)!;

    public ICompositionLease? Activate(CompositionClient client)
    {
        TsfDocument? lease = null;
        try
        {
            if (bind() is not { } window) return null;
            lease = new(client, window);
            if (lease.Open(ThreadManager())) return lease;
        }
        catch (Exception error) when (ICompositionPlatform.InteropFailure(error))
        {
            Trace.TraceWarning($"IME activation failed: status={error.HResult:X8}");
        }
        // A failed SetFocus may have reentered an already pushed context.
        // Revoke even a partially activated client before terminating it.
        if (lease is not null)
        {
            client.Unavailable();
            lease.Dispose();
        }
        return null;
    }
}

// One COM identity per document. No callback looks up the current lease on the view.
internal sealed unsafe class TsfDocument(CompositionClient client, TsfWindow window) :
    ICompositionLease, ITfContextOwner, ITfContextOwnerCompositionSink, ITfTextEditSink
{
    private ITfThreadMgrEx? manager;
    private ITfDocumentMgr? document;
    private ITfContext? context;
    private uint id;
    private uint? ownerCookie, editCookie;
    private bool pushed, disposed, queued;

    // Losing the input child can precede (or outlast) XAML's LostFocus.
    // Never ignore an end notification and leave its live count stranded.
    private bool ValidateBinding()
    {
        if (disposed || !client.IsCurrent) return false;
        try
        {
            if (window.HasFocus()) return client.IsCurrent;
        }
        catch (Exception error) when (ICompositionPlatform.InteropFailure(error))
        {
            Trace.TraceWarning($"IME focus check failed: status={error.HResult:X8}");
        }
        client.Unavailable();
        return false;
    }

    internal bool Open(ITfThreadMgrEx thread)
    {
        thread.ActivateEx(out id, 0);
        manager = thread;
        thread.CreateDocumentMgr(out document);
        document.CreateContext(id, 0, this, out context, out _);
        var source = (ITfSource)context;
        source.AdviseSink(typeof(ITfContextOwner).GUID, this, out var owner);
        ownerCookie = owner;
        source.AdviseSink(typeof(ITfTextEditSink).GUID, this, out var edit);
        editCookie = edit;
        document.Push(context);
        pushed = true;
        if (!ValidateBinding()) return false;
        thread.SetFocus(document);
        thread.GetFocus(out var focused);
        return focused == document && ValidateBinding();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (context is { } retired)
        {
            if (pushed) TryCall(() => ((ITfContextOwnerCompositionServices)retired).TerminateComposition(null!));
            if (editCookie is uint edit) TryCall(() => ((ITfSource)retired).UnadviseSink(edit));
            if (ownerCookie is uint owner) TryCall(() => ((ITfSource)retired).UnadviseSink(owner));
            if (pushed) TryCall(() => document!.Pop(PInvoke.TF_POPF_ALL));
        }
        // Break the CreateContext callback cycle, even if TSF retained a sink.
        context = null;
        document = null;
        if (manager is not null) TryCall(manager.Deactivate);
        manager = null;
    }

    private static void TryCall(Action action)
    {
        try { action(); }
        catch (Exception error) when (ICompositionPlatform.InteropFailure(error))
        {
            Trace.TraceWarning($"IME notification or cleanup failed: status={error.HResult:X8}");
        }
    }

    public void OnStartComposition(ITfCompositionView composition, BOOL* ok)
    {
        *ok = ValidateBinding();
        if (*ok && client.StartComposition()) QueueUpdate();
    }

    public void OnUpdateComposition(ITfCompositionView composition, ITfRange range)
    {
        if (ValidateBinding() && client.EndEdit()) QueueUpdate();
    }

    public void OnEndComposition(ITfCompositionView composition)
    {
        if (ValidateBinding() && client.EndComposition()) QueueUpdate();
    }

    public void OnEndEdit(ITfContext sender, uint readCookie, ITfEditRecord record)
    {
        if (!ValidateBinding()) return;
        try
        {
            sender.InWriteSession(id, out var writing);
            if (!writing && !client.Pending && ChangesDocument(record) && client.EndEdit()) QueueUpdate();
        }
        catch (Exception error) when (ICompositionPlatform.InteropFailure(error))
        {
            Trace.TraceWarning($"IME edit notification failed: status={error.HResult:X8}");
            client.Unavailable();
        }
    }

    // Only invalidate offsets for the selection, text and properties read by
    // TsfEdit. An unrelated property update must not invalidate a held frame.
    private static bool ChangesDocument(ITfEditRecord record)
    {
        record.GetSelectionStatus(out var changed);
        if (changed) return true;
        Guid composing = PInvoke.GUID_PROP_COMPOSING, attribute = PInvoke.GUID_PROP_ATTRIBUTE;
        Guid** properties = stackalloc Guid*[2] { &composing, &attribute };
        record.GetTextAndPropertyUpdates(GET_TEXT_AND_PROPERTY_UPDATES_FLAGS.TF_GTP_INCL_TEXT,
            properties, 2, out var updates);
        if (updates is null) return false;
        updates.Next(1, new ITfRange[1], out uint fetched);
        return fetched != 0;
    }

    private void QueueUpdate()
    {
        if (queued) return;
        queued = true;
        var result = Request(TF_ES_ASYNC);
        if (!result.Granted)
        {
            queued = false;
            Trace.TraceWarning($"IME async edit failed: {result}");
            client.Unavailable();
        }
    }

    public EditSessionResult RequestSynchronousEdit() => Request(TF_ES_SYNC);

    private EditSessionResult Request(TF_CONTEXT_EDIT_CONTEXT_FLAGS mode)
    {
        if (!ValidateBinding() || context is null) return new(HRESULT.E_NOTIMPL, null);
        var request = context.RequestEditSession(id, new Update(this, mode == TF_ES_ASYNC),
            mode | TF_ES_READWRITE, out var session);
        return new(request, request.Failed ? null : session.Value);
    }

    private sealed class Update(TsfDocument owner, bool asynchronous) : ITfEditSession
    {
        public void DoEditSession(uint cookie)
        {
            if (asynchronous) owner.queued = false;
            owner.Apply(cookie);
        }
    }

    private void Apply(uint cookie)
    {
        if (context is not { } target) return;
        var edit = new TsfEdit(target, cookie);
        try
        {
            // The focused child can change before XAML delivers LostFocus.
            // Recheck across the COM calls that collect the document, too.
            ValidateBinding();
            client.UpdateInSession(() =>
            {
                var snapshot = edit.Read();
                ValidateBinding();
                return snapshot;
            }, edit.DeletePrefix, edit.Erase);
        }
        finally { client.ScheduleDrain(); }
    }

    public void NotifyLayoutChanged()
    {
        if (!disposed && client.IsCurrent && context is ITfContextOwnerServices services) TryCall(services.OnLayoutChange);
    }

    public HRESULT GetStatus(TS_STATUS* status)
    {
        *status = new() { dwStaticFlags = PInvoke.TS_SS_TRANSITORY };
        return HRESULT.S_OK;
    }

    public HRESULT GetWnd(HWND* hwnd)
    {
        *hwnd = ValidateBinding() ? (HWND)window.Input : default;
        return HRESULT.S_OK;
    }

    public HRESULT GetAttribute(Guid* attribute, out object value)
    {
        value = null!;
        return HRESULT.S_OK;
    }

    public HRESULT GetACPFromPoint(System.Drawing.Point* point, uint flags, out int acp)
    {
        acp = 0;
        return HRESULT.E_NOTIMPL;
    }

    public HRESULT GetTextExt(int start, int end, RECT* rect, BOOL* clipped)
    {
        *rect = default;
        *clipped = true;
        if (disposed || !client.IsCurrent || window.Layout() is not { } layout ||
            client.Measure(start, end, layout.Viewport) is not { } extent) return HRESULT.TS_E_NOLAYOUT;
        var visible = layout.VisibleExtent(extent);
        *rect = visible.Bounds;
        *clipped = visible.Clipped;
        return HRESULT.S_OK;
    }

    public HRESULT GetScreenExt(RECT* rect)
    {
        *rect = default;
        if (disposed || !client.IsCurrent || window.Layout() is not { } layout ||
            client.Measure(0, 0, layout.Viewport) is null)
            return HRESULT.TS_E_NOLAYOUT;
        *rect = layout.Screen;
        return HRESULT.S_OK;
    }
}
