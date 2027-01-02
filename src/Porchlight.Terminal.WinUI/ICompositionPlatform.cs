namespace Porchlight.Terminal.WinUI;

internal interface ICompositionPlatform : IDisposable
{
    ICompositionLease? Activate(SurfaceController.CompositionClient client);
}

internal readonly record struct EditSessionResult(int RequestHResult, int? SessionHResult)
{
    internal bool Granted => RequestHResult >= 0 && SessionHResult >= 0;
}

internal interface ICompositionLease : IDisposable
{
    EditSessionResult RequestSynchronousEdit();
    void NotifyLayoutChanged();
}
