using Porchlight.Core;

namespace Porchlight.App;

internal static class AgentNoticeCopy
{
    public static string NeedsInput(Enum? request) => request is { } input ? $"Needs input: {input}" : "Needs input";
    public static string StatusText(this AgentNotification notice) => notice.Kind == NotificationKind.Done ? "Done" : NeedsInput(notice.RequestedInput);
    public static string Heading(this AgentNotification notice) => $"{notice.App} · {notice.StatusText()}";
    public static string Context(this AgentNotification notice) => $"{notice.MachineName} · {notice.SpaceName}";
}
