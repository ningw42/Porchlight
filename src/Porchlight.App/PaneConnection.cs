using System.Text;
using Microsoft.Terminal.TerminalConnection;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Windows.Foundation;
using Windows.Foundation.Collections;

namespace Porchlight.App;

// One native control owns one attachment, never the gateway or the program.
internal sealed partial class PaneConnection : ITerminalConnection
{
    [ThreadStatic] static PaneConnection? dispatching;
    readonly CoreSession session;
    readonly TerminalRef target;
    readonly AttachmentRole role;
    readonly CursorBlinkStream output;

    readonly object gate = new();
    readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<SessionEnd> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TerminalAttachment? attachment;
    bool releasing, covered, hidden;
    volatile bool awaitingExit;
    (int Rows, int Cols) sent;
    int rows = 30, cols = 80;

    internal PaneConnection(CoreSession session, TerminalRef target, AttachmentRole role, TerminalOptions initial)
    {
        this.session = session; this.target = target; this.role = role;
        output = new(Render, initial.Blink);
    }

    internal Task<bool> Ready => ready.Task;
    internal bool Retiring
    {
        get { lock (gate) return releasing || attachment is { Detaching: true } or { Completion.IsCompleted: true }; }
    }
    internal Task<SessionEnd> Completion => ended.Task;
    public Guid SessionId { get; } = Guid.NewGuid();
    public ConnectionState State { get; private set; } = ConnectionState.NotConnected;
    public event TypedEventHandler<ITerminalConnection, object>? StateChanged;
    public event TerminalOutputHandler? TerminalOutput;
    public void Initialize(ValueSet settings) { }

    public async void Start()
    {
        TerminalAttachment? stream = null;
        try
        {
            lock (gate)
            {
                if (releasing || State != ConnectionState.NotConnected) return;
                State = ConnectionState.Connecting;
                // TermControl has installed its output handler and initialized the renderer.
                // No native work runs inline here, nor can the first DATA beat the initial mode.
                _ = ObserveLocal(output.StartAsync());
                sent = (rows, cols);
                attachment = stream = session.Attach(target.Address, rows, cols, output.Render, target.MachineId, role);
            }
            bool ok = await stream.Accepted;
            lock (gate)
            {
                ok &= !releasing;
                if (ok) State = ConnectionState.Connected;
            }
            if (ok) StateChanged?.Invoke(this, null!);
            ready.TrySetResult(ok);
            await Finish(await stream.Completion);
        }
        catch (Exception ex)
        {
            if (stream != null) await stream.DisposeAsync();
            await Finish(new(EndKind.Disconnected, ex is CoreException ? ex.Message : "Could not open the terminal viewer."));
        }
    }

    internal void SetCursorBlink(bool enabled) => _ = ObserveLocal(output.SetCursorBlinkAsync(enabled));

    // An optional idle paint on a retiring renderer must not end the session (or
    // throw on the UI thread). A remote render failure retires only its lease.
    static async Task ObserveLocal(Task attempt)
    {
        try { await attempt.ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    void Render(char[] chars)
    {
        lock (gate) if (releasing) return;
        var previous = dispatching; dispatching = this;
        try { (TerminalOutput ?? throw new InvalidOperationException("Renderer unavailable."))(chars); }
        finally { dispatching = previous; }
    }
    public void WriteInput(char[] data)
    {
        // Covered controls still owe their programs synchronous VT replies, never keystrokes.
        bool reply = ReferenceEquals(dispatching, this);
        lock (gate) if (!releasing && (!covered || reply)) attachment?.Input(Encoding.UTF8.GetBytes(data), reply);
    }
    public void Resize(uint r, uint c)
    {
        if (r is 0 or > ushort.MaxValue || c is 0 or > ushort.MaxValue) return;
        lock (gate) { rows = (int)r; cols = (int)c; SendSize(); }
    }
    internal void SetHidden(bool value)
    {
        lock (gate) { hidden = value; SendSize(); }
    }
    // Settings and DPI can change the native grid even outside layout. Publish
    // only the settled size on reveal, never claim a hidden session's grid.
    void SendSize()
    {
        if (hidden || releasing || attachment == null || sent == (rows, cols)) return;
        attachment.Resize(rows, cols);
        sent = (rows, cols);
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
        TerminalAttachment? stream;
        lock (gate)
        {
            if (releasing) return ended.Task;
            releasing = true; stream = attachment;
        }
        if (stream == null) _ = Finish(SessionEnd.LocalDetach);
        else _ = stream.DisposeAsync(); // Render already rejects new paints; Finish joins the one in flight.
        return ended.Task;
    }
    // A catalog removal alone cannot confirm a spontaneous exit. Stop native
    // delivery now but let the selected stream report its authoritative CLOSE.
    internal Task RetireForExitAsync()
    {
        awaitingExit = true;
        return output.CloseAsync();
    }
    public void Close()
    {
        if (!awaitingExit) _ = CloseAsync();
    }
    async Task Finish(SessionEnd result)
    {
        lock (gate) releasing = true;
        await output.CloseAsync(); // MainWindow may destroy the native control as soon as ended resolves.
        lock (gate)
        {
            if (State == ConnectionState.Closed) return;
            State = ConnectionState.Closed;
        }
        ready.TrySetResult(false);
        try { StateChanged?.Invoke(this, null!); }
        finally { ended.TrySetResult(result); }
    }
}
