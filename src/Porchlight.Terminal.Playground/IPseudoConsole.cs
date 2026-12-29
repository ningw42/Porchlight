using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal interface IPseudoConsole : IDisposable
{
    void Start(TerminalGridSize grid, string commandLine);
    WaitHandle Exited { get; }
    int ExitCode { get; }
    ValueTask<int> ReadAsync(Memory<byte> buffer);
    ValueTask<int> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation);
    void Resize(TerminalGridSize grid);
    void TerminateTree();
    void Close();
    void AbortOutput();
}
