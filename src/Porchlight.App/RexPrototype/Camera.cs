using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using WinRT;

namespace Porchlight.App;

// Actual window frames, not RenderTargetBitmap (which omits SwapChainPanel),
// UIA text, or an inference from the XAML Rendering event. Keep the scrollbar.
sealed class Camera : IDisposable
{
    [DllImport(TerminalHost.Library)] static extern int CaptureOnlyThisWindow(nint hwnd, out nint result);
    [DllImport(TerminalHost.Library)] static extern int ProbeView(nint host, int action, [Out] double[] info, out nint buffer);
    public static (double[] Info, string Buffer) Inspect(Border host, int action = 0)
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        var info = new double[11];
        Marshal.ThrowExceptionForHR(ProbeView(parent.ThisPtr, action, info, out var text));
        try { return (info, MarshalString.FromAbi(text)); }
        finally { MarshalString.DisposeAbi(text); }
    }

    const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;
    readonly CanvasDevice device = CanvasDevice.GetSharedDevice();
    readonly Direct3D11CaptureFramePool pool;
    readonly GraphicsCaptureSession session;
    readonly long origin;
    readonly List<(double At, byte[] Pixels)> frames = [];
    readonly int width, height;
    readonly TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Exception? error;
    int samples;
    bool closed;
    public Task Started => first.Task.WaitAsync(TimeSpan.FromSeconds(4));

    public Camera(nint hwnd, long origin)
    {
        this.origin = origin;
        Marshal.ThrowExceptionForHR(CaptureOnlyThisWindow(hwnd, out var handle));
        var item = GraphicsCaptureItem.FromAbi(handle);
        Marshal.Release(handle);
        width = item.Size.Width;
        height = item.Size.Height;
        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, Format, 5, item.Size);
        pool.FrameArrived += Frame;
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        session.MinUpdateInterval = TimeSpan.Zero;
        session.StartCapture();
    }
    void Frame(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            lock (frames)
            {
                if (closed) return;
                using var frame = sender.TryGetNextFrame();
                if (frame == null) return;
                var at = frame.SystemRelativeTime.TotalMilliseconds - origin * 1000.0 / Stopwatch.Frequency;
                using var image = CanvasBitmap.CreateFromDirect3D11Surface(device, frame.Surface);
                var bytes = image.GetPixelBytes();
                samples++;
                if (frames.Count == 0 || !bytes.AsSpan().SequenceEqual(frames[^1].Pixels))
                    frames.Add((at, bytes));
                first.TrySetResult();
            }
        }
        catch (Exception ex) { error = ex; first.TrySetException(ex); }
    }
    public async Task Save(string path, Action<string> log)
    {
        pool.FrameArrived -= Frame;
        lock (frames) { closed = true; if (error != null) throw error; }
        session.Dispose();
        log($"WGC {width}x{height}: {samples} samples, {frames.Count} changes incl. baseline; ms=" +
            string.Join(",", frames.Select(f => f.At.ToString("F1"))));
        for (int i = 0; i < frames.Count; ++i)
        {
            var frame = frames[i];
            using var bitmap = CanvasBitmap.CreateFromBytes(device, frame.Pixels, width, height, Format);
            var name = $"{i:D2}-{frame.At:F1}.png";
            await bitmap.SaveAsync(Path.Combine(path, name));
        }
    }
    public void Dispose() { session.Dispose(); pool.Dispose(); }
}
