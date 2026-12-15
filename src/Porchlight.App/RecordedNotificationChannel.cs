using System.Text.Json;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed class RecordedNotificationChannel : ISystemNotificationChannel
{
    readonly StreamWriter log;

    public RecordedNotificationChannel(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        log = new(path, append: true) { AutoFlush = true };
    }

    public event Action<TerminalRef>? Activated { add { } remove { } }

    void Append(string line)
    {
        try { log.WriteLine(line); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    public void Show(AgentNotification notice) => Append(JsonSerializer.Serialize(new {
        action = "show", machineId = notice.Target.MachineId, address = notice.Target.Address,
        kind = notice.Kind.ToString(), requestedInput = notice.RequestedInput?.ToString(),
        app = notice.App, machineName = notice.MachineName, spaceName = notice.SpaceName
    }));

    public void Chime(NotificationKind kind) => Append(JsonSerializer.Serialize(new { action = "chime", kind = kind.ToString() }));

    public void Withdraw(TerminalRef target) => Append(JsonSerializer.Serialize(new {
        action = "withdraw", machineId = target.MachineId, address = target.Address
    }));

    public void WithdrawAll() => Append("{\"action\":\"withdraw_all\"}");
    public async ValueTask DisposeAsync()
    {
        try { await log.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
