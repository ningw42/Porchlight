using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.Foundation.WIN32_ERROR;

namespace Porchlight.Core;

[SupportedOSPlatform("windows6.0.6000")]
internal static class WindowsLaunch
{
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
        Func<string, HcCommand, HcProcess?>? startProcess,
        TaskCompletionSource? acquireCompleted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = await AcquireProcessAsync(
            executablePath, command, cancellationToken, preflightPath ?? CheckExecutableExists,
            startProcess ?? HcProcess.Start, acquireCompleted).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process is null) return HcRunResult.NotFound.Value;
        return await process.WaitForResultAsync(cancellationToken).ConfigureAwait(false);
    }

    static async Task<HcProcess?> AcquireProcessAsync(
        string executablePath,
        HcCommand command,
        CancellationToken cancellationToken,
        Func<string, bool> preflightPath,
        Func<string, HcCommand, HcProcess?> startProcess,
        TaskCompletionSource? acquireCompleted)
    {
        // Both the path check and CreateProcess can block. Cancellation and the worker race
        // to complete the handoff; a late start is still owned and disposed by the worker.
        var acquired = new TaskCompletionSource<HcProcess?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => acquired.TrySetCanceled(cancellationToken));
        _ = Task.Run(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested || !preflightPath(executablePath))
                {
                    acquired.TrySetResult(null);
                    return;
                }
                if (cancellationToken.IsCancellationRequested) return;

                var process = startProcess(executablePath, command);
                if (!acquired.TrySetResult(process)) process?.Dispose();
            }
            catch (Win32Exception ex) when (IsMissingWin32Error((WIN32_ERROR)ex.NativeErrorCode))
            {
                acquired.TrySetResult(null);
            }
            catch (Win32Exception ex) when ((WIN32_ERROR)ex.NativeErrorCode == ERROR_ACCESS_DENIED)
            {
                acquired.TrySetException(new UnauthorizedAccessException());
            }
            catch (Exception ex)
            {
                acquired.TrySetException(ex);
            }
            finally
            {
                acquireCompleted?.TrySetResult();
            }
        });
        return await acquired.Task.ConfigureAwait(false);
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
}
