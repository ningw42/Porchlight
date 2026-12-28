using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI.Tests;

internal sealed class HeadlessPresentation : IPresentation
{
    private Action? pending;
    public int ActiveLeases { get; private set; }
    public int Requests { get; private set; }
    public int Presents { get; private set; }
    public Action? OnPresent, OnDispose;
    public Queue<Status> Failures { get; } = new();
    public Action? Pending => pending;
    public bool Forced { get; private set; }
    public PresentationResult Last { get; private set; }
    public uint[] Pixels { get; private set; } = [];

    public IDisposable RequestFrame(Action render)
    {
        Assert.IsNull(pending);
        pending = render;
        Requests++;
        return new Cancellation(() => pending = null);
    }

    private sealed class Cancellation(Action cancel) : IDisposable
    {
        public void Dispose() => cancel();
    }

    public void Tick()
    {
        var callback = pending;
        Assert.IsNotNull(callback);
        pending = null;
        callback();
    }

    public IPresentationLease Open()
    {
        var lease = new HeadlessLease(this);
        ActiveLeases++;
        return lease;
    }

    private sealed class HeadlessLease(HeadlessPresentation owner) : IPresentationLease
    {
        private readonly TargetHandle target = new(TargetKind.Offscreen, Driver.Warp);

        public unsafe PresentationResult Present(SurfaceHandle surface, bool force)
        {
            owner.Presents++;
            owner.Forced = force;
            owner.OnPresent?.Invoke();
            if (owner.Failures.TryDequeue(out var status))
                return new(status, FrameOutcome.Unchanged, surface.State, unchecked((int)0x80004005));
            owner.Last = target.Draw(surface, force, out var bind);
            Assert.AreEqual(0, bind);
            if (owner.Last.Outcome == FrameOutcome.Drawn)
            {
                Assert.AreEqual(Status.BufferTooSmall, ReadBgra(target, null, 0, 0, out var size));
                owner.Pixels = new uint[size / 4];
                fixed (uint* p = owner.Pixels)
                    Assert.AreEqual(Status.Ok, ReadBgra(target, (byte*)p, size, 0, out _));
            }
            return owner.Last;
        }

        public void Dispose()
        {
            owner.OnDispose?.Invoke();
            target.Dispose();
            owner.ActiveLeases--;
        }
    }
}
