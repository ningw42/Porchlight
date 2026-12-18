using System.Text.Json;

namespace Porchlight.Core;

public sealed partial class CoreSession
{
    public bool SupportsCreate { get; private set; }
    (string MachineId, Task<LiveTerminal> Task)? creation;

    // Bound the whole create, not just its RPC: after an ack the placement may still be unknown.
    public Task<LiveTerminal> CreateShellAsync(string machineId, string? spaceId = null, TerminalRef? source = null)
    {
        lock (gate)
        {
            if (creation is { Task.IsCompleted: false }) return Task.FromException<LiveTerminal>(new CoreException("A shell launch is still awaiting confirmation."));
            var task = CreateShell(machineId, spaceId, source);
            creation = (machineId, task);
            return task;
        }
    }

    async Task<LiveTerminal> CreateShell(string machineId, string? spaceId, TerminalRef? source)
    {
        var snapshot = Directory;
        if (!SupportsCreate) throw new CoreException("This core does not support terminal.run.");
        if (snapshot.FindMachine(machineId) is not { Available: true } machine)
            throw new CoreException("The selected machine is no longer available.");
        var id = spaceId ?? $"sp{Guid.NewGuid():N}";
        var args = new Dictionary<string, object> { ["keep"] = true, ["no_parent"] = true };
        if (!machine.IsLocal) args["on"] = machine.Id;
        args["labels"] = new Dictionary<string, string> { [LiveTerminal.SpaceLabel] = id };
        // Follow a pane only on this machine and in the target space (or when opening a new space).
        var cwd = snapshot.On(machine).FirstOrDefault(t => t.Target == source && (spaceId == null || spaceId == t.Space.Id))?.Folder;
        if (!MachineDirectory.IsMachineFolder(cwd) && spaceId != null) cwd = snapshot.SpacesFor(machine).FirstOrDefault(s => s.Id == spaceId)?.Folder;
        var home = machine.IsLocal ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : null;
        if (!MachineDirectory.IsMachineFolder(cwd)) cwd = home;
        if (!string.IsNullOrEmpty(cwd)) args["cwd"] = cwd;

        var (reply, requested) = await RunShell(machineId, spaceId, args).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(cwd) && cwd != home && DefinitelyFailedToSpawn(reply))
        {
            // The followed folder can disappear. Retry once at home, with the same placement,
            // only when the holder definitely failed (never on a timeout or unknown outcome).
            if (string.IsNullOrEmpty(home)) args.Remove("cwd"); else args["cwd"] = home;
            (reply, requested) = await RunShell(machineId, spaceId, args).ConfigureAwait(false);
        }
        if (!reply.TryGetProperty("result", out var result)) throw new CoreException("The core did not confirm the launch. Check the machine before trying again.");
        var address = Wire.Text(result, "address");
        var target = requested.ResolveAddress(address) ?? Directory.FindMachine(machineId)?.ResolveAddress(address);
        if (target == null || snapshot.Terminals.Any(t => t.Target == target))
            throw new CoreException("The core returned an unexpected terminal address. Check the machine before trying again.");
        return await ConfirmPlacement(target, id).ConfigureAwait(false);
    }

    async Task<LiveTerminal> ConfirmPlacement(TerminalRef target, string spaceId)
    {
        var ready = new TaskCompletionSource<LiveTerminal>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            MachineDirectory snapshot;
            lock (gate)
            {
                // The reply continuation can see an intermediate placement inside an event batch.
                if (awaitingPublication) return;
                snapshot = directory;
            }
            if (!snapshot.IsAvailable(target.MachineId)) ready.TrySetException(new CoreException("The selected machine is no longer available."));
            else if (snapshot.Terminals.FirstOrDefault(t => t.Target == target && t.Space.Id == spaceId) is { } terminal)
                ready.TrySetResult(terminal);
        }
        CancellationToken token;
        lock (gate) { CheckConnected(); token = stop.Token; }
        CatalogChanged += Check;
        try
        {
            Check(); // Covers a catalog event that arrived before the RPC reply.
            // The core has acknowledged the launch. Its shell may already have exited, in
            // which case there will never be a live placement to select.
            return await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), time, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new CoreException($"herdr-core confirmed the launch of {Directory.AddressOf(target)}, but its tab could not be confirmed within 30 seconds. Check the machine before creating another shell.");
        }
        catch (OperationCanceledException) { throw new CoreException("Connection closed before the new tab appeared."); }
        finally { CatalogChanged -= Check; }
    }

    static bool DefinitelyFailedToSpawn(JsonElement reply) =>
        ErrorKind(reply) == "spawn_failed" && reply.GetProperty("error").GetProperty("message").GetString() is { Length: > 0 } message &&
        !message.Contains("the holder did not answer", StringComparison.Ordinal);

    async Task<(JsonElement Reply, Machine Requested)> RunShell(string machineId, string? spaceId, object args)
    {
        Task<JsonElement> reply;
        Machine machine;
        lock (gate)
        {
            CheckConnected();
            machine = AvailableMachine(machineId) ?? throw new CoreException("The selected machine is no longer available.");
            if (spaceId != null && !directory.SpacesFor(machine).Any(s => s.Id == spaceId))
                throw new CoreException("The selected space is no longer available.");
            reply = SendMutation("terminal.run", args);
        }
        try { return (await reply.ConfigureAwait(false), machine); }
        catch (OperationCanceledException)
        {
            throw new CoreException("Connection closed before the shell launch was confirmed.");
        }
    }
}
