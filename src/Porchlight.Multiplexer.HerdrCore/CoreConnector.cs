using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.Versioning;

namespace Porchlight.Multiplexer.HerdrCore;

/// One local gateway connection attempt: resolves the target pipe, connects directly when listening,
/// or starts a local herdr-core daemon on confirmed discovered-pipe absence before negotiating a session.
internal sealed class CoreConnector
{
    const int DiscoveredInitialOpenTimeoutMs = 150;
    const int DirectBusyRetryTimeoutMs = 1850;
    const int ExplicitOpenTimeoutMs = 2000;
    const int PostStartOpenTimeoutMs = 2000;

    const string AccessDeniedMessage = "Access denied. Run as the core's desktop user and verify its pipe.";
    const string ExplicitNoAnswerMessage = "No response from herdr-core at the selected pipe. Check that the core is running there, then reopen Porchlight.";
    const string BusyTimeoutMessage = "herdr-core is busy and did not answer in time. Check its status and reopen Porchlight.";
    const string PipeIoErrorMessage = "Cannot connect to the herdr-core pipe. Check that the core is running and verify the pipe configuration.";
    const string PostStartNoAnswerMessage = "herdr-core started but did not answer at the configured pipe. Check the core logs and reopen Porchlight.";
    const string ConfigTimeoutMessage = "Timed out reading the herdr-core configuration. Check your configuration location or select the exact core pipe.";
    const string OverallTimeoutMessage = "Timed out connecting to herdr-core. Check its status and reopen Porchlight.";
    const string StartTimeoutMessage = "herdr-core did not finish starting in time. Check the core logs and reopen Porchlight.";

    static readonly TimeSpan OverallAttemptBudget = TimeSpan.FromSeconds(45);
    static readonly TimeSpan VersionProbeBudget = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LookupTotalBudget = TimeSpan.FromSeconds(5);
    static readonly TimeSpan StarterBudget = TimeSpan.FromSeconds(30);

    readonly LaunchIo io;
    readonly TimeProvider time;
    readonly ConcurrentQueue<Task> workers = new();

    [SupportedOSPlatform("windows6.0.6000")]
    public CoreConnector()
    {
        io = WindowsLaunch.CreateIo(workers.Enqueue);
        time = TimeProvider.System;
    }

    internal CoreConnector(LaunchIo io, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentNullException.ThrowIfNull(time);
        this.io = io;
        this.time = time;
    }

    public Task<CoreSession> ConnectAsync(
        string? explicitPipe = null,
        Action? onStarting = null,
        CancellationToken cancellationToken = default,
        Action<CoreSession>? onConnected = null)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<CoreSession>(cancellationToken);

        // Always dispatch off the caller's thread/SynchronizationContext so config reads cannot
        // block the UI dispatcher and onStarting never runs on the UI thread.
        return Task.Run(() => ConnectCoreAsync(explicitPipe, onStarting, cancellationToken, onConnected), cancellationToken);
    }

    async Task<CoreSession> ConnectCoreAsync(
        string? explicitPipe,
        Action? onStarting,
        CancellationToken callerToken,
        Action<CoreSession>? onConnected)
    {
        callerToken.ThrowIfCancellationRequested();
        using var overallBudget = new CancellationTokenSource(OverallAttemptBudget, time);
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, overallBudget.Token);
        var ct = attemptCts.Token;

        CoreEndpoint endpoint;
        try
        {
            endpoint = await ResolveEndpointAsync(explicitPipe, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new CoreException(ConfigTimeoutMessage);
        }

        try
        {
            var stream = await TryInitialOpenAsync(endpoint, ct).ConfigureAwait(false);
            if (stream != null)
                return await CoreSession.FromConnectedPipeAsync(stream, ct, time, onConnected).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (endpoint.IsExplicit)
                throw new CoreException(ExplicitNoAnswerMessage);

            onStarting?.Invoke();

            string executable = await FindVerifiedExecutableAsync(ct).ConfigureAwait(false);
            await StartCoreAsync(executable, ct).ConfigureAwait(false);

            var reopened = await OpenRequiredPipeAsync(
                endpoint, PostStartOpenTimeoutMs, PostStartNoAnswerMessage, PostStartNoAnswerMessage, ct).ConfigureAwait(false);
            return await CoreSession.FromConnectedPipeAsync(reopened, ct, time, onConnected).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new CoreException(OverallTimeoutMessage);
        }
    }

    async Task<CoreEndpoint> ResolveEndpointAsync(string? explicitPipe, CancellationToken ct)
    {
        var resolveTask = Task.Run(() => ResolveEndpoint(explicitPipe), CancellationToken.None);
        workers.Enqueue(resolveTask);
        var endpoint = await resolveTask.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return endpoint;
    }

    CoreEndpoint ResolveEndpoint(string? explicitPipe) =>
        explicitPipe is not null
            ? CoreEndpoint.Select(explicitPipe)
            : CoreEndpoint.Discover(io.ReadEnvironment, io.ReadConfig);

    async Task<Stream?> TryInitialOpenAsync(CoreEndpoint endpoint, CancellationToken ct)
    {
        int initialTimeoutMs = endpoint.IsExplicit ? ExplicitOpenTimeoutMs : DiscoveredInitialOpenTimeoutMs;
        try
        {
            return await OpenPipeCheckedAsync(endpoint, initialTimeoutMs, PipeIoErrorMessage, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            if (endpoint.IsExplicit)
                throw new CoreException(ExplicitNoAnswerMessage);

            // Pipe exists and was busy within the initial probe: stay on direct connect up to 2 s and never spawn a helper.
            return await OpenRequiredPipeAsync(
                endpoint, DirectBusyRetryTimeoutMs, BusyTimeoutMessage, PipeIoErrorMessage, ct).ConfigureAwait(false);
        }
    }

    async Task<Stream> OpenRequiredPipeAsync(
        CoreEndpoint endpoint,
        int timeoutMs,
        string absentOrTimeoutMessage,
        string ioErrorMessage,
        CancellationToken ct)
    {
        try
        {
            var stream = await OpenPipeCheckedAsync(endpoint, timeoutMs, ioErrorMessage, ct).ConfigureAwait(false);
            // Hand non-null streams directly to CoreSession.FromConnectedPipeAsync so cancellation
            // racing this continuation never leaks an already-opened stream.
            if (stream != null) return stream;
            ct.ThrowIfCancellationRequested();
            throw new CoreException(absentOrTimeoutMessage);
        }
        catch (TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw new CoreException(absentOrTimeoutMessage);
        }
    }

    async Task<Stream?> OpenPipeCheckedAsync(
        CoreEndpoint endpoint,
        int timeoutMs,
        string ioErrorMessage,
        CancellationToken ct)
    {
        try
        {
            var stream = await io.OpenPipe(endpoint, timeoutMs, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                stream?.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            return stream;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            throw new CoreException(AccessDeniedMessage);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new CoreException(ioErrorMessage);
        }
    }

    async Task<string> FindVerifiedExecutableAsync(CancellationToken ct)
    {
        using var lookupBudget = new CancellationTokenSource(LookupTotalBudget, time);
        using var lookupLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, lookupBudget.Token);
        bool hadInconclusiveError = false;

        foreach (var candidate in EnumerateCandidates(io.ReadEnvironment, () => hadInconclusiveError = true))
        {
            ct.ThrowIfCancellationRequested();
            if (lookupBudget.IsCancellationRequested) break;

            using var probeBudget = new CancellationTokenSource(VersionProbeBudget, time);
            using var probeLinked = CancellationTokenSource.CreateLinkedTokenSource(lookupLinked.Token, probeBudget.Token);
            HcRunResult result;
            try
            {
                var runTask = io.RunHc(candidate, HcCommand.Version, probeLinked.Token);
                workers.Enqueue(runTask);
                result = await runTask.WaitAsync(probeLinked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (lookupBudget.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (probeBudget.IsCancellationRequested)
            {
                hadInconclusiveError = true;
                continue;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                ct.ThrowIfCancellationRequested();
                if (lookupBudget.IsCancellationRequested) break;
                hadInconclusiveError = true;
                continue;
            }

            ct.ThrowIfCancellationRequested();
            if (lookupBudget.IsCancellationRequested) break;
            if (probeBudget.IsCancellationRequested)
            {
                hadInconclusiveError = true;
                continue;
            }

            if (result is HcRunResult.Exited(0, var stdout) &&
                stdout.StartsWith("hc ", StringComparison.Ordinal))
                return candidate;
        }

        ct.ThrowIfCancellationRequested();
        if (lookupBudget.IsCancellationRequested)
            throw new CoreException("Timed out searching for herdr-core. Check PATH and your installation, then reopen Porchlight.");
        if (hadInconclusiveError)
            throw new CoreException("Could not verify an installed herdr-core executable. Check permissions and PATH, then reopen Porchlight.");
        throw new CoreException("herdr-core was not found. Install it or add it to PATH, then reopen Porchlight.");
    }

    async Task StartCoreAsync(string executable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var starterBudget = new CancellationTokenSource(StarterBudget, time);
        using var starterLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, starterBudget.Token);
        HcRunResult result;
        try
        {
            var runTask = io.RunHc(executable, HcCommand.Connect, starterLinked.Token);
            workers.Enqueue(runTask);
            result = await runTask.WaitAsync(starterLinked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw new CoreException(StartTimeoutMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new CoreException("Could not start herdr-core. Check the core logs and reopen Porchlight.");
        }

        ct.ThrowIfCancellationRequested();
        if (starterBudget.IsCancellationRequested)
            throw new CoreException(StartTimeoutMessage);

        if (result is not HcRunResult.Exited(0, _))
            throw new CoreException("herdr-core failed to start. Check the core logs and reopen Porchlight.");
    }

    // A phase deadline stops waiting for its result, not necessarily the underlying work.
    // ConnectAsync stays bounded; the adapter joins the remaining work separately on close.
    internal async Task JoinWorkersAsync()
    {
        // A helper can register its output reader before it finishes. Its result or timeout
        // was already handled by ConnectAsync; late errors must not replace that diagnostic.
        while (workers.TryDequeue(out var worker))
            await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    static IEnumerable<string> EnumerateCandidates(Func<string, string?> readEnvironment, Action onLookupEnvironmentError)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? SafeReadEnv(string name)
        {
            try { return readEnvironment(name); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or NotSupportedException)
            {
                onLookupEnvironmentError();
                return null;
            }
        }

        IEnumerable<string> Directories()
        {
            var pathVar = SafeReadEnv("PATH");
            if (!string.IsNullOrEmpty(pathVar))
            {
                foreach (var entry in pathVar.Split(';'))
                {
                    if (TryNormalizeAbsoluteDirectory(entry) is { } dir)
                        yield return dir;
                }
            }

            if (TryNormalizeAbsoluteDirectory(SafeReadEnv("LOCALAPPDATA")) is { } localAppData)
                yield return Path.Combine(localAppData, "Programs", "herdr-core");

            if (TryNormalizeAbsoluteDirectory(SafeReadEnv("USERPROFILE")) is { } userProfile)
                yield return Path.Combine(userProfile, ".cargo", "bin");
        }

        foreach (var dir in Directories())
        {
            foreach (var exe in new[] { "herdr-core.exe", "hc.exe" })
            {
                var full = Path.Combine(dir, exe);
                if (seen.Add(full))
                    yield return full;
            }
        }
    }

    static string? TryNormalizeAbsoluteDirectory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().Trim('"').Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny(['"', '<', '>', '|', '*', '?']) >= 0 || trimmed.Any(char.IsControl))
            return null;
        if (!Path.IsPathFullyQualified(trimmed))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
