namespace Porchlight.Multiplexer.HerdrCore;

internal enum HcCommand
{
    Version,
    Connect
}

internal abstract record HcRunResult
{
    private HcRunResult() { }

    public sealed record NotFound : HcRunResult
    {
        public static readonly NotFound Value = new();
    }

    public sealed record Exited(int ExitCode, string StdoutPrefix = "") : HcRunResult;
}

internal sealed record LaunchIo(
    Func<string, string?> ReadEnvironment,
    Func<string, string?> ReadConfig,
    Func<CoreEndpoint, int, CancellationToken, Task<Stream?>> OpenPipe,
    Func<string, HcCommand, CancellationToken, Task<HcRunResult>> RunHc);
