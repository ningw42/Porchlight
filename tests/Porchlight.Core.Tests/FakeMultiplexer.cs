using System.Collections.Immutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

internal sealed class FakeMultiplexer(MultiplexerSnapshot snapshot) : IMultiplexer
{
    readonly SnapshotTimeline timeline = new(snapshot);
    public MultiplexerSnapshot CurrentSnapshot => timeline.Current;
    public WeakReference? LastCursor { get; private set; }
    public SnapshotCursor OpenCursor()
    {
        var cursor = timeline.OpenCursor();
        LastCursor = new(cursor);
        return cursor;
    }

    readonly OrderedDictionary<TerminalSessionId, AttentionChange> pending = [];
    readonly HashSet<TerminalSessionId> delivered = [];
    public TerminalSessionId? Watched { get; private set; }
    public int Drains { get; private set; }

    public void Queue(AttentionChange change)
    {
        pending.Remove(change.SessionId);
        pending.Add(change.SessionId, change);
    }

    public void Watch(TerminalSessionId? sessionId)
    {
        if (sessionId == default(TerminalSessionId)) throw new ArgumentException(nameof(sessionId));
        Watched = sessionId;
        if (sessionId is not { } id) return;
        pending.Remove(id);
        if (delivered.Contains(id)) Queue(new AttentionChange.Retracted(id));
    }

    public ImmutableArray<AttentionChange> DrainAttention()
    {
        Drains++;
        ImmutableArray<AttentionChange> batch = [.. pending.Values];
        pending.Clear();
        foreach (var change in batch)
            if (change is AttentionChange.Raised) delivered.Add(change.SessionId);
            else delivered.Remove(change.SessionId);
        return batch;
    }

    public readonly Dictionary<MachineId, TaskCompletionSource<ReconnectResult>> Reconnects = [];
    public Task<ReconnectResult> ReconnectMachineAsync(MachineId machineId)
    {
        if (machineId == default) throw new ArgumentException("Expected a machine.", nameof(machineId));
        Assert.IsFalse(Reconnects.TryGetValue(machineId, out var prior) && !prior.Task.IsCompleted);
        Reconnects[machineId] = new();
        return Reconnects[machineId].Task;
    }

    public readonly Dictionary<TabId, TaskCompletionSource<CloseResult>> Closes = [];
    public Task<CloseResult> CloseTabAsync(TabId tabId)
    {
        Assert.IsFalse(Closes.TryGetValue(tabId, out var prior) && !prior.Task.IsCompleted);
        Closes[tabId] = new();
        return Closes[tabId].Task;
    }
    public event Action? SnapshotChanged;
    public void SetLaunchDisplay(TerminalDisplay display) => throw new NotSupportedException();
    public TaskCompletionSource<CreateResult> Launch = new();
    public readonly List<(MachineId? Machine, SpaceId? Space, TerminalSessionId? Hint)> Requests = [];

    public Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null)
    {
        Requests.Add((machineId, null, sourceSessionId));
        return Launch.Task;
    }

    public Task<CreateResult> CreateTabAsync(SpaceId spaceId, TerminalSessionId? sourceSessionId = null)
    {
        Requests.Add((null, spaceId, sourceSessionId));
        return Launch.Task;
    }

    public void Publish(MultiplexerSnapshot next)
    {
        timeline.Publish(next);
        SnapshotChanged?.Invoke();
    }

    public ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output, TerminalDisplay? display = null) =>
        throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
