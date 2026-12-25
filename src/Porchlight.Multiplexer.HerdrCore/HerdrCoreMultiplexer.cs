using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace Porchlight.Multiplexer.HerdrCore;

public sealed record HerdrCoreLaunch(string? Pipe = null, string? Machine = null, string? Select = null);

public sealed partial class HerdrCoreMultiplexer : IMultiplexer
{
    const string InvalidCatalog = "Invalid herdr-core catalog. Reconnect to refresh the terminal list.";
    sealed record Publication(MultiplexerSnapshot Snapshot, CoreSession? Session);
    readonly CancellationTokenSource stopping = new();
    readonly HerdrCoreLaunch launch;
    readonly Task startup = Task.CompletedTask;
    readonly CoreConnector? connector;
    Task? disposal;
    volatile CoreSession? session;
    readonly ConcurrentQueue<CoreSession.CatalogState> pending = new();
    readonly object gate = new();
    static readonly MultiplexerSnapshot Initial = MultiplexerSnapshot.Connecting(1);
    readonly SnapshotTimeline timeline = new(Initial);
    volatile Publication published = new(Initial, null);
    bool failed;
    // Count queued publishers too. Core teardown joins the reader, but not watch or timer callbacks.
    int publishers = 1; // The final capture releases the initial count.
    readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MultiplexerSnapshot CurrentSnapshot => published.Snapshot;
    public SnapshotCursor OpenCursor() => timeline.OpenCursor();
    public event Action? SnapshotChanged;

    // A cursor may see a freshly linked node before the paired publication swaps.
    // Commands must use the session from at least that revision, never the old one.
    Publication ForCommand()
    {
        // Disposal can start in the first live signal, before startup returns
        // and CloseAsync can stop the session. Suppress every command immediately.
        lock (gate) return stopping.IsCancellationRequested ? published with { Session = null } : published;
    }

    async ValueTask<CoreSession?> SessionForMutationAsync()
    {
        var current = ForCommand();
        // Ended is visible before its signal returns. Before Bind, Connect owns
        // that signal; after Bind, Core finishes it before completing GatewayEnded.
        if (current.Session != null || current.Snapshot.Connection == ConnectionState.Connecting) return current.Session;
        await (session?.GatewayEnded ?? startup).ConfigureAwait(false);
        return null;
    }

    public void Watch(TerminalSessionId? sessionId)
    {
        if (sessionId == default(TerminalSessionId)) throw new ArgumentException("Expected a terminal session.", nameof(sessionId));
        ForCommand().Session?.Watch(sessionId is { } id ? TryTarget(id.Value, "session") : null);
    }

    public ImmutableArray<AttentionChange> DrainAttention()
    {
        // Unlike the live command target, the bound session retains final retractions after Ended.
        var changes = session?.DrainAttention();
        return changes is { Length: > 0 } ? [.. changes.Select(ProjectChange)] : [];
    }

    public Task<ReconnectResult> ReconnectMachineAsync(MachineId machineId)
    {
        if (machineId == default) throw new ArgumentException("Expected a machine.", nameof(machineId));
        return ReconnectMachine(machineId);
    }

    async Task<ReconnectResult> ReconnectMachine(MachineId machineId)
    {
        var connected = await SessionForMutationAsync().ConfigureAwait(false);
        if (connected == null) return new ReconnectResult.Disconnected();
        var result = await connected.ReconnectMachineAsync(machineId).ConfigureAwait(false);
        if (result is ReconnectResult.Disconnected) await connected.GatewayEnded.ConfigureAwait(false);
        return result;
    }

    public Task<CloseResult> CloseTabAsync(TabId tabId)
    {
        if (tabId == default) throw new ArgumentException("Expected a tab.", nameof(tabId));
        return CloseTab(tabId);
    }

    async Task<CloseResult> CloseTab(TabId tabId)
    {
        var connected = await SessionForMutationAsync().ConfigureAwait(false);
        if (connected == null) return new CloseResult.Disconnected();
        var result = await connected.CloseTerminalAsync(TryTarget(tabId.Value, "tab")).ConfigureAwait(false);
        if (result is CloseResult.Disconnected) await connected.GatewayEnded.ConfigureAwait(false);
        return result;
    }

    public ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output, TerminalDisplay? display = null)
    {
        if (sessionId == default) throw new ArgumentException("Expected a terminal session.", nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfEqual(initialSize, default);
        ArgumentNullException.ThrowIfNull(output);

        if (ForCommand().Session is not { } connected) return RejectedAttachment.Disconnected;
        return connected.Attach(TryTarget(sessionId.Value, "session"), initialSize, output, display);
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
        lock (gate) PublishSnapshot(new(snapshot, null));
        Signal();
    }

    // Under gate. Make the revision reachable before exposing the paired command target.
    void PublishSnapshot(Publication next)
    {
        timeline.Publish(next.Snapshot);
        published = next;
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
        // Only the final publisher can signal Ended. Core waits for it before completing GatewayEnded.
        if (state.EndMessage != null) return () => Publish(state);
        Interlocked.Increment(ref publishers);
        pending.Enqueue(state);
        return () => Publish(null);
    }

    void Publish(CoreSession.CatalogState? final)
    {
        try { Drain(final); }
        finally
        {
            if (Interlocked.Decrement(ref publishers) == 0) drained.SetResult();
        }
    }

    void Drain(CoreSession.CatalogState? final)
    {
        // Capture order is Core gate order. Any worker can drain, but a slower projection
        // must never replace a newer one. Observers can re-enter without holding either gate.
        while (true)
        {
            CoreSession.CatalogState? state;
            lock (gate)
            {
                if (!pending.TryDequeue(out state))
                {
                    if (final == null) return;
                    var ended = MultiplexerSnapshot.Ended(failed ? InvalidCatalog : final.EndMessage!);
                    PublishSnapshot(new(ended, null));
                    break;
                }
                if (failed) continue;
                try
                {
                    PublishSnapshot(new(Project(CurrentSnapshot, state, launch), session));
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
        Signal();
    }
}
