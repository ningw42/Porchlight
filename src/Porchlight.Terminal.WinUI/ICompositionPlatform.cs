using System.Runtime.InteropServices;

namespace Porchlight.Terminal.WinUI;

internal interface ICompositionPlatform
{
    // The CLR can translate a failed HRESULT or COM activation into a more
    // specific exception. Keep this boundary identical for both adapters.
    internal static bool InteropFailure(Exception error) => error is
        COMException or InvalidComObjectException or MarshalDirectiveException or
        ArgumentException or InvalidCastException or InvalidOperationException or
        UnauthorizedAccessException or NotImplementedException or NotSupportedException or
        IOException or TimeoutException or OperationCanceledException or
        TypeLoadException or BadImageFormatException or MemberAccessException or
        System.Reflection.TargetInvocationException or System.Security.SecurityException;

    ICompositionLease? Activate(SurfaceController.CompositionClient client);
}

internal readonly record struct EditSessionResult(int RequestHResult, int? SessionHResult)
{
    internal bool Granted => RequestHResult >= 0 && SessionHResult >= 0;
    public override string ToString() => $"request={RequestHResult:X8}, session={SessionHResult?.ToString("X8") ?? "unavailable"}";
}

internal interface ICompositionLease : IDisposable
{
    EditSessionResult RequestSynchronousEdit();
    void NotifyLayoutChanged();
}
