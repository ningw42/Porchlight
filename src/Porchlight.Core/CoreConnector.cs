using System.ComponentModel;

namespace Porchlight.Core;

/// Stateless local gateway connector: resolves the target pipe, connects directly when listening,
/// or starts a local herdr-core daemon on confirmed discovered-pipe absence before negotiating a session.
public sealed class CoreConnector
{
    const int DiscoveredInitialOpenTimeoutMs = 150;
    const int DirectBusyRetryTimeoutMs = 1850;
    const int ExplicitOpenTimeoutMs = 2000;
    const int PostStartOpenTimeoutMs = 2000;

    const string AccessDeniedMessage = "Access denied. Run as the core's desktop user and verify its pipe.";
    const string ExplicitNoAnswerMessage = "No HerdR core answered at the selected pipe. Check that HerdR is running at that pipe, then reopen Porchlight.";
    const string BusyTimeoutMessage = "HerdR is busy and did not answer in time. Check HerdR and reopen Porchlight.";
    const string PipeIoErrorMessage = "Cannot connect to the HerdR pipe. Check that HerdR is running and verify the pipe configuration.";
    const string PostStartNoAnswerMessage = "HerdR started, but no core answered at the configured pipe. Check HerdR's logs and reopen Porchlight.";
    const string ConfigTimeoutMessage = "Timed out reading HerdR configuration. Check your configuration location or select the exact core pipe.";
    const string OverallTimeoutMessage = "Timed out connecting to HerdR. Check HerdR and reopen Porchlight.";

    static readonly TimeSpan OverallAttemptBudget = TimeSpan.FromSeconds(45);
    static readonly TimeSpan VersionProbeBudget = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LookupTotalBudget = TimeSpan.FromSeconds(5);
    static readonly TimeSpan StarterBudget = TimeSpan.FromSeconds(30);

    readonly LaunchIo io;
    readonly TimeProvider time;

    public CoreConnector() : this(WindowsLaunch.Io, TimeProvider.System) { }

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
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<CoreSession>(cancellationToken);

        // Always dispatch off the caller's thread/SynchronizationContext so config reads cannot
        // block the UI dispatcher and onStarting never runs on the UI thread.
        return Task.Run(() => ConnectCoreAsync(explicitPipe, onStarting, cancellationToken), cancellationToken);
    }

    async Task<CoreSession> ConnectCoreAsync(
        string? explicitPipe,
        Action? onStarting,
        CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        using var overallBudget = new CancellationTokenSource(OverallAttemptBudget, time);
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, overallBudget.Token);
        var attemptToken = attemptCts.Token;

        var endpoint = await ResolveEndpointAsync(explicitPipe, callerToken, attemptToken).ConfigureAwait(false);

        var stream = await TryInitialOpenAsync(endpoint, callerToken, attemptToken).ConfigureAwait(false);
        if (stream != null)
            return await NegotiateOwnedStreamAsync(stream, callerToken, attemptToken).ConfigureAwait(false);

        callerToken.ThrowIfCancellationRequested();
        if (overallBudget.IsCancellationRequested)
            throw new CoreException(OverallTimeoutMessage);
        if (endpoint.IsExplicit)
            throw new CoreException(ExplicitNoAnswerMessage);

        onStarting?.Invoke();

        string executable = await FindVerifiedExecutableAsync(callerToken, attemptToken, overallBudget.Token).ConfigureAwait(false);
        await StartCoreAsync(executable, callerToken, attemptToken).ConfigureAwait(false);

        callerToken.ThrowIfCancellationRequested();
        if (overallBudget.IsCancellationRequested)
            throw new CoreException(OverallTimeoutMessage);

        var reopened = await OpenRequiredPipeAsync(
            endpoint, PostStartOpenTimeoutMs, PostStartNoAnswerMessage, PostStartNoAnswerMessage, callerToken, attemptToken).ConfigureAwait(false);
        return await NegotiateOwnedStreamAsync(reopened, callerToken, attemptToken).ConfigureAwait(false);
    }

    async Task<CoreSession> NegotiateOwnedStreamAsync(
        Stream stream,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        try
        {
            return await CoreSession.FromConnectedPipeAsync(stream, attemptToken, time).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new CoreException(OverallTimeoutMessage);
        }
    }

    async Task<CoreEndpoint> ResolveEndpointAsync(
        string? explicitPipe,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        var resolveTask = Task.Run(() => ResolveEndpoint(explicitPipe), CancellationToken.None);
        ObserveInBackground(resolveTask);
        try
        {
            var endpoint = await resolveTask.WaitAsync(attemptToken).ConfigureAwait(false);
            callerToken.ThrowIfCancellationRequested();
            if (attemptToken.IsCancellationRequested)
                throw new CoreException(ConfigTimeoutMessage);
            return endpoint;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new CoreException(ConfigTimeoutMessage);
        }
    }

    CoreEndpoint ResolveEndpoint(string? explicitPipe) =>
        explicitPipe is not null
            ? CoreEndpoint.Select(explicitPipe)
            : CoreEndpoint.Discover(io.ReadEnvironment, io.ReadConfig);

    async Task<Stream?> TryInitialOpenAsync(
        CoreEndpoint endpoint,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        int initialTimeoutMs = endpoint.IsExplicit ? ExplicitOpenTimeoutMs : DiscoveredInitialOpenTimeoutMs;
        try
        {
            return await OpenPipeCheckedAsync(endpoint, initialTimeoutMs, PipeIoErrorMessage, callerToken, attemptToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            callerToken.ThrowIfCancellationRequested();
            if (endpoint.IsExplicit)
                throw new CoreException(ExplicitNoAnswerMessage);
            if (attemptToken.IsCancellationRequested)
                throw new CoreException(OverallTimeoutMessage);

            // Pipe exists and was busy within the initial probe: stay on direct connect up to 2 s and never spawn a helper.
            return await OpenRequiredPipeAsync(
                endpoint, DirectBusyRetryTimeoutMs, BusyTimeoutMessage, PipeIoErrorMessage, callerToken, attemptToken).ConfigureAwait(false);
        }
    }

    async Task<Stream> OpenRequiredPipeAsync(
        CoreEndpoint endpoint,
        int timeoutMs,
        string absentOrTimeoutMessage,
        string ioErrorMessage,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        try
        {
            var stream = await OpenPipeCheckedAsync(endpoint, timeoutMs, ioErrorMessage, callerToken, attemptToken).ConfigureAwait(false);
            // Hand non-null streams directly to NegotiateOwnedStreamAsync / CoreSession.FromConnectedPipeAsync
            // so a cancellation racing this continuation never leaks an already-opened stream.
            if (stream != null) return stream;
            callerToken.ThrowIfCancellationRequested();
            if (attemptToken.IsCancellationRequested)
                throw new CoreException(OverallTimeoutMessage);
            throw new CoreException(absentOrTimeoutMessage);
        }
        catch (TimeoutException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new CoreException(absentOrTimeoutMessage);
        }
    }

    async Task<Stream?> OpenPipeCheckedAsync(
        CoreEndpoint endpoint,
        int timeoutMs,
        string ioErrorMessage,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        try
        {
            var openTask = io.OpenPipe(endpoint, timeoutMs, attemptToken);
            var stream = await openTask.ConfigureAwait(false);
            if (callerToken.IsCancellationRequested)
            {
                stream?.Dispose();
                callerToken.ThrowIfCancellationRequested();
            }
            if (attemptToken.IsCancellationRequested)
            {
                stream?.Dispose();
                throw new CoreException(OverallTimeoutMessage);
            }
            return stream;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new CoreException(OverallTimeoutMessage);
        }
        catch (UnauthorizedAccessException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new CoreException(AccessDeniedMessage);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new CoreException(ioErrorMessage);
        }
    }

    async Task<string> FindVerifiedExecutableAsync(
        CancellationToken callerToken,
        CancellationToken attemptToken,
        CancellationToken overallBudgetToken)
    {
        using var lookupBudget = new CancellationTokenSource(LookupTotalBudget, time);
        using var lookupLinked = CancellationTokenSource.CreateLinkedTokenSource(attemptToken, lookupBudget.Token);
        bool hadInconclusiveError = false;

        foreach (var candidate in EnumerateCandidates(io.ReadEnvironment, () => hadInconclusiveError = true))
        {
            callerToken.ThrowIfCancellationRequested();
            if (lookupBudget.IsCancellationRequested || overallBudgetToken.IsCancellationRequested) break;

            using var probeBudget = new CancellationTokenSource(VersionProbeBudget, time);
            using var probeLinked = CancellationTokenSource.CreateLinkedTokenSource(lookupLinked.Token, probeBudget.Token);
            HcRunResult result;
            try
            {
                var runTask = io.RunHc(candidate, HcCommand.Version, probeLinked.Token);
                ObserveInBackground(runTask);
                result = await runTask.WaitAsync(probeLinked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (lookupBudget.IsCancellationRequested || overallBudgetToken.IsCancellationRequested)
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
                callerToken.ThrowIfCancellationRequested();
                if (lookupBudget.IsCancellationRequested || overallBudgetToken.IsCancellationRequested) break;
                hadInconclusiveError = true;
                continue;
            }

            callerToken.ThrowIfCancellationRequested();
            if (lookupBudget.IsCancellationRequested || overallBudgetToken.IsCancellationRequested) break;
            if (probeBudget.IsCancellationRequested)
            {
                hadInconclusiveError = true;
                continue;
            }

            if (result is HcRunResult.Exited(0, var stdout) &&
                stdout.StartsWith("hc ", StringComparison.Ordinal))
                return candidate;
        }

        callerToken.ThrowIfCancellationRequested();
        if (lookupBudget.IsCancellationRequested || overallBudgetToken.IsCancellationRequested)
            throw new CoreException("Timed out searching for HerdR. Check PATH and your herdr-core installation, then reopen Porchlight.");
        if (hadInconclusiveError)
            throw new CoreException("Could not verify an installed HerdR executable. Check permissions and PATH, then reopen Porchlight.");
        throw new CoreException("HerdR (herdr-core) was not found. Install herdr-core or add it to PATH, then reopen Porchlight.");
    }

    async Task StartCoreAsync(
        string executable,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        callerToken.ThrowIfCancellationRequested();
        using var starterBudget = new CancellationTokenSource(StarterBudget, time);
        using var starterLinked = CancellationTokenSource.CreateLinkedTokenSource(attemptToken, starterBudget.Token);
        HcRunResult result;
        try
        {
            var runTask = io.RunHc(executable, HcCommand.Connect, starterLinked.Token);
            ObserveInBackground(runTask);
            result = await runTask.WaitAsync(starterLinked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new CoreException("HerdR did not finish starting in time. Check HerdR's logs and reopen Porchlight.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new CoreException("Could not start HerdR. Check HerdR's logs and reopen Porchlight.");
        }

        callerToken.ThrowIfCancellationRequested();
        if (starterBudget.IsCancellationRequested || attemptToken.IsCancellationRequested)
            throw new CoreException("HerdR did not finish starting in time. Check HerdR's logs and reopen Porchlight.");

        if (result is not HcRunResult.Exited(0, _))
            throw new CoreException("HerdR failed to start. Check HerdR's logs and reopen Porchlight.");
    }

    static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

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
