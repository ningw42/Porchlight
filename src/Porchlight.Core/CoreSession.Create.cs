using System.Text.Json;

namespace Porchlight.Core;

internal abstract record ShellLaunch
{
    public sealed record Placed(TerminalRef Target, string SpaceId) : ShellLaunch;
    public sealed record Failed(string Message) : ShellLaunch;
    public sealed record Disconnected : ShellLaunch;

    internal const string Unsupported = "This core does not support terminal.run.";
    internal const string MissingMachine = "The selected machine is no longer available.";
    internal const string MissingSpace = "The selected space is no longer available.";
}

public sealed partial class CoreSession
{
    public bool SupportsCreate { get; private set; }
    (string MachineId, Task<ShellLaunch> Task)? creation;

    // Hold the slot through placement, not just the RPC. A kill has its own independent slot.
    internal Task<ShellLaunch> CreateShellAsync(string machineId, string? spaceId, TerminalRef? source)
    {
        lock (gate)
        {
            if (Stopping) return Task.FromResult<ShellLaunch>(new ShellLaunch.Disconnected());
            if (!SupportsCreate) return Task.FromResult<ShellLaunch>(new ShellLaunch.Failed(ShellLaunch.Unsupported));
            if (creation is { Task.IsCompleted: false })
                return Task.FromResult<ShellLaunch>(new ShellLaunch.Failed("A shell launch is still awaiting confirmation."));
            var task = CreateShell(machineId, spaceId, source);
            creation = (machineId, task);
            return task;
        }
    }

    async Task<ShellLaunch> CreateShell(string machineId, string? spaceId, TerminalRef? source)
    {
        var snapshot = Directory;
        if (snapshot.FindMachine(machineId) is not { Available: true } machine)
            return new ShellLaunch.Failed(ShellLaunch.MissingMachine);
        var id = spaceId ?? $"sp{Guid.NewGuid():N}";
        var args = new Dictionary<string, object> { ["keep"] = true, ["no_parent"] = true };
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
                    if (Stopping) return new ShellLaunch.Disconnected();
                    if (AvailableMachine(machineId) is not { } route) return new ShellLaunch.Failed(ShellLaunch.MissingMachine);
                    if (spaceId != null && !directory.SpacesFor(route).Any(s => s.Id == spaceId))
                        return new ShellLaunch.Failed(ShellLaunch.MissingSpace);
                    requested = route;
                    response = SendMutation("terminal.run", args);
                }
                var reply = await response.ConfigureAwait(false);
                lock (gate) if (Stopping) return new ShellLaunch.Disconnected();
                // Retry a vanished folder once, never an ambiguous launch. Revalidate the
                // immutable route on retry, but keep the original space label.
                if (cwd != home && DefinitelyFailedToSpawn(reply))
                {
                    cwd = home;
                    continue;
                }
                if (!reply.TryGetProperty("result", out var result))
                    return new ShellLaunch.Failed("The core did not confirm the launch. Check the machine before trying again.");
                var address = LaunchAddress(result);
                var target = requested.ResolveAddress(address) ?? Directory.FindMachine(machineId)?.ResolveAddress(address);
                if (target == null || snapshot.Terminals.Any(t => t.Target == target))
                    return new ShellLaunch.Failed("The core returned an unexpected terminal address. Check the machine before trying again.");
                return await ConfirmPlacement(target, id).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { return new ShellLaunch.Disconnected(); }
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

    async Task<ShellLaunch> ConfirmPlacement(TerminalRef target, string spaceId)
    {
        var ready = new TaskCompletionSource<ShellLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() // Under gate, including the event-first check below.
        {
            if (awaitingPublication || Stopping) return;
            if (!directory.IsAvailable(target.MachineId)) ready.TrySetResult(new ShellLaunch.Failed(ShellLaunch.MissingMachine));
            else if (directory.Terminals.Any(t => t.Target == target && t.Space.Id == spaceId))
                ready.TrySetResult(new ShellLaunch.Placed(target, spaceId));
        }
        CancellationToken token;
        lock (gate)
        {
            if (Stopping) return new ShellLaunch.Disconnected();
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
            lock (gate) if (Stopping) return new ShellLaunch.Disconnected();
            return new ShellLaunch.Failed($"herdr-core confirmed the launch of {Directory.AddressOf(target)}, but its tab could not be confirmed within 30 seconds. Check the machine before creating another shell.");
        }
        finally { lock (gate) checkPlacement = null; }
    }

    // GetString can reject malformed Unicode even after JSON parsing. Probe protection
    // runs before the reader releases the reply, so decoding must never strand that RPC.
    static string? LaunchAddress(JsonElement result)
    {
        try { return Wire.Text(result, "address"); }
        catch (InvalidOperationException) { return null; }
    }

    static bool DefinitelyFailedToSpawn(JsonElement reply)
    {
        try
        {
            return ErrorKind(reply) == "spawn_failed" && Wire.Text(reply.GetProperty("error"), "message") is { } message &&
                !message.Contains("the holder did not answer", StringComparison.Ordinal);
        }
        catch (InvalidOperationException) { return false; }
    }
}
