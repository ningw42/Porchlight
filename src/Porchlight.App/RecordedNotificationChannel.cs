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

    public void Show(AgentNotification notice, NotificationSound sound) => Append(JsonSerializer.Serialize(new {
        action = "show", machineId = notice.Target.MachineId, localId = notice.Target.LocalId,
        kind = notice.Kind.ToString(), sound = sound.ToString(), requestedInput = notice.RequestedInput?.ToString(),
        app = notice.App, machineName = notice.MachineName, spaceName = notice.SpaceName
    }));

    public void Chime(NotificationSound sound)
    {
        if (sound != NotificationSound.None) Append(JsonSerializer.Serialize(new { action = "chime", sound = sound.ToString() }));
    }

    public void Withdraw(TerminalRef target) => Append(JsonSerializer.Serialize(new {
        action = "withdraw", machineId = target.MachineId, localId = target.LocalId
    }));

    public void WithdrawAll() => Append("{\"action\":\"withdraw_all\"}");
    public async ValueTask DisposeAsync()
    {
        try { await log.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
