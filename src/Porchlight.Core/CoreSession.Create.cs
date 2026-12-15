using System.Text.Json;

namespace Porchlight.Core;

public sealed partial class CoreSession
{
    public bool SupportsCreate { get; private set; }
    Task<LiveTerminal>? creation;
    string? launchMachineId, launchAddress;

    string? AwaitingPlacement(Machine machine)
    {
        lock (gate) return creation is { IsCompleted: false } && launchMachineId == machine.Id ? launchAddress : null;
    }

    // Bound the whole create, not just its RPC: after an ack the placement may still be unknown.
    public Task<LiveTerminal> CreateShellAsync(Machine machine, TerminalSpace? space, string? sourceAddress = null)
    {
        lock (gate)
        {
            if (creation is { IsCompleted: false }) return Task.FromException<LiveTerminal>(new CoreException("A shell launch is still awaiting confirmation."));
            launchMachineId = machine.Id;
            launchAddress = null;
            return creation = CreateShell(machine, space, sourceAddress);
        }
    }

    // No target space means a new space; Unassigned is an existing, intentionally unlabelled scope.
    async Task<LiveTerminal> CreateShell(Machine machine, TerminalSpace? space, string? sourceAddress)
    {
        var snapshot = Directory;
        if (!SupportsCreate) throw new CoreException("This core does not support terminal.run.");
        var id = space == null ? $"sp{Guid.NewGuid():N}" : space.Id;
        var args = new Dictionary<string, object> { ["keep"] = true, ["no_parent"] = true };
        if (!machine.IsLocal) args["on"] = machine.Id;
        if (id != null) args["labels"] = new Dictionary<string, string> { [LiveTerminal.SpaceLabel] = id };
        // Follow a pane only on this machine and in the target space (or when opening a new space).
        var cwd = snapshot.Terminals.FirstOrDefault(t => t.Address == sourceAddress &&
            t.MachineAlias == machine.RouteAlias && (space == null || space.Id == t.Space.Id))?.Folder;
        if (!MachineDirectory.IsMachineFolder(cwd) && space != null) cwd = snapshot.SpacesFor(machine).FirstOrDefault(s => s.Id == space.Id)?.Folder;
        var home = machine.IsLocal ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : null;
        if (!MachineDirectory.IsMachineFolder(cwd)) cwd = home;
        if (!string.IsNullOrEmpty(cwd)) args["cwd"] = cwd;

        var reply = await RunShell(machine, space, args).ConfigureAwait(false);
        if (reply.TryGetProperty("error", out var error) && !string.IsNullOrEmpty(cwd) && cwd != home && DefinitelyFailedToSpawn(error))
        {
            // The followed folder can disappear. Retry once at home, with the same placement,
            // only when the holder definitely failed (never on a timeout or unknown outcome).
            if (string.IsNullOrEmpty(home)) args.Remove("cwd"); else args["cwd"] = home;
            reply = await RunShell(machine, space, args).ConfigureAwait(false);
        }
        if (!reply.TryGetProperty("result", out var result)) throw new CoreException("The core did not confirm the launch. Check the machine before trying again.");
        var address = Wire.Text(result, "address");
        bool expectedRoute = LiveTerminal.IsAddress(address) && LiveTerminal.AliasOf(address!) == machine.RouteAlias;
        if (!expectedRoute || snapshot.Terminals.Any(t => t.Address == address))
            throw new CoreException("The core returned an unexpected terminal address. Check the machine before trying again.");
        return await ConfirmPlacement(machine, address!, id).ConfigureAwait(false);
    }

    async Task<LiveTerminal> ConfirmPlacement(Machine machine, string address, string? spaceId)
    {
        var ready = new TaskCompletionSource<LiveTerminal>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            var snapshot = Directory;
            if (!snapshot.Machines.Contains(machine)) ready.TrySetException(new CoreException("The selected machine is no longer available."));
            else if (snapshot.Terminals.FirstOrDefault(t => t.Address == address && t.Space.Id == spaceId) is { } terminal)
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
            return await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new CoreException($"HerdR confirmed the launch of {address}, but its tab could not be confirmed within 30 seconds. Check the machine before creating another shell.");
        }
        catch (OperationCanceledException) { throw new CoreException("Connection closed before the new tab appeared."); }
        finally { CatalogChanged -= Check; }
    }

    static bool DefinitelyFailedToSpawn(JsonElement error) =>
        error.TryGetProperty("data", out var data) && Wire.Text(data, "kind") == "spawn_failed" &&
        error.GetProperty("message").GetString() is { Length: > 0 } message && !message.Contains("the holder did not answer", StringComparison.Ordinal);

    async Task<JsonElement> RunShell(Machine machine, TerminalSpace? space, object args)
    {
        Task<JsonElement> reply;
        lock (gate)
        {
            CheckConnected();
            if (!machines.Contains(machine) || !machine.Available)
                throw new CoreException("The selected machine is no longer available.");
            if (space != null && !Directory.SpacesFor(machine).Any(s => s.Id == space.Id))
                throw new CoreException("The selected space is no longer available.");
            reply = SendMutation("terminal.run", args);
        }
        try { return await reply.ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            throw new CoreException("Connection closed before the shell launch was confirmed.");
        }
    }
}
