using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
[SupportedOSPlatform("windows6.0.6000")]
public class WindowsLaunchTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    static HcCommand CommandFor(bool version) => version ? HcCommand.Version : HcCommand.Connect;

    /// Pins an OS SafeProcessHandle before validating PID, start time, and executable path,
    /// so assertions and direct-process cleanup stay bound to the verified fixture instance.
    sealed class VerifiedProcess : IDisposable
    {
        readonly Process handle;

        private VerifiedProcess(Process handle) => this.handle = handle;

        public bool IsAlive
        {
            get
            {
                try { return !handle.HasExited; }
                catch (InvalidOperationException) { return false; }
            }
        }

        public async Task WaitForExitAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try { await handle.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                Assert.Fail($"Expected verified fixture process {handle.Id} to exit within {timeout}.");
            }
        }

        public void KillIfAlive()
        {
            try
            {
                if (!handle.HasExited)
                {
                    handle.Kill(entireProcessTree: false);
                    handle.WaitForExit(2000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        public static VerifiedProcess? TryOpen(string identityFile, string expectedExePath)
        {
            if (!File.Exists(identityFile)) return null;
            // The atomic rename can be visible before Windows closes the publisher's delete handle.
            using var identity = new StreamReader(new FileStream(identityFile, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete));
            if (!int.TryParse(identity.ReadLine(), out int pid) || !long.TryParse(identity.ReadLine(), out long expectedTicks))
                return null;

            Process proc;
            try { proc = Process.GetProcessById(pid); }
            catch (ArgumentException) { return null; }

            try
            {
                // Force acquisition and retention of a real OS process handle BEFORE checking identity
                // so the kernel cannot recycle the process object underneath subsequent checks or Kill().
                var pinned = proc.SafeHandle;
                if (pinned.IsInvalid || pinned.IsClosed) { proc.Dispose(); return null; }
                if (proc.HasExited) { proc.Dispose(); return null; }
                if (proc.StartTime.ToUniversalTime().Ticks != expectedTicks) { proc.Dispose(); return null; }
                if (!string.Equals(proc.MainModule?.FileName, expectedExePath, StringComparison.OrdinalIgnoreCase))
                {
                    proc.Dispose();
                    return null;
                }
                return new VerifiedProcess(proc);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                proc.Dispose();
                return null;
            }
        }

        public void Dispose() => handle.Dispose();
    }

    sealed class FakeHcSandbox : IDisposable
    {
        readonly List<VerifiedProcess> tracked = [];
        readonly HashSet<string> trackedFiles = new(StringComparer.OrdinalIgnoreCase);

        public string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(),
            "porchlight-fakehc-" + Guid.NewGuid().ToString("N"));

        public string ExePath { get; }

        public FakeHcSandbox(string mode, string exeName = "Porchlight.FakeHc.exe")
        {
            ExePath = Path.Combine(DirectoryPath, exeName);
            Directory.CreateDirectory(DirectoryPath);
            var sourceDir = Path.Combine(AppContext.BaseDirectory, "FakeHc");
            foreach (var file in Directory.EnumerateFiles(sourceDir, "Porchlight.FakeHc.*"))
                File.Copy(file, Path.GetExtension(file) == ".exe" ? ExePath : Path.Combine(DirectoryPath, Path.GetFileName(file)));
            File.Copy(typeof(WindowsLaunch).Assembly.Location, Path.Combine(DirectoryPath, "Porchlight.Core.dll"));
            File.WriteAllText(Path.Combine(DirectoryPath, "mode.txt"), mode);
        }

        public async Task<VerifiedProcess> WaitForProcessAsync(string identityFileName, TimeSpan timeout)
        {
            var path = Path.Combine(DirectoryPath, identityFileName);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (File.Exists(path))
                {
                    var verified = VerifiedProcess.TryOpen(path, ExePath);
                    if (verified != null)
                    {
                        tracked.Add(verified);
                        trackedFiles.Add(identityFileName);
                        return verified;
                    }
                    throw new InvalidOperationException($"Fixture process in {identityFileName} exited before handle verification.");
                }
                await Task.Delay(15);
            }
            throw new TimeoutException($"FakeHc did not publish {identityFileName} within {timeout}.");
        }

        public async Task ReleaseLaunchersAsync(bool multiHop = false)
        {
            var wrapper = await WaitForProcessAsync("parent.pid", Limit);
            var intermediate = multiHop ? await WaitForProcessAsync("intermediate.pid", Limit) : null;
            File.WriteAllText(Path.Combine(DirectoryPath, "release"), "");
            await wrapper.WaitForExitAsync(Limit);
            if (intermediate is not null) await intermediate.WaitForExitAsync(Limit);
        }

        public void Dispose()
        {
            // Terminate already-pinned verified handles directly first, then check any untracked fixture files.
            foreach (var proc in tracked)
            {
                proc.KillIfAlive();
                proc.Dispose();
            }
            tracked.Clear();
            foreach (var name in new[] { "child.pid", "intermediate.pid", "parent.pid" })
            {
                if (trackedFiles.Contains(name)) continue;
                using var extra = VerifiedProcess.TryOpen(Path.Combine(DirectoryPath, name), ExePath);
                extra?.KillIfAlive();
            }
            trackedFiles.Clear();
            try
            {
                if (Directory.Exists(DirectoryPath))
                    Directory.Delete(DirectoryPath, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task OpenPipeReturnsNullOnlyForConfirmedAbsentPipeAndThrowsTimeoutForBusyPipe()
    {
        var absentEndpoint = CoreEndpoint.Select(CoreEndpoint.Prefix + "porchlight-winlaunch-absent-" + Guid.NewGuid().ToString("N"));
        var absent = await WindowsLaunch.OpenPipeAsync(absentEndpoint, 80, CancellationToken.None).WaitAsync(Limit);
        Assert.IsNull(absent);

        string busyName = "porchlight-winlaunch-busy-" + Guid.NewGuid().ToString("N");
        var busyEndpoint = CoreEndpoint.Select(CoreEndpoint.Prefix + busyName);
        using var server = new NamedPipeServerStream(
            busyName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accept = server.WaitForConnectionAsync();
        using var occupant = new NamedPipeClientStream(
            ".",
            busyName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);
        await occupant.ConnectAsync(2000);
        await accept.WaitAsync(Limit);

        await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            WindowsLaunch.OpenPipeAsync(busyEndpoint, 100, CancellationToken.None).WaitAsync(Limit));
    }

    [TestMethod]
    public async Task OpenPipeReportsAccessDeniedForOneWayPipeRatherThanAbsence()
    {
        string name = "porchlight-winlaunch-denied-" + Guid.NewGuid().ToString("N");
        var endpoint = CoreEndpoint.Select(CoreEndpoint.Prefix + name);
        // A read-only server denies the gateway client's duplex open without changing any ACLs.
        using var server = new NamedPipeServerStream(name, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            WindowsLaunch.OpenPipeAsync(endpoint, 100, CancellationToken.None).WaitAsync(Limit));
    }

    [TestMethod]
    public async Task OpenPipeConnectsToListeningSameUserPipe()
    {
        using var peer = new Peer();
        var openTask = WindowsLaunch.OpenPipeAsync(CoreEndpoint.Select(peer.PipePath), 2000, CancellationToken.None);
        var acceptTask = peer.ReadHelloRequestAsync();
        using var stream = await openTask.WaitAsync(Limit);
        Assert.IsNotNull(stream);
        await stream.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"hello\",\"params\":{\"framed\":true}}\n"u8.ToArray());
        await acceptTask.WaitAsync(Limit);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ReservedAnonymousPipeFailsClosedThroughRealProductionAdapter(bool explicitTarget)
    {
        var io = WindowsLaunch.Io with
        {
            ReadEnvironment = key => key == "HC_SOCKET" ? @"\\.\pipe\ANONYMOUS" : null,
            ReadConfig = _ => null
        };
        var connector = new CoreConnector(io, new FakeTimeProvider());
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() =>
            connector.ConnectAsync(explicitTarget ? @"\\.\pipe\anonymous" : null).WaitAsync(Limit));
        StringAssert.Contains(ex.Message, "local Windows core pipe");
    }

    [TestMethod]
    public async Task RunHcReturnsNotFoundForMissingExecutableWithoutSpawning()
    {
        string missing = Path.Combine(Path.GetTempPath(), "porchlight-missing-" + Guid.NewGuid().ToString("N"), "hc.exe");
        var result = await WindowsLaunch.RunHcAsync(missing, HcCommand.Version, CancellationToken.None).WaitAsync(Limit);
        Assert.IsInstanceOfType<HcRunResult.NotFound>(result);
    }

    [TestMethod]
    public async Task RunHcReportsInvalidExecutableAsWin32Failure()
    {
        using var sandbox = new FakeHcSandbox("sentinel");
        var invalid = Path.Combine(sandbox.DirectoryPath, "invalid.exe");
        File.WriteAllText(invalid, "not an executable");
        await Assert.ThrowsExactlyAsync<Win32Exception>(() =>
            WindowsLaunch.RunHcAsync(invalid, HcCommand.Version, CancellationToken.None).WaitAsync(Limit));
    }

    [TestMethod]
    public async Task RunHcThrowsUnauthorizedAccessForPermissionDeniedCandidateAndConnectorDoesNotReportNotFound()
    {
        string restrictedDir = Path.Combine(Path.GetTempPath(), "porchlight-acl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(restrictedDir);
        string blockedCandidate = Path.Combine(restrictedDir, "herdr-core.exe");
        File.WriteAllBytes(blockedCandidate, []);
        var identity = WindowsIdentity.GetCurrent().User!;
        var fileDeny = new FileSystemAccessRule(
            identity,
            FileSystemRights.ReadData | FileSystemRights.ExecuteFile | FileSystemRights.ReadAttributes,
            AccessControlType.Deny);
        var dirDeny = new FileSystemAccessRule(
            identity,
            FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes,
            AccessControlType.Deny);
        var dirInfo = new DirectoryInfo(restrictedDir);
        var fileInfo = new FileInfo(blockedCandidate);
        try
        {
            var fileAcl = fileInfo.GetAccessControl();
            fileAcl.AddAccessRule(fileDeny);
            fileInfo.SetAccessControl(fileAcl);

            // 1. File-level execute denial (GetFileAttributesW sees file, CreateProcess hits ERROR_ACCESS_DENIED).
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                WindowsLaunch.RunHcAsync(blockedCandidate, HcCommand.Version, CancellationToken.None).WaitAsync(Limit));

            // 2. Directory + file attribute denial where File.Exists silently returns false:
            // GetFileAttributesW must still surface UnauthorizedAccessException instead of NotFound.
            var dirAcl = dirInfo.GetAccessControl();
            dirAcl.AddAccessRule(dirDeny);
            dirInfo.SetAccessControl(dirAcl);
            Assert.IsFalse(File.Exists(blockedCandidate), "Expected File.Exists to swallow ACL denial.");
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                WindowsLaunch.RunHcAsync(blockedCandidate, HcCommand.Version, CancellationToken.None).WaitAsync(Limit));

            // Through CoreConnector, that inconclusive permission error is not misreported as "not installed".
            var io = new LaunchIo(
                ReadEnvironment: key => key switch
                {
                    "HC_SOCKET" => @"\\.\pipe\acl-absent",
                    "PATH" => restrictedDir,
                    _ => null
                },
                ReadConfig: _ => null,
                OpenPipe: (_, _, _) => Task.FromResult<Stream?>(null),
                RunHc: WindowsLaunch.RunHcAsync);
            var connector = new CoreConnector(io, new FakeTimeProvider());
            var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connector.ConnectAsync().WaitAsync(Limit));
            Assert.IsFalse(ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            var dirAcl = dirInfo.GetAccessControl();
            dirAcl.RemoveAccessRule(dirDeny);
            dirInfo.SetAccessControl(dirAcl);
            var fileAcl = fileInfo.GetAccessControl();
            fileAcl.RemoveAccessRule(fileDeny);
            fileInfo.SetAccessControl(fileAcl);
            Directory.Delete(restrictedDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task RunHcVersionReadsBoundedPrefixAndDrainsLargeOutputWithoutDeadlock()
    {
        using var sandbox = new FakeHcSandbox("version-ok");
        var result = await WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Version, CancellationToken.None).WaitAsync(Limit);
        var exited = result as HcRunResult.Exited;
        Assert.IsNotNull(exited);
        Assert.AreEqual(0, exited.ExitCode);
        StringAssert.StartsWith(exited.StdoutPrefix, "hc 0.1.23-fake");
        Assert.AreEqual(64, exited.StdoutPrefix.Length);
    }

    [TestMethod, DataRow("hc.exe"), DataRow("herdr-core.exe")]
    public async Task VersionProbeInsideOuterJobReadsNestedShimOutput(string shimName)
    {
        // Run the inner WindowsLaunch caller in a disposable probe job, never assign the test host.
        using var caller = new FakeHcSandbox("nested-caller");
        using var shim = new FakeHcSandbox("version-shim", shimName);
        File.WriteAllText(Path.Combine(caller.DirectoryPath, "candidate.txt"), shim.ExePath);
        // Allow three cold apphost starts; timing is covered by the cancellation tests.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await WindowsLaunch.RunHcAsync(caller.ExePath, HcCommand.Version, cts.Token).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(new HcRunResult.Exited(0, "hc 0.1.23-shim"), result);
    }

    [TestMethod]
    public async Task RunHcConnectClosesStdinImmediatelyAndDiscardsOutput()
    {
        using var sandbox = new FakeHcSandbox("connect-eof-exit");
        var result = await WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Connect, CancellationToken.None).WaitAsync(Limit);
        var exited = result as HcRunResult.Exited;
        Assert.IsNotNull(exited);
        Assert.AreEqual(0, exited.ExitCode);
        Assert.AreEqual("", exited.StdoutPrefix);

        var observed = File.ReadAllText(Path.Combine(sandbox.DirectoryPath, "result.txt"));
        var expectedHcSocket = Environment.GetEnvironmentVariable("HC_SOCKET") ?? "<null>";
        Assert.AreEqual($"stdin=0;hc_socket={expectedHcSocket}", observed);
    }

    [TestMethod]
    public async Task ConcurrentLaunchesDoNotInheritUnrelatedPipeHandles()
    {
        using var probe = new FakeHcSandbox("version-hang-tree");
        using var starter = new FakeHcSandbox("connect-shim-cancel");
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var cts = new CancellationTokenSource();
        var version = WindowsLaunch.RunHcAsync(probe.ExePath, HcCommand.Version, cts.Token);
        var connect = WindowsLaunch.RunHcAsync(starter.ExePath, HcCommand.Connect, cts.Token);
        try
        {
            var probeChild = await probe.WaitForProcessAsync("child.pid", Limit);
            var starterChild = await starter.WaitForProcessAsync("child.pid", Limit);
            // No process should have inherited our extra writer. EOF must arrive while
            // both process trees are still alive, not just when the commands are canceled.
            pipe.DisposeLocalCopyOfClientHandle();
            Assert.AreEqual(-1, await Task.Run(pipe.ReadByte).WaitAsync(Limit));
            Assert.IsTrue(probeChild.IsAlive && starterChild.IsAlive);
        }
        finally
        {
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => version.WaitAsync(Limit));
            await Assert.ThrowsAsync<OperationCanceledException>(() => connect.WaitAsync(Limit));
        }
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task NormalExitStopsOnlyVersionDescendants(bool version)
    {
        using var sandbox = new FakeHcSandbox("exit-with-worker");
        using var cts = new CancellationTokenSource(Limit);
        var run = WindowsLaunch.RunHcAsync(sandbox.ExePath, CommandFor(version), cts.Token);
        var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
        Assert.IsTrue(child.IsAlive);
        await sandbox.ReleaseLaunchersAsync();

        var result = await run.WaitAsync(Limit);
        Assert.AreEqual(new HcRunResult.Exited(0, version ? "hc 0.1.23-fake" : ""), result);
        if (version) await child.WaitForExitAsync(TimeSpan.FromSeconds(2));
        else Assert.IsTrue(child.IsAlive, "A successful connect must leave the daemon running.");
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task RunHcPreCanceledTokenThrowsWithoutSpawning(bool version)
    {
        using var sandbox = new FakeHcSandbox("sentinel");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            WindowsLaunch.RunHcAsync(sandbox.ExePath, CommandFor(version), cts.Token));
        Assert.IsFalse(File.Exists(Path.Combine(sandbox.DirectoryPath, "invoked.txt")));
    }

    [TestMethod]
    public async Task RunHcVersionCancellationKillsEntireProcessTree()
    {
        using var sandbox = new FakeHcSandbox("version-hang-tree");
        using var cts = new CancellationTokenSource();
        var runTask = WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Version, cts.Token);

        var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
        var parent = await sandbox.WaitForProcessAsync("parent.pid", Limit);
        Assert.IsTrue(child.IsAlive);

        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));
        await parent.WaitForExitAsync(Limit);
        await child.WaitForExitAsync(Limit);
    }

    [TestMethod]
    [DataRow("version-wrapper-exits-worker-hangs", false)]
    [DataRow("version-multi-hop", true)]
    [DataRow("version-shim-worker", true)]
    public async Task RunHcVersionWrapperExitsFirstCancelsPromptlyAndKillsWorkerHoldingStdout(string mode, bool multiHop)
    {
        using var sandbox = new FakeHcSandbox(mode);
        using var cts = new CancellationTokenSource();
        var runTask = WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Version, cts.Token);

        var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
        await sandbox.ReleaseLaunchersAsync(multiHop);
        Assert.IsTrue(child.IsAlive);
        Assert.IsFalse(runTask.IsCompleted);

        var sw = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(3)));
        sw.Stop();
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(2), $"Cancellation took {sw.Elapsed}, likely blocked on inherited stdout.");
        await child.WaitForExitAsync(TimeSpan.FromSeconds(2));
    }

    static Task<CoreSession> StartDiscovery(string path, FakeTimeProvider clock, CancellationToken token, bool exhaustLookupBudget = false)
    {
        var io = WindowsLaunch.Io with
        {
            ReadEnvironment = key =>
            {
                if (key == "HC_SOCKET") return @"\\.\pipe\absent-probe";
                if (key != "PATH") return null;
                // Consume lookup time before the candidate timer starts so only the
                // aggregate budget expires when we advance the final half second.
                if (exhaustLookupBudget) clock.Advance(TimeSpan.FromMilliseconds(4500));
                return path;
            },
            ReadConfig = _ => null,
            OpenPipe = (_, _, _) => Task.FromResult<Stream?>(null)
        };
        return new CoreConnector(io, clock).ConnectAsync(cancellationToken: token);
    }

    [TestMethod]
    [DataRow("version-hang-tree", false)]
    [DataRow("version-wrapper-exits-worker-hangs", false)]
    [DataRow("version-wrapper-exits-worker-hangs", true)]
    public async Task DiscoveryBudgetStopsPathProbeWorkerBeforeSandboxCleanup(string mode, bool exhaustLookupBudget)
    {
        using var sandbox = new FakeHcSandbox(mode, "hc.exe");
        var clock = new FakeTimeProvider();
        var connecting = StartDiscovery(sandbox.DirectoryPath, clock, CancellationToken.None, exhaustLookupBudget);
        var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
        if (mode == "version-hang-tree")
            await sandbox.WaitForProcessAsync("parent.pid", Limit);
        else
            await sandbox.ReleaseLaunchersAsync();
        Assert.IsTrue(child.IsAlive);
        Assert.IsFalse(connecting.IsCompleted);

        clock.Advance(exhaustLookupBudget ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting.WaitAsync(Limit));
        StringAssert.Contains(error.Message, exhaustLookupBudget ? "Timed out searching" : "Could not verify");
        await child.WaitForExitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task DiscoveryStopsTimedOutWorkerWhileProbingNextPathDirectory()
    {
        using var first = new FakeHcSandbox("version-wrapper-exits-worker-hangs", "hc.exe");
        using var next = new FakeHcSandbox("version-hang-tree", "herdr-core.exe");
        using var cts = new CancellationTokenSource();
        var clock = new FakeTimeProvider();
        var connecting = StartDiscovery($"{first.DirectoryPath};{next.DirectoryPath}", clock, cts.Token);
        var worker = await first.WaitForProcessAsync("child.pid", Limit);
        await first.ReleaseLaunchersAsync();
        Assert.IsTrue(worker.IsAlive);

        clock.Advance(TimeSpan.FromSeconds(1));
        var nextWorker = await next.WaitForProcessAsync("child.pid", Limit);
        await worker.WaitForExitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(nextWorker.IsAlive);
        Assert.IsFalse(connecting.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Limit));
        await nextWorker.WaitForExitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task RunHcStalledPreflightCancelsPromptlyWithoutEverSpawningProcess(bool version)
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var acquireCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        bool spawnCalled = false;

        var runTask = WindowsLaunch.RunHcAsync(
            @"\\slow-unc\share\hc.exe",
            CommandFor(version),
            cts.Token,
            preflightPath: _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return true;
            },
            startProcess: (_, _, _) =>
            {
                spawnCalled = true;
                throw new AssertFailedException("Spawn after preflight cancellation.");
            },
            acquireCompleted: acquireCompleted);

        try
        {
            Assert.IsTrue(entered.Wait(Limit));
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));

            // Release the stalled preflight and await completion of the entire acquire worker (including
            // the post-preflight cancellation gate and any spawn path) before asserting zero spawn.
            release.Set();
            await acquireCompleted.Task.WaitAsync(Limit);
            Assert.IsFalse(spawnCalled, "Stalled preflight unblocking after cancel must never spawn a process.");
        }
        finally
        {
            release.Set();
        }
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task RunHcCancellationStopsProbeBeforeOrDuringHandoff(bool cancelBeforeStart)
    {
        using var sandbox = new FakeHcSandbox("version-hang-tree");
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var acquireCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        using var handoff = new ManualResetEventSlim(false);

        var runTask = WindowsLaunch.RunHcAsync(
            sandbox.ExePath,
            HcCommand.Version,
            cts.Token,
            preflightPath: _ => true,
            startProcess: (path, command, token) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                // Simulate a non-cooperative late start in the first case. In the second,
                // the real cancellation registration must work before we return the process.
                var process = HcProcess.Start(path, command, cancelBeforeStart ? CancellationToken.None : token);
                handoff.Wait(TimeSpan.FromSeconds(10));
                return process;
            },
            acquireCompleted: acquireCompleted);

        try
        {
            Assert.IsTrue(entered.Wait(Limit));
            if (cancelBeforeStart)
            {
                cts.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));
            }

            release.Set();
            var parent = await sandbox.WaitForProcessAsync("parent.pid", Limit);
            var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
            if (cancelBeforeStart)
            {
                // The abandoned acquisition worker must dispose a late start itself.
                handoff.Set();
                await acquireCompleted.Task.WaitAsync(Limit);
            }
            else
            {
                // Neither WaitForResultAsync nor disposal can run while handoff is blocked.
                cts.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));
            }
            await parent.WaitForExitAsync(TimeSpan.FromSeconds(2));
            await child.WaitForExitAsync(TimeSpan.FromSeconds(2));
            if (!cancelBeforeStart) Assert.IsFalse(acquireCompleted.Task.IsCompleted, "Handoff was released too early.");
        }
        finally
        {
            release.Set();
            handoff.Set();
            await acquireCompleted.Task.WaitAsync(Limit);
        }
    }

    [TestMethod]
    public async Task RunHcConnectCancellationCompletesPromptlyWithoutBlockingOnInheritedStdioOrKillingDetachedChild()
    {
        using var sandbox = new FakeHcSandbox("connect-shim-cancel");
        using var cts = new CancellationTokenSource();
        var runTask = WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Connect, cts.Token);

        var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
        var parent = await sandbox.WaitForProcessAsync("parent.pid", Limit);
        Assert.IsTrue(child.IsAlive);

        var sw = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(3)));
        sw.Stop();

        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(2), $"Cancellation took {sw.Elapsed}, likely blocked on inherited stdio.");
        await parent.WaitForExitAsync(Limit);
        Assert.IsTrue(child.IsAlive, "connect cancellation must not tree-kill a child/detached process.");
    }
}
