using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Porchlight.Terminal.WinUI.SurfaceController;

namespace Porchlight.Terminal.WinUI.Tests;

internal sealed class ScriptedCompositionPlatform : ICompositionPlatform
{
    internal Context Current { get; private set; } = null!;
    private int sessionDepth;
    internal bool InSession => sessionDepth != 0;

    internal bool Unavailable { get; set; }
    internal int Activations { get; private set; }
    internal Action? Activating { get; set; }
    public ICompositionLease? Activate(CompositionClient client)
    {
        Activations++;
        var context = Current = new(this, client);
        Activating?.Invoke();
        return Unavailable ? null : context;
    }
    public void Dispose() { }

    internal sealed class Context(ScriptedCompositionPlatform platform, CompositionClient client) : ICompositionLease
    {
        private TransitoryDocument document = new("", []);
        internal string Text => document.Text;
        internal int Deletes { get; private set; }
        internal bool Scheduled { get; private set; }
        internal int? DeleteResult { get; set; }
        internal bool IsCurrent => client.IsCurrent;
        internal void DelayedWrite() => Write();
        internal bool Disposed { get; private set; }
        internal void Start() => Scheduled |= client.StartComposition();
        internal void End() => Scheduled |= client.EndComposition();
        internal void Edit(string text, params (int, int)[] ranges)
        {
            document = new(text, ranges, new(text.Length, text.Length));
            Scheduled |= client.EndEdit();
        }

        internal void CompleteAsync()
        {
            Assert.IsTrue(Scheduled);
            Scheduled = false;
            Write();
            client.ScheduleDrain();
        }

        internal NativeMethods.TextExtent? Measure(int start, int end) => client.Measure(start, end);
        internal int LayoutChanges { get; private set; }
        public void NotifyLayoutChanged() => LayoutChanges++;
        internal int Requests { get; private set; }
        internal EditSessionResult Result { get; set; } = new(0, 0);
        public EditSessionResult RequestSynchronousEdit()
        {
            Requests++;
            if (Result.Granted) Write();
            return Result;
        }

        private void Write()
        {
            platform.sessionDepth++;
            try
            {
                client.UpdateInSession(() => document, DeletePrefix, () => Delete(Text.Length));
                // OnEndEdit can arrive after the owner write, still in a write session.
                Scheduled |= client.EndEdit(inWriteSession: true);
            }
            finally { platform.sessionDepth--; }
        }

        internal Action? Deleting { get; set; }
        private int DeletePrefix(int count) => Delete(DeleteResult ?? count);

        private int Delete(int actual)
        {
            Deleting?.Invoke();
            Deletes++;
            // Owner writes can also generate composition and edit notifications.
            Start();
            Edit(Text[Math.Max(actual, 0)..]);
            End();
            return actual;
        }

        public void Dispose()
        {
            Assert.IsFalse(platform.InSession || client.IsCurrent);
            Disposed = true;
        }
    }
}
