using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Porchlight.Core;

internal static class WindowsLaunch
{
    const int ErrorFileNotFound = 2;
    const int ErrorPathNotFound = 3;
    const int ErrorAccessDenied = 5;
    const int ErrorSemTimeout = 121;
    const int ErrorInvalidName = 123;
    const uint InvalidFileAttributes = uint.MaxValue;
    const uint FileAttributeDirectory = 0x10;
    const int JobObjectExtendedLimitInformationClass = 9;
    const uint JobObjectLimitKillOnJobClose = 0x00002000;
    const int VersionPrefixMaxBytes = 64;

    internal static readonly LaunchIo Io = new(
        Environment.GetEnvironmentVariable,
        File.ReadAllText,
        OpenPipeAsync,
        (path, cmd, ct) => RunHcAsync(path, cmd, ct));

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CancelIoEx(SafeHandle hFile, IntPtr lpOverlapped);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern uint GetFileAttributesW(string lpFileName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInformationClass,
        ref JobObjectExtendedLimitInformation lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr hObject);

    sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    static bool IsMissingWin32Error(int error) => error is ErrorFileNotFound or ErrorPathNotFound or ErrorInvalidName;

    internal static async Task<Stream?> OpenPipeAsync(CoreEndpoint endpoint, int timeoutMs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        cancellationToken.ThrowIfCancellationRequested();

        var pipe = new NamedPipeClientStream(
            ".",
            endpoint.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (WaitNamedPipeW(endpoint.Path, 1))
                throw; // Pipe exists and is available (not absent).
            int error = Marshal.GetLastPInvokeError();
            return error switch
            {
                ErrorFileNotFound => null, // Confirmed absent.
                ErrorSemTimeout => throw new TimeoutException(), // Pipe exists and is busy.
                ErrorAccessDenied => throw new UnauthorizedAccessException(),
                _ => throw new Win32Exception(error)
            };
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    internal static Task<HcRunResult> RunHcAsync(string executablePath, HcCommand command, CancellationToken cancellationToken) =>
        RunHcAsync(executablePath, command, cancellationToken, startProcess: null);

    internal static async Task<HcRunResult> RunHcAsync(
        string executablePath,
        HcCommand command,
        CancellationToken cancellationToken,
        Func<string, HcCommand, Process?>? startProcess)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool killTree = command == HcCommand.Version;

        var acquired = await AcquireProcessAsync(executablePath, command, killTree, cancellationToken, startProcess).ConfigureAwait(false);
        if (acquired is null)
            return HcRunResult.NotFound.Value;

        using var process = acquired.Value.Process;
        using var versionJob = acquired.Value.VersionJob;
        using var stdioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stdoutStream = process.StandardOutput.BaseStream;
        var stderrStream = process.StandardError.BaseStream;
        int aborted = 0, stdioAborted = 0;

        void AbortStdioOnce()
        {
            if (Interlocked.Exchange(ref stdioAborted, 1) != 0) return;
            AbortStdio(stdioCts, process, stdoutStream, stderrStream);
        }

        void AbortProcessAndStdio()
        {
            if (Interlocked.Exchange(ref aborted, 1) != 0) return;
            TryTerminateJob(versionJob);
            TryKill(process, killTree);
            AbortStdioOnce();
        }

        using var registration = cancellationToken.Register(AbortProcessAndStdio);
        if (cancellationToken.IsCancellationRequested)
        {
            AbortProcessAndStdio();
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            TryClose(process.StandardInput);

            Task<string> stdoutTask = DrainStreamAsync(stdoutStream, killTree ? VersionPrefixMaxBytes : 0, stdioCts.Token);
            Task stderrTask = DrainStreamAsync(stderrStream, maxPrefixBytes: 0, stdioCts.Token);
            ObserveInBackground(stdoutTask);
            ObserveInBackground(stderrTask);

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            int exitCode = process.ExitCode;

            string stdoutPrefix = killTree
                ? await stdoutTask.WaitAsync(cancellationToken).ConfigureAwait(false)
                : "";

            return new HcRunResult.Exited(exitCode, stdoutPrefix);
        }
        catch (OperationCanceledException)
        {
            AbortProcessAndStdio();
            throw;
        }
        finally
        {
            AbortStdioOnce();
        }
    }

    static async Task<(Process Process, SafeJobHandle? VersionJob)?> AcquireProcessAsync(
        string executablePath,
        HcCommand command,
        bool killTree,
        CancellationToken cancellationToken,
        Func<string, HcCommand, Process?>? customStart)
    {
        object ownerGate = new();
        bool abandoned = false;
        (Process Process, SafeJobHandle? VersionJob)? owned = null;

        var acquireTask = Task.Run(() =>
        {
            lock (ownerGate)
            {
                if (abandoned || cancellationToken.IsCancellationRequested) return;
            }

            var started = StartOwnedProcess(executablePath, command, killTree, customStart);
            if (started is null) return;

            bool keep;
            lock (ownerGate)
            {
                keep = !abandoned && !cancellationToken.IsCancellationRequested;
                if (keep) owned = started;
            }

            if (!keep)
                CleanupAbandoned(started.Value.Process, started.Value.VersionJob, killTree);
        }, CancellationToken.None);

        ObserveInBackground(acquireTask);
        try
        {
            await acquireTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            (Process Process, SafeJobHandle? VersionJob)? toCleanup;
            lock (ownerGate)
            {
                abandoned = true;
                toCleanup = owned;
                owned = null;
            }
            if (toCleanup is not null)
                CleanupAbandoned(toCleanup.Value.Process, toCleanup.Value.VersionJob, killTree);
            throw;
        }

        lock (ownerGate)
        {
            var result = owned;
            owned = null;
            return result;
        }
    }

    static (Process Process, SafeJobHandle? VersionJob)? StartOwnedProcess(
        string executablePath,
        HcCommand command,
        bool killTree,
        Func<string, HcCommand, Process?>? customStart)
    {
        var proc = customStart is not null
            ? customStart(executablePath, command)
            : StartCheckedProcess(executablePath, command);
        if (proc is null) return null;

        // Bind --version probes (never connect starters) to a kill-on-close Win32 Job Object so
        // orphaned probe workers that outlive an exiting wrapper are still terminated on deadline/cancel.
        SafeJobHandle? job = null;
        if (killTree)
        {
            job = TryAttachKillOnCloseJob(proc);
        }
        return (proc, job);
    }

    static Process? StartCheckedProcess(string executablePath, HcCommand command)
    {
        uint attrs = GetFileAttributesW(executablePath);
        if (attrs == InvalidFileAttributes)
        {
            int err = Marshal.GetLastPInvokeError();
            if (IsMissingWin32Error(err)) return null;
            if (err == ErrorAccessDenied) throw new UnauthorizedAccessException();
            throw new Win32Exception(err);
        }
        if ((attrs & FileAttributeDirectory) != 0)
            return null;

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(command == HcCommand.Version ? "--version" : "connect");

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new IOException("Process failed to start.");
            }
            return process;
        }
        catch (Win32Exception ex) when (IsMissingWin32Error(ex.NativeErrorCode))
        {
            process.Dispose();
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorAccessDenied)
        {
            process.Dispose();
            throw new UnauthorizedAccessException();
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    static SafeJobHandle? TryAttachKillOnCloseJob(Process process)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            job.Dispose();
            return null;
        }

        try
        {
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                }
            };
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                job.Dispose();
                return null;
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                job.Dispose();
                return null;
            }
            return job;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            job.Dispose();
            return null;
        }
    }

    static void CleanupAbandoned(Process process, SafeJobHandle? versionJob, bool killTree)
    {
        try
        {
            TryTerminateJob(versionJob);
            TryKill(process, killTree);
            TryClose(process.StandardInput);
            TryDispose(process.StandardOutput.BaseStream);
            TryDispose(process.StandardError.BaseStream);
        }
        catch (InvalidOperationException) { }
        finally
        {
            versionJob?.Dispose();
            process.Dispose();
        }
    }

    static Task<string> DrainStreamAsync(Stream stream, int maxPrefixBytes, CancellationToken ct) => Task.Run(() =>
    {
        byte[]? prefix = maxPrefixBytes > 0 ? new byte[maxPrefixBytes] : null;
        int prefixLen = 0;
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                if (prefix != null && prefixLen < maxPrefixBytes)
                {
                    int take = Math.Min(read, maxPrefixBytes - prefixLen);
                    Buffer.BlockCopy(buffer, 0, prefix, prefixLen, take);
                    prefixLen += take;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            if (prefix != null && ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
        }
        return prefix != null ? Encoding.ASCII.GetString(prefix, 0, prefixLen) : "";
    });

    static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    static void AbortStdio(CancellationTokenSource stdioCts, Process process, Stream stdoutStream, Stream stderrStream)
    {
        try { stdioCts.Cancel(); } catch (ObjectDisposedException) { }
        CancelStreamIo(stdoutStream);
        CancelStreamIo(stderrStream);
        TryClose(process.StandardInput);
        TryDispose(stdoutStream);
        TryDispose(stderrStream);
    }

    static void CancelStreamIo(Stream stream)
    {
        if (stream is not FileStream fs) return;
        try
        {
            var handle = fs.SafeFileHandle;
            if (!handle.IsInvalid && !handle.IsClosed)
                CancelIoEx(handle, IntPtr.Zero);
        }
        catch (ObjectDisposedException) { }
    }

    static void TryTerminateJob(SafeJobHandle? job)
    {
        if (job is null || job.IsInvalid || job.IsClosed) return;
        try { TerminateJobObject(job, 1); }
        catch (ObjectDisposedException) { }
    }

    static void TryKill(Process process, bool entireProcessTree)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    static void TryClose(TextWriter writer)
    {
        try { writer.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    static void TryDispose(IDisposable disposable)
    {
        try { disposable.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
}
