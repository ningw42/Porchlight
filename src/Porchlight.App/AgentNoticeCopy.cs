using Porchlight.Core;

namespace Porchlight.App;

internal static class AgentNoticeCopy
{
    public static string NeedsInput(Multiplexer.InputRequest? request) => FormatRequest(request?.ToString());
    static string NeedsInput(Core.InputRequest? request) => FormatRequest(request?.ToString());
    static string FormatRequest(string? request) => request == null ? "Needs input" : $"Needs input: {request}";
    public static string StatusText(this AgentNotification notice) => notice.Kind == NotificationKind.Done ? "Done" : NeedsInput(notice.RequestedInput);
    public static string Heading(this AgentNotification notice) => $"{notice.App} · {notice.StatusText()}";
    public static string Context(this AgentNotification notice) => $"{notice.MachineName} · {notice.SpaceName}";
}
