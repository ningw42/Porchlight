using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class CoreConnectorTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task WarmDiscoveredPipeConnectsDirectlyWithoutStartingOrRunningHc()
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath
        };
        var openCalls = new List<(string Path, int TimeoutMs)>();
        int startingCalls = 0, runHcCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (endpoint, timeoutMs, ct) =>
            {
                openCalls.Add((endpoint.Path, timeoutMs));
                Assert.AreEqual(peer.PipePath, endpoint.Path);
                return peer.OpenStreamAsync(ct)!;
            },
            RunHc: (_, _, _) =>
            {
                runHcCalls++;
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var connecting = connector.ConnectAsync(onStarting: () => startingCalls++);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Terminals.Single().Address);
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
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
        int startingCalls = 0, runHcCalls = 0;
        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (endpoint, timeoutMs, _) =>
            {
                openCalls.Add((endpoint.Path, timeoutMs));
                return Task.FromResult<Stream?>(null);
            },
            RunHc: (_, _, _) =>
            {
                runHcCalls++;
                return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value);
            });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting: () => startingCalls++));

        StringAssert.Contains(ex.Message, "selected pipe");
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
        Assert.AreEqual(1, openCalls.Count);
        Assert.AreEqual(explicitPipe, openCalls[0].Path);
        Assert.AreEqual(2000, openCalls[0].TimeoutMs);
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

        var connector = new CoreConnector(io, new ManualTimeProvider());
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
        Assert.AreEqual(Peer.Address, session.Terminals.Single().Address);
        Assert.AreEqual(1, startingCalls);
        Assert.AreEqual("open:150", events[0]);
        Assert.AreEqual("starting", events[1]);
        Assert.IsTrue(events[2].StartsWith("run:Version:", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { (peer.PipePath, 150), (peer.PipePath, 2000) }, openCalls);

        // Verify exact candidate order, deduplication, and relative/empty filtering up to winner.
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
        int startingCalls = 0, runHcCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, timeoutMs, ct) =>
            {
                openCalls.Add(timeoutMs);
                if (openCalls.Count == 1) throw new TimeoutException("pipe busy");
                return peer.OpenStreamAsync(ct)!;
            },
            RunHc: (_, _, _) => { runHcCalls++; return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value); });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var connecting = connector.ConnectAsync(onStarting: () => startingCalls++);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();

        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Terminals.Single().Address);
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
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
        int startingCalls = 0, runHcCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, timeoutMs, _) =>
            {
                openCalls.Add(timeoutMs);
                if (openCalls.Count == 1 || !secondReturnsNull) throw new TimeoutException("SECRET_BUSY_DETAIL");
                return Task.FromResult<Stream?>(null);
            },
            RunHc: (_, _, _) => { runHcCalls++; return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value); });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(onStarting: () => startingCalls++));

        Assert.IsFalse(ex.Message.Contains("SECRET_BUSY_DETAIL", StringComparison.Ordinal));
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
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
        int openCalls = 0, startingCalls = 0, runHcCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) =>
            {
                openCalls++;
                throw new UnauthorizedAccessException("SECRET_OS_DACL_DETAIL");
            },
            RunHc: (_, _, _) => { runHcCalls++; return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value); });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting: () => startingCalls++));

        StringAssert.Contains(ex.Message, "Access denied");
        Assert.IsFalse(ex.Message.Contains("SECRET_OS_DACL_DETAIL", StringComparison.Ordinal));
        Assert.AreEqual(1, openCalls);
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
    }

    [TestMethod]
    public async Task UnexpectedPipeIoErrorFailsClosedWithoutLeakingRawMessage()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = @"\\.\pipe\broken-pipe",
            ["PATH"] = @"C:\Scoop\shims"
        };
        int startingCalls = 0, runHcCalls = 0;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: (_, _, _) => throw new IOException("SECRET_KERNEL_ERROR_42"),
            RunHc: (_, _, _) => { runHcCalls++; return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value); });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(onStarting: () => startingCalls++));

        Assert.IsFalse(ex.Message.Contains("SECRET_KERNEL_ERROR_42", StringComparison.Ordinal));
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
    }

    [TestMethod, DataRow("invalid-pipe"), DataRow("invalid-hc-socket"), DataRow("invalid-hc-session"),
     DataRow("malformed-config"), DataRow("unreadable-config")]
    public async Task ConfigurationErrorsTranslateToCoreExceptionWithoutTouchingPipeOrHc(string kind)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["XDG_CONFIG_HOME"] = @"C:\cfg",
            ["USERNAME"] = "alice"
        };
        string? explicitPipe = null;
        if (kind == "invalid-pipe") explicitPipe = @"\\remote\pipe\evil";
        if (kind == "invalid-hc-socket") env["HC_SOCKET"] = "/tmp/unix.sock";
        if (kind == "invalid-hc-session") env["HC_SESSION"] = "bad/session";

        int openCalls = 0, startingCalls = 0, runHcCalls = 0;
        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => kind switch
            {
                "malformed-config" => "[[broken",
                "unreadable-config" => throw new UnauthorizedAccessException("SECRET_FS_PATH"),
                _ => null
            },
            OpenPipe: (_, _, _) => { openCalls++; return Task.FromResult<Stream?>(null); },
            RunHc: (_, _, _) => { runHcCalls++; return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value); });

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitPipe, onStarting: () => startingCalls++));

        Assert.IsFalse(ex.Message.Contains("SECRET_FS_PATH", StringComparison.Ordinal));
        Assert.AreEqual(0, openCalls);
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
    }

    [TestMethod, DataRow("slow-hello"), DataRow("bad-generation"), DataRow("refused-subscribe")]
    public async Task ConnectedPipeProtocolFailuresDisposePipeAndNeverStartCore(string mode)
    {
        using var peer = new Peer();
        var clock = new ManualTimeProvider();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HC_SOCKET"] = peer.PipePath,
            ["PATH"] = @"C:\Scoop\shims"
        };
        int startingCalls = 0, runHcCalls = 0;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: _ => null,
            OpenPipe: async (_, _, ct) =>
            {
                var s = await peer.OpenStreamAsync(ct);
                connected.TrySetResult();
                return s;
            },
            RunHc: (_, _, _) => { runHcCalls++; return Task.FromResult<HcRunResult>(HcRunResult.NotFound.Value); });

        var connector = new CoreConnector(io, clock);
        var connecting = connector.ConnectAsync(onStarting: () => startingCalls++);
        await connected.Task.WaitAsync(Limit);

        if (mode == "slow-hello")
        {
            await peer.ReadHelloRequestAsync();
            await clock.WaitForActiveTimerAsync().WaitAsync(Limit);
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
        Assert.AreEqual(0, startingCalls);
        Assert.AreEqual(0, runHcCalls);
        await peer.ExpectEnd();
    }

    [TestMethod]
    public async Task MissingHerdrReportsNotFoundWithoutLeakingCandidateOutput()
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

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(onStarting: () => startingCalls++));

        Assert.AreEqual(1, startingCalls);
        StringAssert.Contains(ex.Message, "not found");
        Assert.IsFalse(ex.Message.Contains("UNRELATED_SECRET_VERSION", StringComparison.Ordinal));
    }

    [TestMethod, DataRow("probe-timeout"), DataRow("permission-denied")]
    public async Task InconclusiveProbeErrorIsNotMisreportedAsNotInstalled(string kind)
    {
        var clock = new ManualTimeProvider();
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
        var clock = new ManualTimeProvider();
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
        Assert.AreEqual(Peer.Address, session.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task LookupAggregateBudgetCapsTotalProbeTimeAtFiveSeconds()
    {
        var clock = new ManualTimeProvider();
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

        // Advance 1 s per hung candidate; the 5 s aggregate cap stops the search after 5 candidates
        // instead of probing all 8 candidates.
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

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync());

        Assert.AreEqual(1, connectCalls);
        StringAssert.Contains(ex.Message, "logs");
        Assert.IsFalse(ex.Message.Contains("RAW_STDERR_SECRET", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task StarterDeadlineEnforcesThirtySecondWindowBeforeFailing()
    {
        var clock = new ManualTimeProvider();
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

        // 29 s is still inside herdr-core's two sequential 15 s waits.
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

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync());

        Assert.AreEqual(1, connectCalls);
        CollectionAssert.AreEqual(new[] { (@"\\.\pipe\still-absent", 150), (@"\\.\pipe\still-absent", 2000) }, openCalls);
        StringAssert.Contains(ex.Message, "logs");
    }

    [TestMethod, DataRow("version-probe"), DataRow("starter"), DataRow("open-pipe")]
    public async Task CallerCancellationOverridesPhaseTimeoutsAndPropagates(string phase)
    {
        var clock = new ManualTimeProvider();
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

        // Even if the phase deadline also fires, caller cancellation wins.
        clock.Advance(TimeSpan.FromSeconds(60));
        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Limit));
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

        var connector = new CoreConnector(io, new ManualTimeProvider());
        await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync());

        installed = true;
        var connecting = connector.ConnectAsync();
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await using var session = await connecting.WaitAsync(Limit);
        Assert.AreEqual(Peer.Address, session.Terminals.Single().Address);
        Assert.AreEqual(1, connectCalls);
    }

    [TestMethod, DataRow("config"), DataRow("session")]
    public async Task DiscoveredConfigAndSessionPipeColdStartsThatExactPipe(string source)
    {
        using var peer = new Peer();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["XDG_CONFIG_HOME"] = @"C:\cfg",
            ["USERNAME"] = "alice",
            ["HC_SESSION"] = "work",
            ["PATH"] = @"C:\Scoop\shims"
        };
        string expectedPipe = source == "config"
            ? peer.PipePath
            : @"\\.\pipe\herdr-core-alice-work.sock";
        var openedPaths = new List<string>();
        bool started = false;

        var io = new LaunchIo(
            ReadEnvironment: key => env.GetValueOrDefault(key),
            ReadConfig: path =>
            {
                Assert.AreEqual(@"C:\cfg\herdr-core\config.toml", path);
                return source == "config" ? $"socket = '{peer.PipePath}'" : null;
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

        var connector = new CoreConnector(io, new ManualTimeProvider());
        var connecting = connector.ConnectAsync();
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await using var session = await connecting.WaitAsync(Limit);

        Assert.AreEqual(Peer.Address, session.Terminals.Single().Address);
        CollectionAssert.AreEqual(new[] { expectedPipe, expectedPipe }, openedPaths);
    }
}
