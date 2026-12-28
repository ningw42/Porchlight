using System.Text;
using Microsoft.Terminal.TerminalConnection;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using ConnectionState = Microsoft.Terminal.TerminalConnection.ConnectionState;
using Windows.Foundation;
using Windows.Foundation.Collections;

namespace Porchlight.App;

// One native control owns one attachment, never the multiplexer or the program.
internal sealed partial class PaneConnection : ITerminalConnection
{
    [ThreadStatic] static PaneConnection? dispatching;
    readonly Func<TerminalSize, ITerminalOutput, TerminalDisplay, ITerminalAttachment> attach;
    readonly CursorBlinkStream output;

    readonly object gate = new();
    readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<AttachmentEnd> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    ITerminalAttachment? attachment;
    bool releasing, covered, hidden;
    TerminalSize size = new(30, 80), sent;
    TerminalDisplay display;

    internal PaneConnection(IMultiplexer multiplexer, TerminalSessionId target, TerminalOptions initial)
    {
        attach = (size, sink, display) => multiplexer.Attach(target, size, sink, display);
        display = initial.Scheme.ToDisplay();
        output = new(Render, initial.Blink);
    }

    internal PaneConnection(Trial trial, TerminalOptions initial)
    {
        attach = trial.Start;
        display = initial.Scheme.ToDisplay();
        output = new(Render, initial.Blink);
    }

    internal Task<bool> Ready => ready.Task;
    internal bool Retiring
    {
        get { lock (gate) return releasing || attachment?.IsEnding == true; }
    }
    internal Task<AttachmentEnd> Completion => ended.Task;
    public Guid SessionId { get; } = Guid.NewGuid();
    public ConnectionState State { get; private set; } = ConnectionState.NotConnected;
    public event TypedEventHandler<ITerminalConnection, object>? StateChanged;
    public event TerminalOutputHandler? TerminalOutput;
    public void Initialize(ValueSet settings) { }

    public async void Start()
    {
        ITerminalAttachment stream;
        lock (gate)
        {
            if (releasing || State != ConnectionState.NotConnected) return;
            State = ConnectionState.Connecting;
            // TermControl has installed its output handler and initialized the renderer.
            // No native work runs inline here, and the initial mode precedes the first terminal output.
            _ = ObserveLocal(output.StartAsync());
            sent = size;
            attachment = stream = attach(size, new Utf8TerminalOutput(output), display);
        }
        bool ok = await stream.Ready;
        lock (gate)
        {
            ok &= !releasing;
            if (ok) State = ConnectionState.Connected;
        }
        if (ok) NotifyStateChanged();
        ready.TrySetResult(ok);
        await Finish(await stream.Completion);
    }

    // A native observer cannot change the attachment's result or prevent teardown.
    void NotifyStateChanged()
    {
        try { StateChanged?.Invoke(this, null!); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    internal void SetCursorBlink(bool enabled) => _ = ObserveLocal(output.SetCursorBlinkAsync(enabled));

    // An optional idle paint on a retiring renderer must not end the session (or
    // throw on the UI thread). A remote render failure retires only its attachment.
    static async Task ObserveLocal(Task attempt)
    {
        try { await attempt.ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    void Render(char[] chars)
    {
        // The attachment revokes unread bytes. A confirmed exit may still be draining
        // after the view starts retiring; the native control stays alive until Finish.
        var previous = dispatching; dispatching = this;
        try { (TerminalOutput ?? throw new InvalidOperationException("Renderer unavailable."))(chars); }
        finally { dispatching = previous; }
    }
    public void WriteInput(char[] data)
    {
        // Covered controls still owe their programs synchronous VT replies, never keystrokes.
        bool reply = ReferenceEquals(dispatching, this);
        lock (gate)
        {
            if (releasing || attachment == null) return;
            if (reply) attachment.SendAutomaticReply(Encoding.UTF8.GetBytes(data));
            else if (!covered && !hidden) attachment.SendInput(Encoding.UTF8.GetBytes(data));
        }
    }
    internal void UpdateDisplay(TerminalDisplay next)
    {
        lock (gate)
        {
            if (releasing) return;
            display = next;
            attachment?.UpdateDisplay(next);
        }
    }

    public void Resize(uint r, uint c)
    {
        if (r is 0 or > ushort.MaxValue || c is 0 or > ushort.MaxValue) return;
        lock (gate) { size = new((int)r, (int)c); SendSize(); }
    }
    internal void SetHidden(bool value)
    {
        lock (gate) { hidden = value; SendSize(); }
    }
    // Settings and DPI can change the native grid even outside layout. Publish
    // only the settled size on reveal; never let a hidden view claim the session’s grid.
    void SendSize()
    {
        if (hidden || releasing || attachment == null || sent == size) return;
        attachment.Resize(size);
        sent = size;
    }
    internal void SetCovered(bool value)
    {
        lock (gate)
        {
            covered = value;
            if (covered && !releasing) attachment?.Focus(false);
        }
    }
    internal void Focus(bool focused) { lock (gate) if (!releasing && !covered) attachment?.Focus(focused); }

    internal Task CloseAsync()
    {
        ITerminalAttachment? stream;
        lock (gate)
        {
            if (releasing) return ended.Task;
            releasing = true; stream = attachment;
        }
        if (stream == null) _ = Finish(new(AttachmentEndKind.Detached, null));
        else _ = stream.DisposeAsync();
        return ended.Task;
    }
    public void Close() => _ = CloseAsync();
    async Task Finish(AttachmentEnd result)
    {
        lock (gate) releasing = true;
        await output.CloseAsync(); // MainWindow may destroy the native control as soon as ended resolves.
        lock (gate)
        {
            if (State == ConnectionState.Closed) return;
            State = ConnectionState.Closed;
        }
        ready.TrySetResult(false);
        NotifyStateChanged();
        ended.TrySetResult(result);
    }
}
