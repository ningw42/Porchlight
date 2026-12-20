using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Porchlight.Core;

namespace Porchlight.Multiplexer.HerdrCore;

public sealed record HerdrCoreLaunch(string? Pipe = null, string? Machine = null, string? Select = null);

public sealed partial class HerdrCoreMultiplexer : IMultiplexer
{
    const string InvalidCatalog = "Invalid herdr-core catalog. Reconnect to refresh the terminal list.";
    sealed record Publication(MultiplexerSnapshot Snapshot, MachineDirectory Directory, CoreSession? Session);
    readonly CancellationTokenSource stopping = new();
    readonly HerdrCoreLaunch launch;
    readonly Task startup = Task.CompletedTask;
    readonly CoreConnector? connector;
    Task? disposal;
    CoreSession? session;
    readonly ConcurrentQueue<CoreSession.CatalogState> pending = new();
    readonly object gate = new();
    volatile Publication published = new(MultiplexerSnapshot.Connecting(1), new([], []), null);
    bool failed;
    // Count queued publishers too. Core teardown joins the reader, but not watch or timer callbacks.
    int publishers = 1; // The final capture releases the initial count.
    readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MultiplexerSnapshot CurrentSnapshot => published.Snapshot;
    public event Action? SnapshotChanged;

    public ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output)
    {
        if (sessionId == default) throw new ArgumentException("Expected a terminal session.", nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfEqual(initialSize, default);
        ArgumentNullException.ThrowIfNull(output);

        if (published.Session is not { } connected) return RejectedAttachment.Disconnected;
        return TryTarget(sessionId.Value, "session") is { } target
            ? connected.Attach(target, initialSize, output)
            : RejectedAttachment.Unavailable;
    }

    static TerminalRef? TryTarget(string token, string kind) =>
        token.Split('/') is [var prefix, var machine, var local] && prefix == kind &&
        Machine.ValidId(machine) && LiveTerminal.IsLocal(local) ? new(machine, local) : null;

    [SupportedOSPlatform("windows6.0.6000")]
    public static HerdrCoreMultiplexer Open(HerdrCoreLaunch launch) => new(launch, new CoreConnector());

    internal static HerdrCoreMultiplexer Open(HerdrCoreLaunch launch, LaunchIo io, TimeProvider time) =>
        new(launch, new CoreConnector(io, time));

    HerdrCoreMultiplexer(HerdrCoreLaunch launch, CoreConnector connector)
    {
        this.launch = launch;
        this.connector = connector;
        startup = Connect(connector);
    }

    internal HerdrCoreMultiplexer(CoreSession session, HerdrCoreLaunch? launch = null)
    {
        this.launch = launch ?? new();
        Bind(session);
    }

    async Task Connect(CoreConnector connector)
    {
        try
        {
            await connector.ConnectAsync(launch.Pipe, Starting, stopping.Token, Bind).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            var message = ex is CoreException ? ex.Message : "Cannot connect to the configured gateway.";
            PublishStatus(MultiplexerSnapshot.Ended(message));
        }
    }

    void Starting() => PublishStatus(MultiplexerSnapshot.Connecting(CurrentSnapshot.Revision + 1, "Starting herdr-core…"));

    void PublishStatus(MultiplexerSnapshot snapshot)
    {
        published = new(snapshot, new([], []), null);
        Signal();
    }

    void Signal()
    {
        // An observer cannot own the connection's lifetime or prevent another observer from repainting.
        foreach (var notify in Delegate.EnumerateInvocationList(SnapshotChanged))
        {
            try { notify(); }
            catch (Exception) { System.Diagnostics.Debug.WriteLine("Multiplexer observer failed."); }
        }
    }

    void Bind(CoreSession connected)
    {
        session = connected;
        connected.SubscribeCatalog(Capture);
    }

    public ValueTask DisposeAsync()
    {
        lock (stopping) return new(disposal ??= CloseAsync());
    }

    async Task CloseAsync()
    {
        stopping.Cancel();
        await startup.ConfigureAwait(false);
        stopping.Dispose();
        if (session != null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            await drained.Task.ConfigureAwait(false);
        }
        if (connector != null) await connector.JoinWorkersAsync().ConfigureAwait(false);
    }

    Action Capture(CoreSession.CatalogState state)
    {
        if (state.EndMessage is { } message) return () => Disconnect(state.Directory, message);
        Interlocked.Increment(ref publishers);
        pending.Enqueue(state);
        return Publish;
    }

    void Disconnect(MachineDirectory directory, string message)
    {
        // The subscription is closed. Drain every live capture, but never let a watch worker
        // take the final swap and signal: Core must finish both before completing GatewayEnded.
        try
        {
            Drain();
            published = new(MultiplexerSnapshot.Ended(failed ? InvalidCatalog : message), directory, null);
            Signal();
        }
        finally { PublisherFinished(); }
    }

    void PublisherFinished()
    {
        if (Interlocked.Decrement(ref publishers) == 0) drained.SetResult();
    }

    void Publish()
    {
        try { Drain(); }
        finally { PublisherFinished(); }
    }

    void Drain()
    {
        // Capture order is Core gate order. Any worker can drain, but a slower projection
        // must never replace a newer one. Observers can re-enter without holding either gate.
        while (true)
        {
            CoreSession.CatalogState? state;
            lock (gate)
            {
                if (!pending.TryDequeue(out state)) return;
                if (failed) continue;
                try
                {
                    published = new(Project(CurrentSnapshot, state, launch), state.Directory, session);
                }
                catch (Exception)
                {
                    failed = true;
                    session!.FailCatalog(InvalidCatalog);
                    continue; // Teardown still publishes the empty directory.
                }
            }
            Signal();
            session!.CatalogPublished(state.Directory);
        }
    }
}
