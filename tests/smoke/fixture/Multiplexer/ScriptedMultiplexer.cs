using System.Collections.Immutable;
using System.IO.Pipes;
using Porchlight.Multiplexer;

namespace Porchlight.App;

internal sealed partial class ScriptedMultiplexer : IMultiplexer
{
    readonly SnapshotTimeline timeline = new(MultiplexerSnapshot.Connecting(0, "Opening test catalog…"));
    readonly object gate = new();
    readonly CancellationTokenSource stopping = new();
    readonly Task worker;
    readonly Dictionary<TerminalSessionId, ScriptedAttachment> attachments = [];
    string? failure;
    int closeCalls, expectedCloses;

    internal ScriptedMultiplexer(string? name) => worker = Task.Run(() => Run(name));
    public MultiplexerSnapshot CurrentSnapshot => timeline.Current;
    public SnapshotCursor OpenCursor() => timeline.OpenCursor();
    public event Action? SnapshotChanged;

    void Publish(MultiplexerSnapshot snapshot)
    {
        timeline.Publish(snapshot);
        SnapshotChanged?.Invoke();
    }

    public ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(sessionId, default);
        ArgumentOutOfRangeException.ThrowIfEqual(initialSize, default);
        ArgumentNullException.ThrowIfNull(output);
        lock (gate)
        {
            if (CurrentSnapshot.Connection == ConnectionState.Ended)
                return new ScriptedAttachment(sessionId, output, new(AttachmentEndKind.Disconnected, "Test multiplexer offline."));
            if (CurrentSnapshot.FindSession(sessionId) == null || attachments.ContainsKey(sessionId))
            {
                failure = $"Unexpected attach: {sessionId.Value}";
                return new ScriptedAttachment(sessionId, output, new(AttachmentEndKind.Unavailable, failure));
            }
            return attachments[sessionId] = new(sessionId, output, null);
        }
    }

    readonly List<AttentionChange> outbox = [];
    readonly HashSet<TerminalSessionId> delivered = [];
    TerminalSessionId? watched;

    public void Watch(TerminalSessionId? sessionId)
    {
        if (sessionId is { } id) ArgumentOutOfRangeException.ThrowIfEqual(id, default);
        lock (gate)
        {
            if (sessionId is { } target && (CurrentSnapshot.FindPlacement(target) == null ||
                !attachments.TryGetValue(target, out var attachment) || attachment.IsEnding ||
                !attachment.Ready.IsCompletedSuccessfully || !attachment.Ready.Result)) sessionId = null;
            if (watched == sessionId) return;
            watched = sessionId;
            if (watched is not { } pane) return;
            Retract(pane);
            // Cancellation is synchronous; the script publishes the updated roster separately.
            if (delivered.Contains(pane)) SnapshotChanged?.Invoke();
        }
    }

    void Raise(TerminalSessionId id)
    {
        var pane = CurrentSnapshot.FindPlacement(id)!;
        Require(watched != id, "Unexpected watched pane");
        agents = [new(id, "Pi", AgentStatus.NeedsInput)];
        outbox.RemoveAll(edge => edge.SessionId == id);
        outbox.Add(new AttentionChange.Raised(new(id, AttentionKind.NeedsInput, null, "Pi",
            pane.Machine.DisplayName, pane.Space.DisplayName, pane.Session.Title)));
        Catalog();
    }

    void Retract(TerminalSessionId id)
    {
        outbox.RemoveAll(edge => edge.SessionId == id);
        if (delivered.Contains(id)) outbox.Add(new AttentionChange.Retracted(id));
    }

    public ImmutableArray<AttentionChange> DrainAttention()
    {
        lock (gate)
        {
            foreach (var edge in outbox)
                if (edge is AttentionChange.Raised) delivered.Add(edge.SessionId);
                else delivered.Remove(edge.SessionId);
            var batch = outbox.ToImmutableArray();
            outbox.Clear();
            return batch;
        }
    }

    sealed record Creation(MachineId? Machine, SpaceId? Space)
    {
        public readonly TaskCompletionSource<CreateResult> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    Creation? creating;
    TaskCompletionSource<CloseResult>? closing;
    TabId? closeTarget;

    public Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(machineId, default);
        if (sourceSessionId is { } source) ArgumentOutOfRangeException.ThrowIfEqual(source, default);
        lock (gate)
        {
            if (CurrentSnapshot.Connection == ConnectionState.Ended) return Task.FromResult<CreateResult>(new CreateResult.Disconnected());
            if (!CurrentSnapshot.Capabilities.CanCreateSpace || CurrentSnapshot.FindMachine(machineId)?.State != MachineState.Connected || creating != null)
                return Task.FromResult<CreateResult>(new CreateResult.Failed(failure = "Unexpected space request"));
            creating = new(machineId, null);
            return creating.Reply.Task;
        }
    }

    public Task<CreateResult> CreateTabAsync(SpaceId spaceId, TerminalSessionId? sourceSessionId = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(spaceId, default);
        if (sourceSessionId is { } source) ArgumentOutOfRangeException.ThrowIfEqual(source, default);
        lock (gate)
        {
            if (CurrentSnapshot.Connection == ConnectionState.Ended) return Task.FromResult<CreateResult>(new CreateResult.Disconnected());
            if (!CurrentSnapshot.Capabilities.CanCreateTab || spaceId != Work || creating != null)
                return Task.FromResult<CreateResult>(new CreateResult.Failed(failure = "Unexpected tab request"));
            creating = new(null, spaceId);
            return creating.Reply.Task;
        }
    }

    public Task<CloseResult> CloseTabAsync(TabId tabId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tabId, default);
        lock (gate)
        {
            closeCalls++;
            if (CurrentSnapshot.Connection == ConnectionState.Ended) return Task.FromResult<CloseResult>(new CloseResult.Disconnected());
            if (!CurrentSnapshot.Capabilities.CanCloseTab || CurrentSnapshot.FindTab(tabId) == null || closing != null)
                return Task.FromResult<CloseResult>(new CloseResult.Failed(failure = "Unexpected close request"));
            closeTarget = tabId;
            closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return closing.Task;
        }
    }

    void CompleteCreation(CreateResult result)
    {
        Require(creating != null, "No pending creation");
        if (result is CreateResult.Created(var space, var tab))
            Require(CurrentSnapshot.FindTab(tab)?.SpaceId == space, "Confirmed before placement");
        creating!.Reply.SetResult(result);
        creating = null;
    }

    void CompleteClose(TabId target, CloseResult result)
    {
        Require(closeTarget == target, $"Expected close of {target.Value}");
        closing!.SetResult(result);
        closeTarget = null;
        closing = null;
    }

    public ValueTask DisposeAsync()
    {
        stopping.Cancel();
        return new(worker);
    }

    void Disconnect()
    {
        if (CurrentSnapshot.Connection == ConnectionState.Ended) return;
        watched = null;
        outbox.RemoveAll(edge => edge is AttentionChange.Raised);
        foreach (var id in delivered) Retract(id);
        Publish(MultiplexerSnapshot.Ended("Test multiplexer offline."));
        if (creating != null) CompleteCreation(new CreateResult.Disconnected());
        if (closeTarget is { } target) CompleteClose(target, new CloseResult.Disconnected());
        foreach (var view in attachments.Values) view.End(new(AttachmentEndKind.Disconnected, "Test multiplexer offline."));
    }

    async Task Run(string? name)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(5000, stopping.Token);
            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe) { AutoFlush = true, NewLine = "\n" };
            await Drive(reader, writer);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or
            ArgumentException or UnauthorizedAccessException or NotSupportedException) { }
        finally
        {
            lock (gate) Disconnect();
            await Task.WhenAll(attachments.Values.Select(v => v.Completion));
        }
    }

    async Task Drive(StreamReader reader, StreamWriter writer)
    {
        string? first;
        try { first = await reader.ReadLineAsync(stopping.Token); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            await writer.WriteLineAsync("disposed fail Missing scenario");
            return;
        }
        if (first == null) return;
        using var script = Scenario(first).GetEnumerator();
        string? step = first;
        try
        {
            while (step != null)
            {
                if (!script.MoveNext() || step != script.Current.Name) throw new InvalidOperationException($"Unexpected step: {step}");
                lock (gate)
                {
                    if (failure != null) throw new InvalidOperationException(failure);
                    script.Current.Apply();
                }
                await writer.WriteLineAsync("ok");
                step = await reader.ReadLineAsync(stopping.Token);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            if (script.MoveNext()) failure = $"Missing step: {script.Current.Name}";
            await CheckShutdown();
            await writer.WriteLineAsync(failure == null ? "disposed ok" : $"disposed fail {failure}");
        }
        catch (Exception ex) { await writer.WriteLineAsync($"fail {ex.Message}"); }
    }

    async Task CheckShutdown()
    {
        // Window shutdown starts DisposeAsync before retiring the attachments. Don't
        // disconnect them ourselves: their completions must prove local detach.
        var completions = Task.WhenAll(attachments.Values.Select(v => v.Completion));
        try { await completions.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { failure = "Window did not detach its attachments"; return; }
        lock (gate)
        {
            if (closeCalls != expectedCloses) failure = "Unexpected CloseTabAsync call count";
            if (creating != null || closing != null) failure = "Unexpected pending operation";
            if (CurrentSnapshot.Connection != ConnectionState.Ended &&
                completions.Result.Any(e => e.Kind is not (AttachmentEndKind.Detached or AttachmentEndKind.Exited)))
                failure = "Unexpected attachment outcome";
        }
    }
}
