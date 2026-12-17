using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace Porchlight.Core;

[SupportedOSPlatform("windows6.0.6000")]
internal sealed class HcProcess : IDisposable
{
    const int VersionPrefixMaxBytes = 64;

    sealed class ExitSignal : WaitHandle { }

    readonly ExitSignal exit = new();
    SafeFileHandle? job;
    AnonymousPipeServerStream? stdout;
    bool finished;

    HcProcess() { }

    internal static HcProcess Start(string path, HcCommand command)
    {
        var process = new HcProcess();
        try
        {
            if (command == HcCommand.Version)
            {
                process.job = PInvoke.CreateJobObject(null, null);
                if (process.job.IsInvalid) throw new Win32Exception();
                var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                if (!PInvoke.SetInformationJobObject(process.job, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                    MemoryMarshal.AsBytes(new ReadOnlySpan<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(in limits))))
                    throw new Win32Exception();
                process.stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            }
            process.Create(path, command);
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    unsafe void Create(string path, HcCommand command)
    {
        // Closing stdin here delivers immediate EOF. Discard stderr and connect output at
        // the source: a detached daemon can keep those handles without tying up a reader.
        using var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var reader = stdin.ClientSafePipeHandle;
        using var writer = stdout?.ClientSafePipeHandle;
        var security = new SECURITY_ATTRIBUTES { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), bInheritHandle = true };
        using var sink = PInvoke.CreateFile("NUL", (uint)GENERIC_ACCESS_RIGHTS.GENERIC_WRITE,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, security,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL, null);
        if (sink.IsInvalid) throw new Win32Exception();

        uint count = job is null ? 1u : 2u;
        nuint size = 0;
        PInvoke.InitializeProcThreadAttributeList(default, count, ref size);
        byte* buffer = stackalloc byte[checked((int)size)];
        var attributes = new LPPROC_THREAD_ATTRIBUTE_LIST(buffer);
        if (!PInvoke.InitializeProcThreadAttributeList(attributes, count, ref size)) throw new Win32Exception();
        try
        {
            // Never inherit another concurrent launch's pipes. Attribute values must stay
            // alive until the attribute list is deleted.
            HANDLE* handles = stackalloc HANDLE[]
            {
                new(reader.DangerousGetHandle()), new(sink.DangerousGetHandle()), new(writer?.DangerousGetHandle() ?? 0)
            };
            if (!PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                handles, (nuint)(sizeof(HANDLE) * (writer is null ? 2 : 3)), null, null))
                throw new Win32Exception();

            // Assignment is atomic with creation, even inside an outer job. A fast shim
            // cannot launch an unowned worker or exit before we obtain the process handle.
            HANDLE probeJob = new(job?.DangerousGetHandle() ?? 0);
            if (job is not null && !PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_JOB_LIST,
                &probeJob, (nuint)sizeof(HANDLE), null, null))
                throw new Win32Exception();

            var startup = new STARTUPINFOEXW { lpAttributeList = attributes };
            startup.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
            startup.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
            startup.StartupInfo.hStdInput = handles[0];
            startup.StartupInfo.hStdError = handles[1];
            startup.StartupInfo.hStdOutput = writer is null ? handles[1] : handles[2];
            var argument = command == HcCommand.Version ? "--version" : "connect";
            Span<char> commandLine = $"\"{path}\" {argument}\0".ToCharArray();
            if (!PInvoke.CreateProcess(path, ref commandLine, null, null, true,
                PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT,
                null, null, in startup.StartupInfo, out var info))
                throw new Win32Exception();
            PInvoke.CloseHandle(info.hThread);
            exit.SafeWaitHandle = new SafeWaitHandle(info.hProcess, ownsHandle: true);
        }
        finally
        {
            PInvoke.DeleteProcThreadAttributeList(attributes);
        }
    }

    internal async Task<HcRunResult.Exited> WaitForResultAsync(CancellationToken cancellationToken)
    {
        // Discovery also waits on this token. Signal termination during cancellation,
        // even between the process-exit and stdout waits, rather than relying on resumption.
        using var cancellation = cancellationToken.Register(Abort);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => exited.TrySetResult(), null,
            Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            var output = stdout is null ? null : Task.Run(() => ReadVersion(stdout));
            await exited.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!PInvoke.GetExitCodeProcess(exit.SafeWaitHandle, out uint code)) throw new Win32Exception();
            var prefix = output is null ? "" : await output.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            finished = true;
            return new HcRunResult.Exited((int)code, prefix);
        }
        finally
        {
            wait.Unregister(null);
        }
    }

    static string ReadVersion(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[VersionPrefixMaxBytes];
        try
        {
            int length = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
            stream.CopyTo(Stream.Null);
            return Encoding.ASCII.GetString(prefix[..length]);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return "";
        }
    }

    unsafe void Abort()
    {
        if (job is not null && !job.IsInvalid) PInvoke.TerminateJobObject(job, 1);
        else if (!exit.SafeWaitHandle.IsInvalid) PInvoke.TerminateProcess(exit.SafeWaitHandle, 1);
        if (stdout is not null) PInvoke.CancelIoEx(stdout.SafePipeHandle, null);
        finished = true;
    }

    public void Dispose()
    {
        // WaitForResultAsync has unregistered its callback, or acquisition was abandoned.
        if (!finished) Abort();
        job?.Dispose(); // Kill remaining probe descendants even on successful exit.
        stdout?.Dispose();
        exit.Dispose();
    }
}
