using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Porchlight.Core;

internal static class WindowsLaunch
{
    const int ErrorFileNotFound = 2;
    const int ErrorPathNotFound = 3;
    const int ErrorAccessDenied = 5;
    const int ErrorSemTimeout = 121;
    const int VersionPrefixMaxBytes = 64;

    internal static readonly LaunchIo Io = new(
        Environment.GetEnvironmentVariable,
        File.ReadAllText,
        OpenPipeAsync,
        RunHcAsync);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CancelIoEx(SafeHandle hFile, IntPtr lpOverlapped);

    internal static async Task<Stream?> OpenPipeAsync(string pipePath, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string pipeName = pipePath.StartsWith(CoreEndpoint.Prefix, StringComparison.OrdinalIgnoreCase)
            ? pipePath[CoreEndpoint.Prefix.Length..]
            : throw new ArgumentException("Invalid local Windows pipe path.", nameof(pipePath));

        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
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
            if (WaitNamedPipeW(pipePath, 1))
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

    internal static async Task<HcRunResult> RunHcAsync(string executablePath, HcCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(executablePath))
            return HcRunResult.NotFound.Value;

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

        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new IOException("Process failed to start.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is ErrorFileNotFound or ErrorPathNotFound)
        {
            return HcRunResult.NotFound.Value;
        }

        bool killTree = command == HcCommand.Version;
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

            Task<string>? stdoutPrefixTask = command == HcCommand.Version
                ? ReadPrefixAndDrainAsync(stdoutStream, VersionPrefixMaxBytes, stdioCts.Token)
                : null;
            Task stdoutDrainTask = stdoutPrefixTask ?? DrainDiscardAsync(stdoutStream, stdioCts.Token);
            Task stderrDrainTask = DrainDiscardAsync(stderrStream, stdioCts.Token);

            ObserveInBackground(stdoutDrainTask);
            ObserveInBackground(stderrDrainTask);

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            int exitCode = process.ExitCode;

            string stdoutPrefix = "";
            if (stdoutPrefixTask != null)
            {
                stdoutPrefix = await stdoutPrefixTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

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

    static Task<string> ReadPrefixAndDrainAsync(Stream stream, int maxBytes, CancellationToken ct) => Task.Run(() =>
    {
        var prefix = new byte[maxBytes];
        int prefixLen = 0;
        var buffer = new byte[256];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                int take = Math.Min(read, maxBytes - prefixLen);
                if (take > 0)
                {
                    Buffer.BlockCopy(buffer, 0, prefix, prefixLen, take);
                    prefixLen += take;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        }
        return Encoding.ASCII.GetString(prefix, 0, prefixLen);
    });

    static Task DrainDiscardAsync(Stream stream, CancellationToken ct) => Task.Run(() =>
    {
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (stream.Read(buffer, 0, buffer.Length) == 0)
                    break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
        }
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
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    static void TryDispose(IDisposable disposable)
    {
        try { disposable.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
}
