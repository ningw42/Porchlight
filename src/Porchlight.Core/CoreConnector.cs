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

    public async Task<CoreSession> ConnectAsync(
        string? explicitPipe = null,
        Action? onStarting = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = ResolveEndpoint(explicitPipe);

        var stream = await TryInitialOpenAsync(endpoint, cancellationToken).ConfigureAwait(false);
        if (stream != null)
            return await CoreSession.FromConnectedPipeAsync(stream, cancellationToken, time).ConfigureAwait(false);

        if (endpoint.IsExplicit)
            throw new CoreException("No HerdR core answered at the selected pipe. Check that HerdR is running at that pipe, then reopen Porchlight.");

        cancellationToken.ThrowIfCancellationRequested();
        onStarting?.Invoke();

        string executable = await FindVerifiedExecutableAsync(cancellationToken).ConfigureAwait(false);
        await StartCoreAsync(executable, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var reopened = await OpenPostStartPipeAsync(endpoint.Path, cancellationToken).ConfigureAwait(false);
        return await CoreSession.FromConnectedPipeAsync(reopened, cancellationToken, time).ConfigureAwait(false);
    }

    async Task<Stream?> TryInitialOpenAsync(CoreEndpoint endpoint, CancellationToken cancellationToken)
    {
        int initialTimeoutMs = endpoint.IsExplicit ? ExplicitOpenTimeoutMs : DiscoveredInitialOpenTimeoutMs;
        try
        {
            return await io.OpenPipe(endpoint.Path, initialTimeoutMs, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw new CoreException("Access denied. Run as the core's desktop user and verify its pipe.");
        }
        catch (TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (endpoint.IsExplicit)
                throw new CoreException("No HerdR core answered at the selected pipe. Check that HerdR is running at that pipe, then reopen Porchlight.");

            // Pipe exists and was busy within the initial probe: stay on direct connect up to 2 s and never spawn a helper.
            return await OpenBusyDiscoveredPipeAsync(endpoint.Path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new CoreException("Cannot connect to the HerdR pipe. Check that HerdR is running and verify the pipe configuration.");
        }
    }

    async Task<Stream> OpenBusyDiscoveredPipeAsync(string pipePath, CancellationToken cancellationToken)
    {
        try
        {
            var stream = await io.OpenPipe(pipePath, DirectBusyRetryTimeoutMs, cancellationToken).ConfigureAwait(false);
            if (stream != null) return stream;
            throw new CoreException("HerdR is busy and did not answer in time. Check HerdR and reopen Porchlight.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw new CoreException("Access denied. Run as the core's desktop user and verify its pipe.");
        }
        catch (TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new CoreException("HerdR is busy and did not answer in time. Check HerdR and reopen Porchlight.");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new CoreException("Cannot connect to the HerdR pipe. Check that HerdR is running and verify the pipe configuration.");
        }
    }

    async Task<Stream> OpenPostStartPipeAsync(string pipePath, CancellationToken cancellationToken)
    {
        try
        {
            var stream = await io.OpenPipe(pipePath, PostStartOpenTimeoutMs, cancellationToken).ConfigureAwait(false);
            if (stream != null) return stream;
            throw new CoreException("HerdR started, but no core answered at the configured pipe. Check HerdR's logs and reopen Porchlight.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw new CoreException("Access denied. Run as the core's desktop user and verify its pipe.");
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new CoreException("HerdR started, but no core answered at the configured pipe. Check HerdR's logs and reopen Porchlight.");
        }
    }

    CoreEndpoint ResolveEndpoint(string? explicitPipe)
    {
        try
        {
            return explicitPipe is not null
                ? CoreEndpoint.Select(explicitPipe)
                : CoreEndpoint.Discover(io.ReadEnvironment, io.ReadConfig);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException)
        {
            throw new CoreException(ex.Message);
        }
    }

    async Task<string> FindVerifiedExecutableAsync(CancellationToken cancellationToken)
    {
        using var lookupBudget = new CancellationTokenSource(LookupTotalBudget, time);
        using var lookupLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lookupBudget.Token);
        bool hadInconclusiveError = false;
        bool lookupTimedOut = false;

        foreach (var candidate in EnumerateCandidates(io.ReadEnvironment))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lookupBudget.IsCancellationRequested)
            {
                lookupTimedOut = true;
                break;
            }

            using var probeBudget = new CancellationTokenSource(VersionProbeBudget, time);
            using var probeLinked = CancellationTokenSource.CreateLinkedTokenSource(lookupLinked.Token, probeBudget.Token);
            HcRunResult result;
            try
            {
                result = await io.RunHc(candidate, HcCommand.Version, probeLinked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (lookupBudget.IsCancellationRequested)
            {
                lookupTimedOut = true;
                break;
            }
            catch (OperationCanceledException) when (probeBudget.IsCancellationRequested)
            {
                hadInconclusiveError = true;
                continue;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lookupBudget.IsCancellationRequested)
                {
                    lookupTimedOut = true;
                    break;
                }
                hadInconclusiveError = true;
                continue;
            }

            if (result is HcRunResult.Exited(0, var stdout) &&
                stdout.StartsWith("hc ", StringComparison.Ordinal))
                return candidate;
        }

        if (lookupTimedOut)
            throw new CoreException("Timed out searching for HerdR. Check PATH and your herdr-core installation, then reopen Porchlight.");
        if (hadInconclusiveError)
            throw new CoreException("Could not verify an installed HerdR executable. Check permissions and PATH, then reopen Porchlight.");
        throw new CoreException("HerdR (herdr-core) was not found. Install herdr-core or add it to PATH, then reopen Porchlight.");
    }

    async Task StartCoreAsync(string executable, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var starterBudget = new CancellationTokenSource(StarterBudget, time);
        using var starterLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, starterBudget.Token);
        HcRunResult result;
        try
        {
            result = await io.RunHc(executable, HcCommand.Connect, starterLinked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new CoreException("HerdR did not finish starting in time. Check HerdR's logs and reopen Porchlight.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new CoreException("Could not start HerdR. Check HerdR's logs and reopen Porchlight.");
        }

        if (result is not HcRunResult.Exited(0, _))
            throw new CoreException("HerdR failed to start. Check HerdR's logs and reopen Porchlight.");
    }

    static IEnumerable<string> EnumerateCandidates(Func<string, string?> readEnvironment)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static IEnumerable<string> Directories(Func<string, string?> env)
        {
            var pathVar = env("PATH");
            if (!string.IsNullOrEmpty(pathVar))
            {
                foreach (var entry in pathVar.Split(';'))
                {
                    if (TryNormalizeAbsoluteDirectory(entry) is { } dir)
                        yield return dir;
                }
            }

            if (TryNormalizeAbsoluteDirectory(env("LOCALAPPDATA")) is { } localAppData)
                yield return Path.Combine(localAppData, "Programs", "herdr-core");

            if (TryNormalizeAbsoluteDirectory(env("USERPROFILE")) is { } userProfile)
                yield return Path.Combine(userProfile, ".cargo", "bin");
        }

        foreach (var dir in Directories(readEnvironment))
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
