using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.Foundation.WIN32_ERROR;

namespace Porchlight.Core;

[SupportedOSPlatform("windows6.0.6000")]
internal static class WindowsLaunch
{
    const int VersionPrefixMaxBytes = 64;

    internal static readonly LaunchIo Io = new(
        Environment.GetEnvironmentVariable,
        File.ReadAllText,
        OpenPipeAsync,
        (path, cmd, ct) => RunHcAsync(path, cmd, ct));

    static bool IsMissingWin32Error(WIN32_ERROR error) =>
        error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND or ERROR_INVALID_NAME;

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
            if (IsPipeAvailable(endpoint.Path, out var error))
                throw; // Pipe exists and is available (not absent).
            return error switch
            {
                ERROR_FILE_NOT_FOUND => null, // Confirmed absent.
                ERROR_SEM_TIMEOUT => throw new TimeoutException(), // Pipe exists and is busy.
                ERROR_ACCESS_DENIED => throw new UnauthorizedAccessException(),
                _ => throw new Win32Exception((int)error)
            };
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    static unsafe bool IsPipeAvailable(string path, out WIN32_ERROR error)
    {
        // WaitNamedPipeW lacks SetLastError in the metadata. Match .NET's generated stub:
        // clear and capture the thread error inside the pin, before converting the BOOL.
        fixed (char* name = path)
        {
            Marshal.SetLastSystemError((int)ERROR_SUCCESS);
            var available = PInvoke.WaitNamedPipe(name, 1);
            error = (WIN32_ERROR)Marshal.GetLastSystemError();
            return available;
        }
    }

    internal static Task<HcRunResult> RunHcAsync(string executablePath, HcCommand command, CancellationToken cancellationToken) =>
        RunHcAsync(executablePath, command, cancellationToken, preflightPath: null, startProcess: null, acquireCompleted: null);

    internal static async Task<HcRunResult> RunHcAsync(
        string executablePath,
        HcCommand command,
        CancellationToken cancellationToken,
        Func<string, bool>? preflightPath,
        Func<string, HcCommand, Process?>? startProcess,
        TaskCompletionSource? acquireCompleted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool killTree = command == HcCommand.Version;

        using var process = await AcquireProcessAsync(
            executablePath, command, killTree, cancellationToken, preflightPath, startProcess, acquireCompleted).ConfigureAwait(false);
        if (process is null)
            return HcRunResult.NotFound.Value;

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

    static async Task<Process?> AcquireProcessAsync(
        string executablePath,
        HcCommand command,
        bool killTree,
        CancellationToken cancellationToken,
        Func<string, bool>? preflightPath,
        Func<string, HcCommand, Process?>? customStart,
        TaskCompletionSource? acquireCompleted)
    {
        object ownerGate = new();
        bool abandoned = false;
        Process? owned = null;

        bool IsCanceledOrAbandoned()
        {
            lock (ownerGate) return abandoned || cancellationToken.IsCancellationRequested;
        }

        var acquireTask = Task.Run(() =>
        {
            try
            {
                if (IsCanceledOrAbandoned()) return;

                // Authoritative preflight without spawning on missing files/directories.
                bool exists = preflightPath is not null
                    ? preflightPath(executablePath)
                    : CheckExecutableExists(executablePath);
                if (!exists) return;

                // Recheck immediately before OS Process.Start so a stalled preflight that unblocks
                // after timeout or window close can never launch a late process or detached daemon.
                if (IsCanceledOrAbandoned()) return;

                var proc = customStart is not null
                    ? customStart(executablePath, command)
                    : StartProcess(executablePath, command);
                if (proc is null) return;

                bool keep;
                lock (ownerGate)
                {
                    keep = !abandoned && !cancellationToken.IsCancellationRequested;
                    if (keep) owned = proc;
                }

                if (!keep)
                    CleanupAbandoned(proc, killTree);
            }
            finally
            {
                acquireCompleted?.TrySetResult();
            }
        }, CancellationToken.None);

        ObserveInBackground(acquireTask);
        try
        {
            await acquireTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Process? toCleanup;
            lock (ownerGate)
            {
                abandoned = true;
                toCleanup = owned;
                owned = null;
            }
            if (toCleanup is not null)
                CleanupAbandoned(toCleanup, killTree);
            throw;
        }

        lock (ownerGate)
        {
            var result = owned;
            owned = null;
            return result;
        }
    }

    static bool CheckExecutableExists(string executablePath)
    {
        uint attrs = PInvoke.GetFileAttributes(executablePath);
        if (attrs == PInvoke.INVALID_FILE_ATTRIBUTES)
        {
            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            if (IsMissingWin32Error(error)) return false;
            if (error == ERROR_ACCESS_DENIED) throw new UnauthorizedAccessException();
            throw new Win32Exception((int)error);
        }
        return (attrs & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    static Process? StartProcess(string executablePath, HcCommand command)
    {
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
        catch (Win32Exception ex) when (IsMissingWin32Error((WIN32_ERROR)ex.NativeErrorCode))
        {
            process.Dispose();
            return null;
        }
        catch (Win32Exception ex) when ((WIN32_ERROR)ex.NativeErrorCode == ERROR_ACCESS_DENIED)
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

    static void CleanupAbandoned(Process process, bool killTree)
    {
        try
        {
            TryKill(process, killTree);
            TryClose(process.StandardInput);
            TryDispose(process.StandardOutput.BaseStream);
            TryDispose(process.StandardError.BaseStream);
        }
        catch (InvalidOperationException) { }
        finally
        {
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

    static unsafe void CancelStreamIo(Stream stream)
    {
        if (stream is not FileStream fs) return;
        try
        {
            var handle = fs.SafeFileHandle;
            if (!handle.IsInvalid && !handle.IsClosed)
                PInvoke.CancelIoEx(handle, null);
        }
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
