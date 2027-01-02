using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

public sealed class TerminalPresentationFailedEventArgs : EventArgs
{
    public bool IsDeviceLost { get; }
    public int HResult { get; }
    public string Message { get; }

    internal TerminalPresentationFailedEventArgs(bool isDeviceLost, int hresult)
    {
        IsDeviceLost = isDeviceLost;
        HResult = hresult;
        Message = isDeviceLost ? $"Graphics device recovery failed (0x{hresult:X8})."
            : $"Terminal presentation failed (0x{hresult:X8}).";
    }
}

internal interface IPresentation
{
    event Action<ulong>? ScrollRequested;
    IDisposable RequestFrame(Action render);
    IPresentationLease Open();
}

internal interface IPresentationLease : IDisposable
{
    PresentationResult Present(SurfaceHandle surface, bool force);
}

internal readonly record struct PresentationResult(Status Status, FrameOutcome Outcome, TerminalState State, int HResult, TextBasis Text);
