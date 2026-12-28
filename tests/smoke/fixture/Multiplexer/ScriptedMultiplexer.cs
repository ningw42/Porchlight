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
    internal readonly TaskCompletionSource SettingsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Func<Task> ToggleSystemTheme = null!;
    internal Func<Task> DetectLaptop = null!;
    internal Func<bool, Task> HoverPicker = null!;
    readonly Dictionary<TerminalSessionId, ScriptedAttachment> attachments = [];
    (TerminalSessionId Session, AttachmentEnd Outcome)? rejection;
    TerminalSessionId? renewingSession;
    string? failure;
    int attachCalls, closeCalls, expectedCloses;
    readonly string? requestedMachine, requestedSession;

    internal ScriptedMultiplexer(string? name, string? machine, string? select)
    {
        requestedMachine = machine;
        requestedSession = select;
        worker = Task.Run(() => Run(name));
    }

    public MultiplexerSnapshot CurrentSnapshot => timeline.Current;
    public SnapshotCursor OpenCursor() => timeline.OpenCursor();
    public event Action? SnapshotChanged;

    void Publish(MultiplexerSnapshot snapshot)
    {
        timeline.Publish(snapshot);
        SnapshotChanged?.Invoke();
    }

    TerminalDisplay? launchDisplay;
    public void SetLaunchDisplay(TerminalDisplay display)
    {
        ArgumentNullException.ThrowIfNull(display);
        lock (gate) launchDisplay = display;
    }

    public ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output, TerminalDisplay? display = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(sessionId, default);
        ArgumentOutOfRangeException.ThrowIfEqual(initialSize, default);
        ArgumentNullException.ThrowIfNull(output);
        lock (gate)
        {
            attachCalls++;
            if (CurrentSnapshot.Connection == ConnectionState.Ended)
                return new ScriptedAttachment(sessionId, output, new(AttachmentEndKind.Disconnected, "Test multiplexer offline."));
            // Only a scripted renewal may replace a handle, and only after the old view detached.
            bool renewing = sessionId == renewingSession;
            bool expected = renewing
                ? attachments.TryGetValue(sessionId, out var prior) && prior.Completion is
                    { IsCompletedSuccessfully: true, Result.Kind: AttachmentEndKind.Detached }
                : !attachments.ContainsKey(sessionId);
            if (!expected || CurrentSnapshot.FindSession(sessionId) == null)
            {
                failure ??= $"Unexpected attach: {sessionId.Value}";
                return new ScriptedAttachment(sessionId, output, new(AttachmentEndKind.Unavailable, failure));
            }
            if (display?.Cell == null || display with { Cell = null } != launchDisplay)
                failure ??= "Expected resolved launch colors and measured cell pixels on attach";
            if (renewing) renewingSession = null;
            var refusal = rejection is { } scripted && sessionId == scripted.Session ? scripted.Outcome : null;
            return attachments[sessionId] = new(sessionId, output, refusal, display);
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
            if (sessionId != null && sessionId == rejection?.Session) failure ??= "Attempted to watch a rejected pane";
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

    void EnqueueAttention(AgentAttention attention)
    {
        outbox.RemoveAll(edge => edge.SessionId == attention.SessionId);
        outbox.Add(new AttentionChange.Raised(attention));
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

    sealed record Closure(TabId Tab)
    {
        public readonly TaskCompletionSource<CloseResult> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    Creation? creating;
    Closure? closing;
    readonly Dictionary<MachineId, TaskCompletionSource<ReconnectResult>> reconnecting = [];

    public Task<ReconnectResult> ReconnectMachineAsync(MachineId machineId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(machineId, default);
        lock (gate)
        {
            if (CurrentSnapshot.Connection != ConnectionState.Connected) return Task.FromResult<ReconnectResult>(new ReconnectResult.Disconnected());
            if (CurrentSnapshot.FindMachine(machineId)?.IsReconnectEligible != true || reconnecting.ContainsKey(machineId))
                return Task.FromResult<ReconnectResult>(new ReconnectResult.Failed(failure ??= "Unexpected reconnect request"));
            reconnecting[machineId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return reconnecting[machineId].Task;
        }
    }

    public Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(machineId, default);
        if (sourceSessionId is { } source) ArgumentOutOfRangeException.ThrowIfEqual(source, default);
        lock (gate)
        {
            if (CurrentSnapshot.Connection == ConnectionState.Ended) return Task.FromResult<CreateResult>(new CreateResult.Disconnected());
            if (!CurrentSnapshot.Capabilities.CanCreateSpace || CurrentSnapshot.FindMachine(machineId)?.State != MachineState.Connected || creating != null)
                return Task.FromResult<CreateResult>(new CreateResult.Failed(failure ??= "Unexpected space request"));
            if (launchDisplay == null) failure ??= "Space created before settings resolved";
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
            if (!CurrentSnapshot.Capabilities.CanCreateTab || CurrentSnapshot.FindSpace(spaceId) is not { } space ||
                CurrentSnapshot.FindMachine(space.MachineId)?.State != MachineState.Connected || creating != null)
                return Task.FromResult<CreateResult>(new CreateResult.Failed(failure ??= "Unexpected tab request"));
            if (launchDisplay == null) failure ??= "Tab created before settings resolved";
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
                return Task.FromResult<CloseResult>(new CloseResult.Failed(failure ??= "Unexpected close request"));
            closing = new(tabId);
            return closing.Reply.Task;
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

    void CompleteReconnect(MachineId target, ReconnectResult result)
    {
        Require(reconnecting.Remove(target, out var reply), $"Expected reconnect of {target.Value}");
        reply!.SetResult(result);
    }

    void CompleteClose(TabId target, CloseResult result)
    {
        Require(closing?.Tab == target, $"Expected close of {target.Value}");
        closing!.Reply.SetResult(result);
        closing = null;
    }

    public ValueTask DisposeAsync()
    {
        SettingsGate.TrySetResult();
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
        foreach (var retry in reconnecting.Values) retry.SetResult(new ReconnectResult.Disconnected());
        reconnecting.Clear();
        if (creating != null) CompleteCreation(new CreateResult.Disconnected());
        if (closing != null) CompleteClose(closing.Tab, new CloseResult.Disconnected());
        foreach (var attachment in attachments.Values) attachment.End(new(AttachmentEndKind.Disconnected, "Test multiplexer offline."));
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
            await AttachmentCompletions();
        }
    }

    async Task Drive(StreamReader reader, StreamWriter writer)
    {
        IEnumerator<(string Name, Action Apply)>? script = null;
        try
        {
            while (await reader.ReadLineAsync(stopping.Token) is { } step)
            {
                script ??= Scenario(step).GetEnumerator();
                if (!script.MoveNext() || step != script.Current.Name) throw new InvalidOperationException($"Unexpected step: {step}");
                if (step == "toggle-system-theme") await ToggleSystemTheme(); // UI callbacks need the gate.
                if (step == "detect-laptop") await DetectLaptop();
                if (step is "hover-last-result" or "hover-search") await HoverPicker(step == "hover-search");
                lock (gate)
                {
                    if (failure != null) throw new InvalidOperationException(failure);
                    script.Current.Apply();
                }
                await writer.WriteLineAsync("ok");
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            lock (gate)
            {
                if (script == null) failure ??= "Missing scenario";
                else if (script.MoveNext()) failure ??= $"Missing step: {script.Current.Name}";
            }
            await CheckShutdown();
            await writer.WriteLineAsync(failure == null ? "disposed ok" : $"disposed fail {failure}");
        }
        catch (Exception ex) { await writer.WriteLineAsync($"fail {ex.Message}"); }
        finally { script?.Dispose(); }
    }

    Task<AttachmentEnd[]> AttachmentCompletions()
    {
        lock (gate) return Task.WhenAll(attachments.Values.Select(attachment => attachment.Completion));
    }

    async Task CheckShutdown()
    {
        // Window shutdown starts DisposeAsync before retiring the attachments. Don't
        // disconnect them ourselves: their completions must prove local detach.
        try { await AttachmentCompletions().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException)
        {
            lock (gate) failure ??= "Window did not detach its attachments";
            return;
        }
        lock (gate)
        {
            if (closeCalls != expectedCloses) failure ??= "Unexpected CloseTabAsync call count";
            if (creating != null || closing != null || reconnecting.Count != 0) failure ??= "Unexpected pending operation";
            if (CurrentSnapshot.Connection != ConnectionState.Ended &&
                attachments.Values.Any(attachment => !attachment.EndedAsExpected))
                failure ??= "Unexpected attachment outcome";
        }
    }
}
