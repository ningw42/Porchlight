using Porchlight.Core;
using Porchlight.Multiplexer;

namespace Porchlight.App;

internal static class AgentNoticeCopy
{
    public static string NeedsInput(InputRequest? request) => request == null ? "Needs input" : $"Needs input: {request}";
    public static string StatusText(this SystemAgentNotice notice) => notice.Kind == AttentionKind.Done ? "Done" : NeedsInput(notice.RequestedInput);
    public static string Heading(this SystemAgentNotice notice) => $"{notice.App} · {notice.StatusText()}";
    public static string Context(this SystemAgentNotice notice) => $"{notice.MachineName} · {notice.SpaceName}";
}
