using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Porchlight.Terminal.WinUI;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Console;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace Porchlight.Terminal.Playground;

internal sealed class Win32PseudoConsole : IPseudoConsole
{
    private SafeFileHandle job = null!;
    private NamedPipeServerStream input = null!, output = null!;
    private ConsoleHandle console = null!;

    // Inbox ConPTY can discard Kitty APCs. Use the packaged host for the entire handle lifetime.
    [DllImport("conpty.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ConptyCreatePseudoConsole(COORD size, SafePipeHandle input, SafePipeHandle output,
        uint flags, out ConsoleHandle console);

    [DllImport("conpty.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ConptyResizePseudoConsole(ConsoleHandle console, COORD size);

    [DllImport("conpty.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern void ConptyClosePseudoConsole(nint console);

    private sealed class ConsoleHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle()
        {
            ConptyClosePseudoConsole(handle);
            return true;
        }
    }

    public WaitHandle Exited { get; private set; } = null!;
    public int ExitCode
    {
        get
        {
            Check(PInvoke.GetExitCodeProcess(Exited.SafeWaitHandle, out uint code));
            return unchecked((int)code);
        }
    }

    public unsafe void Start(TerminalGridSize grid, string commandLine)
    {
        var size = Size(grid);
        job = PInvoke.CreateJobObject();
        if (job.IsInvalid) throw new Win32Exception();
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = default;
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        Check(PInvoke.SetInformationJobObject(job, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
            new ReadOnlySpan<byte>(&limits, sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))));

        using (var reader = Connect(PipeDirection.Out, out input))
        using (var writer = Connect(PipeDirection.In, out output))
            Marshal.ThrowExceptionForHR(ConptyCreatePseudoConsole(size, reader.SafePipeHandle, writer.SafePipeHandle, 0, out console));

        Exited = Launch(commandLine);
    }

    // Only the host ends use overlapped I/O. ConPTY needs synchronous handles.
    private static NamedPipeClientStream Connect(PipeDirection direction, out NamedPipeServerStream server)
    {
        string name = $"Porchlight-{Guid.NewGuid():N}";
        server = new(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, direction == PipeDirection.In ? PipeDirection.Out : PipeDirection.In);
        try
        {
            client.Connect(5000);
            server.WaitForConnection();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private sealed class ProcessSignal : WaitHandle
    {
        // The process itself is waitable; don't reopen it by a potentially recycled PID.
        internal ProcessSignal(HANDLE handle) => SafeWaitHandle = new((nint)handle, true);
    }

    private static string ShellEnvironment()
    {
        // Match herdr-core without changing the host or inheriting its terminal identity.
        var variables = new System.Diagnostics.ProcessStartInfo().Environment;
        variables["TERM"] = "xterm-256color";
        variables["TERM_PROGRAM"] = "ghostty";
        variables.Remove("TERM_PROGRAM_VERSION");
        return string.Join('\0', variables.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
    }

    private unsafe WaitHandle Launch(string commandLine)
    {
        nuint bytes = 0;
        PInvoke.InitializeProcThreadAttributeList(default, 2, ref bytes);
        var attributes = new LPPROC_THREAD_ATTRIBUTE_LIST(NativeMemory.Alloc(bytes));
        try
        {
            Check(PInvoke.InitializeProcThreadAttributeList(attributes, 2, ref bytes));
            try
            {
                // PSEUDOCONSOLE takes the HPCON itself, JOB_LIST a pointer to the array.
                var jobHandle = job.DangerousGetHandle();
                Check(PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    console.DangerousGetHandle().ToPointer(), (nuint)sizeof(nint), null, null));
                Check(PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_JOB_LIST,
                    &jobHandle, (nuint)sizeof(nint), null, null));
                STARTUPINFOEXW startup = default;
                startup.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
                startup.lpAttributeList = attributes;
                // Otherwise a redirected host (e.g. testhost) can supply its own
                // standard streams instead of letting the console initialize them.
                startup.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
                PROCESS_INFORMATION process;
                fixed (char* environment = ShellEnvironment())
                fixed (char* command = (commandLine + '\0').ToCharArray())
                    Check(PInvoke.CreateProcess(null, command, null, null, false,
                        PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT | PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT,
                        environment, null, &startup.StartupInfo, &process));
                PInvoke.CloseHandle(process.hThread);
                return new ProcessSignal(process.hProcess);
            }
            finally { PInvoke.DeleteProcThreadAttributeList(attributes); }
        }
        finally { NativeMemory.Free(attributes.Value); }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer) => output.ReadAsync(buffer);
    public async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        await input.WriteAsync(bytes, cancellation);
        return bytes.Length;
    }

    public void Resize(TerminalGridSize grid) => Marshal.ThrowExceptionForHR(ConptyResizePseudoConsole(console, Size(grid)));
    public void TerminateTree() => Check(PInvoke.TerminateJobObject(job, 1));
    public void Close() => console.Dispose();
    public void AbortOutput() => output.Dispose();

    public void Dispose()
    {
        try
        {
            // Pipe EOF says nothing about descendants with independent consoles.
            if (Exited is not null && !JobIsEmpty())
            {
                TerminateTree();
                if (!SpinWait.SpinUntil(JobIsEmpty, TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Shell process tree did not exit.");
            }
        }
        catch (Exception error) { throw new ShellReapException(error); }
        finally
        {
            job?.Dispose();
            Exited?.Dispose();
            input?.Dispose();
            output?.Dispose();
            console?.Dispose();
        }
    }

    private unsafe bool JobIsEmpty()
    {
        JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info;
        Check(PInvoke.QueryInformationJobObject(new HANDLE(job.DangerousGetHandle()),
            JOBOBJECTINFOCLASS.JobObjectBasicAccountingInformation, &info, (uint)sizeof(JOBOBJECT_BASIC_ACCOUNTING_INFORMATION), null));
        return info.ActiveProcesses == 0;
    }

    private static COORD Size(TerminalGridSize grid)
    {
        if (grid.Columns is < 1 or > short.MaxValue || grid.Rows is < 1 or > short.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(grid));
        return new() { X = (short)grid.Columns, Y = (short)grid.Rows };
    }

    private static void Check(BOOL success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
}
