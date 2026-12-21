using System.Text.Json;

namespace Porchlight.Multiplexer.HerdrCore;

internal sealed partial class CoreSession
{
    const string MissingMachine = "The selected machine is no longer available.";
    const string MissingSpace = "The selected space is no longer available.";

    (string MachineId, Task<CreateResult> Task)? creation;

    static (string MachineId, string LocalId)? TrySpace(SpaceId id)
    {
        int slash = id.Value.IndexOf('/');
        if (slash < 1 || slash == id.Value.Length - 1) return null;
        var machine = id.Value[..slash];
        return Machine.ValidId(machine) ? (machine, id.Value[(slash + 1)..]) : null;
    }

    // Hold the slot through placement, not just the RPC. A kill has its own independent slot.
    internal Task<CreateResult> CreateShellAsync(MachineId? machine, SpaceId? space, TerminalRef? source, TerminalDisplay? display)
    {
        lock (gate)
        {
            if (Stopping) return Task.FromResult<CreateResult>(new CreateResult.Disconnected());
            if (!supportsCreate) return Failed("This core does not support terminal.run.");
            string machineId;
            string? spaceId = null;
            if (space is { } id)
            {
                if (TrySpace(id) is not { } target) return Failed(MissingSpace);
                (machineId, spaceId) = target;
            }
            else if (machine is { } owner && Machine.ValidId(owner.Value)) machineId = owner.Value;
            else return Failed(MissingMachine);

            if (creation is { Task.IsCompleted: false }) return Failed("A shell launch is still awaiting confirmation.");
            var task = CreateShell(machineId, spaceId, source, display);
            creation = (machineId, task);
            return task;
        }

        static Task<CreateResult> Failed(string message) => Task.FromResult<CreateResult>(new CreateResult.Failed(message));
    }

    async Task<CreateResult> CreateShell(string machineId, string? spaceId, TerminalRef? source, TerminalDisplay? display)
    {
        var snapshot = Directory;
        if (snapshot.FindMachine(machineId) is not { Available: true } machine)
            return new CreateResult.Failed(MissingMachine);
        var id = spaceId ?? $"sp{Guid.NewGuid():N}";
        var args = new Dictionary<string, object> { ["keep"] = true, ["no_parent"] = true };
        Wire.AddDisplay(args, display);
        if (!machine.IsLocal) args["on"] = machine.Id;
        args["labels"] = new Dictionary<string, string> { [LiveTerminal.SpaceLabel] = id };
        // Follow a pane only on this machine and in the target space (or when opening a new space).
        var cwd = snapshot.On(machine).FirstOrDefault(t => t.Target == source && (spaceId == null || spaceId == t.Space.Id))?.Folder;
        if (!MachineDirectory.IsMachineFolder(cwd) && spaceId != null) cwd = snapshot.SpacesFor(machine).FirstOrDefault(s => s.Id == spaceId)?.Folder;
        var home = machine.IsLocal ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : null;
        if (!MachineDirectory.IsMachineFolder(home)) home = null;
        if (!MachineDirectory.IsMachineFolder(cwd)) cwd = home;

        try
        {
            while (true)
            {
                if (cwd == null) args.Remove("cwd"); else args["cwd"] = cwd;
                Task<JsonElement> response;
                Machine requested;
                lock (gate)
                {
                    if (Stopping) return new CreateResult.Disconnected();
                    if (AvailableMachine(machineId) is not { } route) return new CreateResult.Failed(MissingMachine);
                    if (spaceId != null && !directory.SpacesFor(route).Any(s => s.Id == spaceId))
                        return new CreateResult.Failed(MissingSpace);
                    requested = route;
                    response = SendMutation("terminal.run", args);
                }
                var reply = await response.ConfigureAwait(false);
                lock (gate) if (Stopping) return new CreateResult.Disconnected();
                // Retry a vanished folder once, never an ambiguous launch. Revalidate the
                // immutable route on retry, but keep the original space label.
                if (cwd != home && DefinitelyFailedToSpawn(reply))
                {
                    cwd = home;
                    continue;
                }
                if (!reply.TryGetProperty("result", out var result))
                    return new CreateResult.Failed("The core did not confirm the launch. Check the machine before trying again.");
                var address = Wire.Text(result, "address");
                var target = requested.ResolveAddress(address) ?? Directory.FindMachine(machineId)?.ResolveAddress(address);
                if (target == null || snapshot.Terminals.Any(t => t.Target == target))
                    return new CreateResult.Failed("The core returned an unexpected terminal address. Check the machine before trying again.");
                return await ConfirmPlacement(target, id).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { return new CreateResult.Disconnected(); }
    }

    // Another publisher can drain a capture and still be signaling when the reader
    // returns. Only the worker that finished signaling this directory can release it.
    Action? checkPlacement;
    internal void CatalogPublished(MachineDirectory published)
    {
        lock (gate)
        {
            if (!awaitingPublication || directory != published) return;
            awaitingPublication = false;
            checkPlacement?.Invoke();
        }
    }

    async Task<CreateResult> ConfirmPlacement(TerminalRef target, string spaceId)
    {
        var ready = new TaskCompletionSource<CreateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() // Under gate, including the event-first check below.
        {
            if (awaitingPublication || Stopping) return;
            if (!directory.IsAvailable(target.MachineId)) ready.TrySetResult(new CreateResult.Failed(MissingMachine));
            else if (directory.Terminals.Any(t => t.Target == target && t.Space.Id == spaceId))
                ready.TrySetResult(new CreateResult.Created(
                    HerdrCoreMultiplexer.SpaceIdOf(new(target.MachineId), spaceId), HerdrCoreMultiplexer.TabIdOf(target)));
        }
        CancellationToken token;
        lock (gate)
        {
            if (Stopping) return new CreateResult.Disconnected();
            token = stop.Token;
            checkPlacement = Check;
            Check();
        }
        try
        {
            return await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), time, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (gate) if (Stopping) return new CreateResult.Disconnected();
            return new CreateResult.Failed($"herdr-core confirmed the launch of {Directory.AddressOf(target)}, but its tab could not be confirmed within 30 seconds. Check the machine before creating another shell.");
        }
        finally { lock (gate) checkPlacement = null; }
    }

    static bool DefinitelyFailedToSpawn(JsonElement reply) =>
        ErrorKind(reply) == "spawn_failed" && Wire.Text(reply.GetProperty("error"), "message") is { } message &&
        !message.Contains("the holder did not answer", StringComparison.Ordinal);
}
