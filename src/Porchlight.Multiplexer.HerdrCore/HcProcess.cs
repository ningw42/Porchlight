using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace Porchlight.Multiplexer.HerdrCore;

[SupportedOSPlatform("windows6.0.6000")]
internal sealed class HcProcess : IDisposable
{
    const int VersionPrefixMaxBytes = 64;

    sealed class ProcessWaitHandle : WaitHandle { }

    readonly ProcessWaitHandle processHandle = new();
    SafeFileHandle? job;
    AnonymousPipeServerStream? stdout;
    CancellationTokenRegistration cancellation;

    HcProcess() { }

    internal static HcProcess Start(string path, HcCommand command, CancellationToken cancellationToken)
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
            // Discovery can stop waiting before the acquisition continuation runs.
            // Arm cancellation before publishing the process, including for a late start.
            process.cancellation = cancellationToken.Register(process.Abort);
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
        using var childStdin = stdin.ClientSafePipeHandle;
        using var childStdout = stdout?.ClientSafePipeHandle;
        using var sink = File.OpenHandle("NUL", FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Inheritable);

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
                new(childStdin.DangerousGetHandle()), new(sink.DangerousGetHandle()), new(childStdout?.DangerousGetHandle() ?? 0)
            };
            if (!PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                handles, (nuint)(sizeof(HANDLE) * (childStdout is null ? 2 : 3)), null, null))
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
            startup.StartupInfo.hStdOutput = childStdout is null ? handles[1] : handles[2];
            var argument = command == HcCommand.Version ? "--version" : "connect";
            Span<char> commandLine = $"\"{path}\" {argument}\0".ToCharArray();
            if (!PInvoke.CreateProcess(path, ref commandLine, null, null, true,
                PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT,
                null, null, in startup.StartupInfo, out var info))
                throw new Win32Exception();
            PInvoke.CloseHandle(info.hThread);
            processHandle.SafeWaitHandle = new SafeWaitHandle(info.hProcess, ownsHandle: true);
        }
        finally
        {
            PInvoke.DeleteProcThreadAttributeList(attributes);
        }
    }

    internal async Task<HcRunResult.Exited> WaitForResultAsync(CancellationToken cancellationToken, Action<Task>? trackWorker)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(processHandle, (_, _) => exited.TrySetResult(), null,
            Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            var output = stdout is null ? null : Task.Run(() => ReadVersion(stdout));
            if (output != null) trackWorker?.Invoke(output);
            await exited.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!PInvoke.GetExitCodeProcess(processHandle.SafeWaitHandle, out uint code)) throw new Win32Exception();
            var prefix = output is null ? "" : await output.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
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
        else if (!processHandle.SafeWaitHandle.IsInvalid) PInvoke.TerminateProcess(processHandle.SafeWaitHandle, 1);
        if (stdout is not null) PInvoke.CancelIoEx(stdout.SafePipeHandle, null);
    }

    public void Dispose()
    {
        cancellation.Dispose();
        Abort(); // Also covers abandoned starts and survivors of a successful probe.
        job?.Dispose();
        stdout?.Dispose();
        processHandle.Dispose();
    }
}
