using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class CoreConnectorTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    static void ForbiddenStarting() => Assert.Fail("onStarting must not be called.");

    static Task<HcRunResult> ForbiddenRunHc(string path, HcCommand cmd, CancellationToken _) =>
        throw new AssertFailedException($"RunHc({cmd}, {path}) must not be called.");

    static Task<Stream?> ForbiddenOpenPipe(CoreEndpoint endpoint, int timeoutMs, CancellationToken _) =>
        throw new AssertFailedException($"OpenPipe({endpoint.Path}, {timeoutMs}) must not be called.");

    sealed class TrackingStream : MemoryStream
    {
        public int DisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }

    sealed class SingleThreadUiContext : SynchronizationContext
    {
        public int ThreadId { get; } = Environment.CurrentManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    [TestMethod]
    public async Task WarmDiscoveredPipeConnectsDirectlyWithoutStartingOrRunningHc()
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath
        };
        var openCalls = new List<(string Path, int TimeoutMs)>();

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (endpoint, timeoutMs, ct) =>
            {
                openCalls.Add((endpoint.Path, timeoutMs));
                Assert.AreEqual(peer.PipePath, endpoint.Path);
                return peer.OpenStreamAsync(ct)!;
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var connecting = connector.ConnectAsync(onStarting: ForbiddenStarting);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
        Assert.AreEqual(1, openCalls.Count);
        Assert.AreEqual(150, openCalls[0].TimeoutMs);
    }

    [TestMethod, DataRow("custom"), DataRow("same-as-hc-socket"), DataRow("same-as-default")]
    public async Task AbsentExplicitPipeNeverAutoStartsEvenWhenMatchingDiscoveredPipe(string mode)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERNAME"] = "alice",
            ["HC_SESSION"] = "default",
            ["PATH"] = @"C:\tools"
        };
        const string defaultPipe = @"\\.\pipe\herdr-core-alice-default.sock";
        const string socketPipe = @"\\.\pipe\herdr-core-custom.sock";
        if (mode == "same-as-hc-socket") env["HC_SOCKET"] = socketPipe;
        string explicitPipe = mode switch
        {
            "same-as-hc-socket" => socketPipe,
            "same-as-default" => defaultPipe,
            _ => @"\\.\pipe\explicit-target"
        };

        var openCalls = new List<(string Path, int TimeoutMs)>();
        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (endpoint, timeoutMs, _) =>
            {
                openCalls.Add((endpoint.Path, timeoutMs));
                return Task.FromResult<Stream?>(null);
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting: ForbiddenStarting));

        StringAssert.Contains(ex.Message, "selected pipe");
        Assert.AreEqual(1, openCalls.Count);
        Assert.AreEqual(explicitPipe, openCalls[0].Path);
        Assert.AreEqual(2000, openCalls[0].TimeoutMs);
    }

    [TestMethod]
    public async Task ExplicitValidPipeStaysIndependentOfInvalidDiscoveryHcSession()
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SESSION"] = "bad/session",
            ["XDG_CONFIG_HOME"] = @"C:\cfg"
        };

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => throw new AssertFailedException("Explicit pipe must not read config.toml."),
            OpenPipe: (endpoint, timeoutMs, ct) =>
            {
                Assert.IsTrue(endpoint.IsExplicit);
                Assert.AreEqual(peer.PipePath, endpoint.Path);
                Assert.AreEqual(2000, timeoutMs);
                return peer.OpenStreamAsync(ct)!;
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var connecting = connector.ConnectAsync(peer.PipePath, onStarting: ForbiddenStarting);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
    }

    [TestMethod, DataRow("path-hc"), DataRow("localappdata"), DataRow("cargo")]
    public async Task ColdStartFiresOnStartingOnceDiscoversVerifiedBinaryAndReopensSamePipe(string winner)
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath,
            ["PATH"] = @" ; . ; ..\rel ; \drive-rel ; C:rel ; ""C:\FakeTools"" ; C:\Scoop\shims\ ; c:\scoop\shims ",
            ["LOCALAPPDATA"] = @"C:\Users\alice\AppData\Local",
            ["USERPROFILE"] = @"C:\Users\alice"
        };

        string winnerPath = winner switch
        {
            "path-hc" => @"C:\Scoop\shims\hc.exe",
            "localappdata" => @"C:\Users\alice\AppData\Local\Programs\herdr-core\herdr-core.exe",
            _ => @"C:\Users\alice\.cargo\bin\hc.exe"
        };

        var events = new List<string>();
        var openCalls = new List<(string Path, int TimeoutMs)>();
        var runCalls = new List<(string Path, HcCommand Command)>();
        bool daemonStarted = false;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (endpoint, timeoutMs, ct) =>
            {
                openCalls.Add((endpoint.Path, timeoutMs));
                events.Add($"open:{timeoutMs}");
                if (!daemonStarted) return Task.FromResult<Stream?>(null);
                Assert.AreEqual(peer.PipePath, endpoint.Path);
                return peer.OpenStreamAsync(ct)!;
            },
            RunHc: (path, cmd, _) =>
            {
                runCalls.Add((path, cmd));
                events.Add($"run:{cmd}:{path}");
                if (cmd == HcCommand.Version)
                {
                    if (string.Equals(path, @"C:\FakeTools\hc.exe", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "HC 9.9 unrelated\r\n"));
                    if (string.Equals(path, @"C:\FakeTools\herdr-core.exe", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult<HcRunResult>(new HcRunResult.Exited(1, "hc 0.1.23"));
                    if (string.Equals(path, winnerPath, StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23\r\n"));
                    return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
                }

                Assert.AreEqual(winnerPath, path);
                Assert.IsFalse(daemonStarted, "hc connect must only be invoked once.");
                daemonStarted = true;
                return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, ""));
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        int startingCalls = 0;
        var connecting = connector.ConnectAsync(onStarting: () =>
        {
            startingCalls++;
            events.Add("starting");
        });
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
        Assert.AreEqual(1, startingCalls);
        Assert.AreEqual("open:150", events[0]);
        Assert.AreEqual("starting", events[1]);
        Assert.IsTrue(events[2].StartsWith("run:Version:", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { (peer.PipePath, 150), (peer.PipePath, 2000) }, openCalls);

        var versionCandidates = runCalls.Where(c => c.Command == HcCommand.Version).Select(c => c.Path).ToArray();
        string[] allExpected =
        [
            @"C:\FakeTools\herdr-core.exe",
            @"C:\FakeTools\hc.exe",
            @"C:\Scoop\shims\herdr-core.exe",
            @"C:\Scoop\shims\hc.exe",
            @"C:\Users\alice\AppData\Local\Programs\herdr-core\herdr-core.exe",
            @"C:\Users\alice\AppData\Local\Programs\herdr-core\hc.exe",
            @"C:\Users\alice\.cargo\bin\herdr-core.exe",
            @"C:\Users\alice\.cargo\bin\hc.exe"
        ];
        int winnerIndex = Array.IndexOf(allExpected, winnerPath);
        CollectionAssert.AreEqual(allExpected[..(winnerIndex + 1)], versionCandidates);
        Assert.AreEqual(1, runCalls.Count(c => c.Command == HcCommand.Connect));
    }

    [TestMethod]
    public async Task TransientlyBusyDiscoveredPipeStaysOnDirectConnectWithoutSpawning()
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HC_SOCKET"] = peer.PipePath };
        var openCalls = new List<int>();

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, timeoutMs, ct) =>
            {
                openCalls.Add(timeoutMs);
                if (openCalls.Count == 1) throw new TimeoutException("pipe busy");
                return peer.OpenStreamAsync(ct)!;
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var connecting = connector.ConnectAsync(onStarting: ForbiddenStarting);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
        CollectionAssert.AreEqual(new[] { 150, 1850 }, openCalls);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task BusyDiscoveredPipeThatRemainsUnavailableFailsClosedWithoutSpawning(bool secondReturnsNull)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\busy-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        var openCalls = new List<int>();

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, timeoutMs, _) =>
            {
                openCalls.Add(timeoutMs);
                if (openCalls.Count == 1 || !secondReturnsNull) throw new TimeoutException("SECRET_BUSY_DETAIL");
                return Task.FromResult<Stream?>(null);
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(onStarting: ForbiddenStarting));

        Assert.IsFalse(ex.Message.Contains("SECRET_BUSY_DETAIL", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { 150, 1850 }, openCalls);
    }

    [TestMethod, DataRow(null), DataRow(@"\\.\pipe\explicit-denied")]
    public async Task AccessDeniedOnPipeFailsClosedImmediatelyWithoutSpawning(string? explicitPipe)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\denied-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        int openCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) =>
            {
                openCalls++;
                throw new UnauthorizedAccessException("SECRET_OS_DACL_DETAIL");
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting: ForbiddenStarting));

        StringAssert.Contains(ex.Message, "Access denied");
        Assert.IsFalse(ex.Message.Contains("SECRET_OS_DACL_DETAIL", StringComparison.Ordinal));
        Assert.AreEqual(1, openCalls);
    }

    [TestMethod]
    public async Task UnexpectedPipeIoErrorFailsClosedWithoutLeakingRawMessage()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\broken-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => throw new IOException("SECRET_KERNEL_ERROR_42"),
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(onStarting: ForbiddenStarting));

        Assert.IsFalse(ex.Message.Contains("SECRET_KERNEL_ERROR_42", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("invalid-pipe", "local Windows core pipe")]
    [DataRow("anonymous-pipe", "local Windows core pipe")]
    [DataRow("anonymous-hc-socket", "local Windows core pipe")]
    [DataRow("invalid-hc-socket", "local Windows core pipe")]
    [DataRow("invalid-hc-session", "HC_SESSION")]
    [DataRow("invalid-hc-session-with-hc-socket", "HC_SESSION")]
    [DataRow("invalid-hc-session-with-config-socket", "HC_SESSION")]
    [DataRow("malformed-config", "Invalid herdr-core config.toml")]
    [DataRow("non-string-config-socket", "config.socket")]
    [DataRow("unreadable-config-acl", "Cannot read herdr-core config.toml")]
    [DataRow("unreadable-config-io", "Cannot read herdr-core config.toml")]
    [DataRow("unreadable-config-arg", "Cannot read herdr-core config.toml")]
    [DataRow("unreadable-env-io", "Cannot read herdr-core configuration")]
    public async Task ConfigurationErrorsPreserveDistinctClientAuthoredCategoriesWithoutLeakingSentinels(string kind, string expectedFragment)
    {
        const string sentinel = "SENTINEL_RAW_BOUNDARY_DETAIL_98765";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["XDG_CONFIG_HOME"] = @"C:\cfg",
            ["USERNAME"] = "alice"
        };
        string? explicitPipe = null;
        if (kind == "invalid-pipe") explicitPipe = @"\\remote\pipe\evil";
        if (kind == "anonymous-pipe") explicitPipe = @"\\.\pipe\anonymous";
        if (kind == "anonymous-hc-socket") env["HC_SOCKET"] = @"\\.\pipe\ANONYMOUS";
        if (kind == "invalid-hc-socket") env["HC_SOCKET"] = "/tmp/unix.sock";
        if (kind is "invalid-hc-session" or "invalid-hc-session-with-hc-socket" or "invalid-hc-session-with-config-socket")
            env["HC_SESSION"] = "bad/session";
        if (kind == "invalid-hc-session-with-hc-socket")
            env["HC_SOCKET"] = @"\\.\pipe\valid-socket";

        var io = new LaunchIo(
            ReadEnvironment: key =>
            {
                if (kind == "unreadable-env-io") throw new IOException(sentinel);
                return env.GetValueOrDefault(key);
            },
            ReadConfig: _ => kind switch
            {
                "malformed-config" => "[[broken",
                "non-string-config-socket" => "socket = 42",
                "invalid-hc-session-with-config-socket" => "socket = '\\\\.\\pipe\\valid-config'",
                "unreadable-config-acl" => throw new UnauthorizedAccessException(sentinel),
                "unreadable-config-io" => throw new IOException(sentinel),
                "unreadable-config-arg" => throw new ArgumentException(sentinel),
                _ => null
            },
            OpenPipe: ForbiddenOpenPipe,
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting: ForbiddenStarting));

        StringAssert.Contains(ex.Message, expectedFragment);
        Assert.IsFalse(ex.Message.Contains(sentinel, StringComparison.Ordinal));
    }

    [TestMethod, DataRow("slow-hello"), DataRow("bad-generation"), DataRow("refused-subscribe")]
    public async Task ConnectedPipeProtocolFailuresDisposePipeAndNeverStartCore(string mode)
    {
        using var peer = new Peer();
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath,
            ["PATH"] = @"C:\Scoop\shims"
        };

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, ct) => peer.OpenStreamAsync(ct)!,
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync(onStarting: ForbiddenStarting);

        if (mode == "slow-hello")
        {
            // Observing the peer's incoming hello proves CoreSession already armed its 10 s timer.
            await peer.ReadHelloRequestAsync();
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        else if (mode == "bad-generation")
        {
            await peer.Hello(generation: 2);
        }
        else
        {
            await peer.Hello();
            var (id, _) = await peer.Request("events.subscribe");
            await peer.Refuse(id);
        }

        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        if (mode == "bad-generation") StringAssert.Contains(ex.Message, "generation 1");
        if (mode == "refused-subscribe") StringAssert.Contains(ex.Message, "events.subscribe");
        Assert.IsFalse(ex.Message.Contains("Target no longer available", StringComparison.Ordinal));
        await peer.ExpectEnd();
    }

    [TestMethod]
    public async Task MissingHerdrCoreReportsNotFoundWithoutLeakingCandidateOutput()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\absent-pipe",
            ["PATH"] = @"C:\Tools"
        };
        int startingCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: (path, cmd, _) =>
            {
                Assert.AreEqual(HcCommand.Version, cmd);
                if (path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "UNRELATED_SECRET_VERSION"));
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(onStarting: () => startingCalls++));

        Assert.AreEqual(1, startingCalls);
        StringAssert.Contains(ex.Message, "herdr-core was not found");
        Assert.IsFalse(ex.Message.Contains("UNRELATED_SECRET_VERSION", StringComparison.Ordinal));
    }

    [TestMethod, DataRow("probe-timeout"), DataRow("permission-denied")]
    public async Task InconclusiveProbeErrorIsNotMisreportedAsNotInstalled(string kind)
    {
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\absent-pipe",
            ["PATH"] = @"C:\Tools"
        };
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: async (path, cmd, ct) =>
            {
                Assert.AreEqual(HcCommand.Version, cmd);
                if (path.EndsWith("herdr-core.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (kind == "permission-denied")
                        throw new UnauthorizedAccessException("SECRET_ACL_ERROR");
                    probeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return HcRunResult.NotFound.Value;
            });

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync();

        if (kind == "probe-timeout")
        {
            await probeEntered.Task.WaitAsync(Limit);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        Assert.IsFalse(ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(ex.Message.Contains("SECRET_ACL_ERROR", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TimedOutProbeContinuesToNextVerifiedCandidateWithinAggregateBudget()
    {
        using var peer = new Peer();
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath,
            ["PATH"] = @"C:\Hung;C:\Good"
        };
        var hungStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool started = false;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: async (_, _, ct) => started ? await peer.OpenStreamAsync(ct) : null,
            RunHc: async (path, cmd, ct) =>
            {
                if (cmd == HcCommand.Version)
                {
                    if (string.Equals(path, @"C:\Hung\herdr-core.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        hungStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    if (string.Equals(path, @"C:\Good\hc.exe", StringComparison.OrdinalIgnoreCase))
                        return new HcRunResult.Exited(0, "hc 0.1.23\n");
                    return HcRunResult.NotFound.Value;
                }
                Assert.AreEqual(@"C:\Good\hc.exe", path);
                started = true;
                return new HcRunResult.Exited(0, "");
            });

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync();
        await hungStarted.Task.WaitAsync(Limit);
        clock.Advance(TimeSpan.FromSeconds(1));
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task LookupAggregateBudgetCapsTotalProbeTimeAtFiveSeconds()
    {
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\absent-pipe",
            ["PATH"] = @"C:\D1;C:\D2;C:\D3;C:\D4"
        };
        var probed = new List<string>();
        TaskCompletionSource? currentProbe = null;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: async (path, cmd, ct) =>
            {
                Assert.AreEqual(HcCommand.Version, cmd);
                probed.Add(path);
                currentProbe?.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return HcRunResult.NotFound.Value;
            });

        var connector = new CoreConnector(io, clock);
        currentProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = connector.ConnectAsync();

        for (int i = 0; i < 5; i++)
        {
            await currentProbe.Task.WaitAsync(Limit);
            if (i < 4) currentProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        Assert.IsFalse(ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(5, probed.Count);
    }

    [TestMethod]
    public async Task StalledNonCooperativeCandidateIsBoundedAndLateResultNeverAcceptedOrStartsConnect()
    {
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\absent-pipe",
            ["PATH"] = @"\\slow-unc\share"
        };
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLateResult = new TaskCompletionSource<HcRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probed = new List<string>();

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: (path, cmd, _) =>
            {
                if (cmd == HcCommand.Connect)
                    throw new AssertFailedException("Late probe result after timeout must never launch connect.");
                probed.Add(path);
                if (path.EndsWith("herdr-core.exe", StringComparison.OrdinalIgnoreCase))
                {
                    probeEntered.TrySetResult();
                    // Ignores ct completely, simulating a stalled UNC probe that resolves late.
                    return releaseLateResult.Task;
                }
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync();
        await probeEntered.Task.WaitAsync(Limit);

        // 1 s probe budget moves past the stalled candidate even though it ignored ct.
        clock.Advance(TimeSpan.FromSeconds(1));
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));

        // Even when the stalled probe resolves late with a valid hc version, nothing accepts it or spawns connect.
        releaseLateResult.TrySetResult(new HcRunResult.Exited(0, "hc 0.1.23"));
        Assert.IsFalse(ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(2, probed.Count);
    }

    [TestMethod, DataRow(1), DataRow(42)]
    public async Task NonZeroStarterExitThrowsClientAuthoredMessageWithoutLeakingOutput(int exitCode)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\absent-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        int connectCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: (path, cmd, _) =>
            {
                if (cmd == HcCommand.Version && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23"));
                if (cmd == HcCommand.Connect)
                {
                    connectCalls++;
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(exitCode, "RAW_STDERR_SECRET"));
                }
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync());

        Assert.AreEqual(1, connectCalls);
        StringAssert.Contains(ex.Message, "logs");
        Assert.IsFalse(ex.Message.Contains("RAW_STDERR_SECRET", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task StarterDeadlineEnforcesThirtySecondWindowBeforeFailing()
    {
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\absent-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: async (path, cmd, ct) =>
            {
                if (cmd == HcCommand.Version && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    return new HcRunResult.Exited(0, "hc 0.1.23");
                if (cmd == HcCommand.Connect)
                {
                    connectEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return HcRunResult.NotFound.Value;
            });

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync();
        await connectEntered.Task.WaitAsync(Limit);

        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.IsFalse(connecting.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        StringAssert.Contains(ex.Message, "logs");
    }

    [TestMethod]
    public async Task PostStartAbsentPipeFailsWithoutSecondStartAttempt()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\still-absent",
            ["PATH"] = @"C:\Scoop\shims"
        };
        var openCalls = new List<(string Path, int TimeoutMs)>();
        int connectCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (endpoint, timeoutMs, _) =>
            {
                openCalls.Add((endpoint.Path, timeoutMs));
                return Task.FromResult<Stream?>(null);
            },
            RunHc: (path, cmd, _) =>
            {
                if (cmd == HcCommand.Version && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23"));
                if (cmd == HcCommand.Connect)
                {
                    connectCalls++;
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, ""));
                }
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync());

        Assert.AreEqual(1, connectCalls);
        CollectionAssert.AreEqual(new[] { (@"\\.\pipe\still-absent", 150), (@"\\.\pipe\still-absent", 2000) }, openCalls);
        StringAssert.Contains(ex.Message, "logs");
    }

    [TestMethod, DataRow("version-probe"), DataRow("starter"), DataRow("open-pipe")]
    public async Task CallerCancellationOverridesPhaseTimeoutsAndPropagates(string phase)
    {
        var clock = new FakeTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\cancel-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callerCts = new CancellationTokenSource();

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: async (_, _, ct) =>
            {
                if (phase == "open-pipe")
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return null;
            },
            RunHc: async (path, cmd, ct) =>
            {
                if (cmd == HcCommand.Version && path.EndsWith("herdr-core.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (phase == "version-probe")
                    {
                        entered.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    return new HcRunResult.Exited(0, "hc 0.1.23");
                }
                if (cmd == HcCommand.Connect && phase == "starter")
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return HcRunResult.NotFound.Value;
            });

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync(cancellationToken: callerCts.Token);
        await entered.Task.WaitAsync(Limit);
        callerCts.Cancel();

        clock.Advance(TimeSpan.FromSeconds(60));
        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Limit));
    }

    [TestMethod]
    [DataRow("live-stream")]
    [DataRow("busy-retry-live-stream")]
    [DataRow("post-start-live-stream")]
    [DataRow("explicit-null")]
    [DataRow("post-start-null")]
    [DataRow("access-denied")]
    [DataRow("final-lookup-notfound")]
    [DataRow("final-lookup-denied")]
    [DataRow("starter-nonzero")]
    public async Task CallerCancellationWinsOverReturnAndErrorRacesWithoutLeakingStreamOrExtraStarts(string race)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\race-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        using var callerCts = new CancellationTokenSource();
        TrackingStream? returnedStream = null;
        int openCalls = 0, connectCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) =>
            {
                openCalls++;
                if (race == "live-stream")
                {
                    returnedStream = new TrackingStream();
                    callerCts.Cancel();
                    return Task.FromResult<Stream?>(returnedStream);
                }
                if (race == "busy-retry-live-stream")
                {
                    if (openCalls == 1) throw new TimeoutException("busy");
                    returnedStream = new TrackingStream();
                    callerCts.Cancel();
                    return Task.FromResult<Stream?>(returnedStream);
                }
                if (race == "post-start-live-stream" && openCalls == 2)
                {
                    returnedStream = new TrackingStream();
                    callerCts.Cancel();
                    return Task.FromResult<Stream?>(returnedStream);
                }
                if (race == "explicit-null")
                {
                    callerCts.Cancel();
                    return Task.FromResult<Stream?>(null);
                }
                if (race == "access-denied")
                {
                    callerCts.Cancel();
                    throw new UnauthorizedAccessException("denied");
                }
                if (race == "post-start-null" && openCalls == 2)
                {
                    callerCts.Cancel();
                    return Task.FromResult<Stream?>(null);
                }
                return Task.FromResult<Stream?>(null);
            },
            RunHc: (path, cmd, _) =>
            {
                if (race is "live-stream" or "busy-retry-live-stream" or "explicit-null" or "access-denied")
                    throw new AssertFailedException("RunHc must not run on canceled initial or busy-retry open.");

                if (cmd == HcCommand.Version)
                {
                    if (race == "final-lookup-notfound" && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        callerCts.Cancel();
                        return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
                    }
                    if (race == "final-lookup-denied" && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        callerCts.Cancel();
                        throw new UnauthorizedAccessException("acl");
                    }
                    if (path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23"));
                    return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
                }

                connectCalls++;
                if (race == "starter-nonzero")
                {
                    callerCts.Cancel();
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(1, "boom"));
                }
                return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, ""));
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        string? explicitPipe = race == "explicit-null" ? @"\\.\pipe\race-explicit" : null;
        Action? onStarting = race is "live-stream" or "busy-retry-live-stream" or "explicit-null" or "access-denied" ? ForbiddenStarting : null;

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting, callerCts.Token).WaitAsync(Limit));

        if (returnedStream != null)
            Assert.AreEqual(1, returnedStream.DisposeCount);
        if (race is "post-start-null" or "post-start-live-stream" or "starter-nonzero")
            Assert.AreEqual(1, connectCalls);
        else
            Assert.AreEqual(0, connectCalls);
        if (race == "starter-nonzero")
            Assert.AreEqual(1, openCalls);
    }

    [TestMethod, DataRow("PATH", "SECRET_PATH_ACL"), DataRow("LOCALAPPDATA", "SECRET_LOCAL_IO")]
    public async Task SearchLocationEnvironmentErrorsReportInconclusiveInsteadOfNotInstalledWithoutLeakingRawText(string failingVar, string sentinel)
    {
        var io = new LaunchIo(
            ReadEnvironment: key =>
            {
                if (key == "HC_SOCKET") return @"\\.\pipe\env-err-absent";
                if (string.Equals(key, failingVar, StringComparison.OrdinalIgnoreCase))
                    throw failingVar == "PATH" ? new UnauthorizedAccessException(sentinel) : new IOException(sentinel);
                return null;
            },
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync().WaitAsync(Limit));

        Assert.IsFalse(ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(ex.Message.Contains(sentinel, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SearchLocationEnvironmentErrorStillFallsBackToRemainingVerifiedLocation()
    {
        using var peer = new Peer();
        bool started = false;
        var io = new LaunchIo(
            ReadEnvironment: key => key switch
            {
                "HC_SOCKET" => peer.PipePath,
                "PATH" => throw new UnauthorizedAccessException("SECRET_PATH_ACL"),
                "USERPROFILE" => @"C:\Users\alice",
                _ => null
            },
            ReadConfig: _ => null,
            OpenPipe: async (_, _, ct) => started ? await peer.OpenStreamAsync(ct) : null,
            RunHc: (path, cmd, _) =>
            {
                if (cmd == HcCommand.Version && string.Equals(path, @"C:\Users\alice\.cargo\bin\hc.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23"));
                if (cmd == HcCommand.Connect)
                {
                    Assert.AreEqual(@"C:\Users\alice\.cargo\bin\hc.exe", path);
                    started = true;
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, ""));
                }
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var connecting = connector.ConnectAsync();
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task StuckConfigReadTimesOutAtOverallCeilingWithoutCallerCancelOrHelperStart()
    {
        var clock = new FakeTimeProvider();
        using var configEntered = new ManualResetEventSlim(false);
        using var releaseConfig = new ManualResetEventSlim(false);
        using var configExited = new ManualResetEventSlim(false);

        var io = new LaunchIo(
            ReadEnvironment: key => key == "XDG_CONFIG_HOME" ? @"\\slow-share\cfg" : null,
            ReadConfig: _ =>
            {
                configEntered.Set();
                releaseConfig.Wait(TimeSpan.FromSeconds(10));
                try { return "socket = '\\\\.\\pipe\\late-config'"; }
                finally { configExited.Set(); }
            },
            OpenPipe: ForbiddenOpenPipe,
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync(onStarting: ForbiddenStarting);

        try
        {
            Assert.IsTrue(configEntered.Wait(Limit));
            clock.Advance(TimeSpan.FromSeconds(44));
            Assert.IsFalse(connecting.IsCompleted);

            clock.Advance(TimeSpan.FromSeconds(1));
            var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
            StringAssert.Contains(ex.Message, "Timed out");
            StringAssert.Contains(ex.Message, "configuration");

            // A late config read completing after the overall ceiling must never proceed to a pipe or helper.
            releaseConfig.Set();
            Assert.IsTrue(configExited.Wait(Limit));
        }
        finally
        {
            releaseConfig.Set();
        }
    }

    [TestMethod]
    public async Task OverallCeilingDuringOpenTranslatesToCoreExceptionWithoutCallerCancel()
    {
        var clock = new FakeTimeProvider();
        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var io = new LaunchIo(
            ReadEnvironment: key => key == "HC_SOCKET" ? @"\\.\pipe\stalled-open" : null,
            ReadConfig: _ => null,
            OpenPipe: async (_, _, ct) =>
            {
                openEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            },
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync(onStarting: ForbiddenStarting);
        await openEntered.Task.WaitAsync(Limit);

        clock.Advance(TimeSpan.FromSeconds(45));
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        StringAssert.Contains(ex.Message, "Timed out");
    }

    [TestMethod]
    public async Task StalledConfigReadDoesNotBlockCallerUiThreadAndCancelsPromptly()
    {
        var configEntered = new ManualResetEventSlim(false);
        var releaseConfig = new ManualResetEventSlim(false);
        using var callerCts = new CancellationTokenSource();

        var io = new LaunchIo(
            ReadEnvironment: key => key == "XDG_CONFIG_HOME" ? @"C:\slow-cfg" : null,
            ReadConfig: _ =>
            {
                configEntered.Set();
                releaseConfig.Wait(TimeSpan.FromSeconds(10));
                return null;
            },
            OpenPipe: ForbiddenOpenPipe,
            RunHc: ForbiddenRunHc);

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var callReturnedOnUi = new TaskCompletionSource<Task<CoreSession>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var uiThread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new SingleThreadUiContext());
            try
            {
                // Must return immediately without blocking on the stalled ReadConfig call.
                var task = connector.ConnectAsync(onStarting: ForbiddenStarting, cancellationToken: callerCts.Token);
                callReturnedOnUi.SetResult(task);
            }
            catch (Exception ex)
            {
                callReturnedOnUi.SetException(ex);
            }
        });
        uiThread.Start();

        try
        {
            var connecting = await callReturnedOnUi.Task.WaitAsync(Limit);
            Assert.IsTrue(configEntered.Wait(Limit), "ReadConfig should have started on a background thread.");
            Assert.IsFalse(connecting.IsCompleted);

            // Window teardown cancellation completes ConnectAsync promptly even while ReadConfig remains stalled.
            callerCts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Limit));
        }
        finally
        {
            releaseConfig.Set();
            uiThread.Join(Limit);
            configEntered.Dispose();
            releaseConfig.Dispose();
        }
    }

    [TestMethod]
    public async Task OnStartingRunsOffCallerUiThreadEvenWhenOpenPipeCompletesSynchronously()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\sync-miss"
        };
        var observed = new TaskCompletionSource<(int ThreadId, SynchronizationContext? SyncCtx)>(TaskCreationOptions.RunContinuationsAsynchronously);

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
            RunHc: (_, _, _) => Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value));

        var connector = new CoreConnector(io, new FakeTimeProvider());
        int uiThreadId = -1;
        var started = new TaskCompletionSource<Task<CoreSession>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var uiThread = new Thread(() =>
        {
            var uiCtx = new SingleThreadUiContext();
            uiThreadId = uiCtx.ThreadId;
            SynchronizationContext.SetSynchronizationContext(uiCtx);
            started.SetResult(connector.ConnectAsync(onStarting: () =>
                observed.TrySetResult((Environment.CurrentManagedThreadId, SynchronizationContext.Current))));
        });
        uiThread.Start();

        var connecting = await started.Task.WaitAsync(Limit);
        uiThread.Join(Limit);

        await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        var callbackThread = await observed.Task.WaitAsync(Limit);
        Assert.AreNotEqual(uiThreadId, callbackThread.ThreadId);
        Assert.IsNull(callbackThread.SyncCtx);
    }

    [TestMethod]
    public async Task ConnectorIsStatelessAcrossCalls()
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath,
            ["PATH"] = @"C:\Scoop\shims"
        };
        bool installed = false, started = false;
        int connectCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: async (_, _, ct) => started ? await peer.OpenStreamAsync(ct) : null,
            RunHc: (path, cmd, _) =>
            {
                if (!installed) return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
                if (cmd == HcCommand.Version && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23"));
                if (cmd == HcCommand.Connect)
                {
                    connectCalls++;
                    started = true;
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, ""));
                }
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync());

        installed = true;
        var connecting = connector.ConnectAsync();
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
        Assert.AreEqual(1, connectCalls);
    }

    [TestMethod, DataRow("config"), DataRow("session"), DataRow("userprofile-roaming")]
    public async Task DiscoveredConfigAndSessionPipeColdStartsThatExactPipe(string source)
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERNAME"] = "alice",
            ["HC_SESSION"] = "work",
            ["PATH"] = @"C:\Scoop\shims"
        };
        if (source == "userprofile-roaming")
            env["USERPROFILE"] = @"D:\Profiles\alice";
        else
            env["XDG_CONFIG_HOME"] = @"C:\cfg";

        string expectedConfigPath = source == "userprofile-roaming"
            ? @"D:\Profiles\alice\AppData\Roaming\herdr-core\config.toml"
            : @"C:\cfg\herdr-core\config.toml";
        string expectedPipe = source == "session"
            ? @"\\.\pipe\herdr-core-alice-work.sock"
            : peer.PipePath;
        var openedPaths = new List<string>();
        bool started = false;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: path =>
            {
                Assert.AreEqual(expectedConfigPath, path);
                return source == "session" ? null : $"socket = '{peer.PipePath}'";
            },
            OpenPipe: async (endpoint, _, ct) =>
            {
                openedPaths.Add(endpoint.Path);
                if (!started) return null;
                return await peer.OpenStreamAsync(ct);
            },
            RunHc: (path, cmd, _) =>
            {
                if (cmd == HcCommand.Version && path.EndsWith("hc.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc 0.1.23"));
                if (cmd == HcCommand.Connect)
                {
                    started = true;
                    return Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, ""));
                }
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new FakeTimeProvider());
        var connecting = connector.ConnectAsync();
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await using var session = await connecting.WaitAsync(Limit);

        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
        CollectionAssert.AreEqual(new[] { expectedPipe, expectedPipe }, openedPaths);
    }
}
