namespace Porchlight.Multiplexer.HerdrCore;

// The reader collects hints while consuming a frame. Only after crediting that frame
// does it commit the sequence and compete with the timer for the request slot under gate.
internal sealed class MachineWatch(TimeProvider time, object gate, Action request)
{
    readonly HashSet<string> spentAliases = [], unrequestedAliases = [];
    // A timeout may leave the dial running. Keep its guard until a listing
    // dispatched after that reply confirms the route, even if it hasn't changed.
    HashSet<MachineId> awaitingDispatch = [], awaitingConfirmation = [];
    bool missed, refreshPending;
    ITimer? timer;
    ulong consumed;
    public bool PassivePoll { get; private set; }
    public ulong? RequestedAt { get; private set; }

    public void ObserveAlias(string alias)
    {
        if (spentAliases.Add(alias)) unrequestedAliases.Add(alias);
    }

    public void Missed() => missed = true;

    public void Start(MachineDirectory directory, ulong sequence, bool hasHolds, bool reconnecting = false)
    {
        Consumed(sequence, hasHolds);
        // The core can execute the first listing before it starts the requested dial.
        if (RequestedAt == null) Schedule(reconnecting || directory.Machines.Any(m => m.State == "connecting"));
    }

    public void Consumed(ulong sequence, bool hasHolds)
    {
        consumed = sequence;
        if (RequestedAt != null) return;
        if (!refreshPending && !missed && !hasHolds && unrequestedAliases.Count == 0) return;
        refreshPending = missed = false;
        unrequestedAliases.Clear();
        Request();
    }

    public bool ConfirmingDial(MachineId machine) => awaitingDispatch.Contains(machine) || awaitingConfirmation.Contains(machine);

    // Under gate. A command can race the reader collecting hints for an uncredited
    // frame, so only Consumed may spend those hints or advance the sequence.
    public void Refresh(MachineId? continuingDial = null)
    {
        if (continuingDial is { } machine) awaitingDispatch.Add(machine);
        if (RequestedAt == null) Request();
        else refreshPending = true;
    }

    public void Confirmed(MachineDirectory directory, bool hasHolds, bool reconnecting)
    {
        RequestedAt = null;
        awaitingConfirmation.Clear();
        // Don't let an unknown alias re-trigger its own check. Re-arm it on a passive
        // listing, except when the edge itself arrived during that poll.
        if (PassivePoll) spentAliases.IntersectWith(unrequestedAliases);
        spentAliases.RemoveWhere(alias => directory.FindAlias(alias) is { Available: true });
        unrequestedAliases.IntersectWith(spentAliases);
        Start(directory, consumed, hasHolds, reconnecting);
    }

    void Schedule(bool dialing)
    {
        int seconds = dialing ? 1 : 10;
        ITimer? scheduled = null;
        timer = scheduled = time.CreateTimer(_ => {
            // A disposed callback may already be waiting for gate.
            lock (gate) if (timer == scheduled) Request(passive: true);
        }, null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
    }

    void Request(bool passive = false)
    {
        Stop();
        PassivePoll = passive;
        (awaitingConfirmation, awaitingDispatch) = (awaitingDispatch, awaitingConfirmation);
        RequestedAt = consumed;
        request();
    }

    public void Stop() { timer?.Dispose(); timer = null; }
}
