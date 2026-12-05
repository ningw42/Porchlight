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
public class WindowsLaunchTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// Owns a verified OS Process handle whose PID, start time, and executable path match our fixture,
    /// so assertions and cleanup never touch an unrelated process after PID reuse.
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
                    handle.Kill(entireProcessTree: true);
                    handle.WaitForExit(2000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        public static VerifiedProcess? TryOpen(string identityFile, string expectedExePath)
        {
            if (!File.Exists(identityFile)) return null;
            var lines = File.ReadAllLines(identityFile);
            if (lines.Length < 2 || !int.TryParse(lines[0], out int pid) || !long.TryParse(lines[1], out long expectedTicks))
                return null;

            Process proc;
            try { proc = Process.GetProcessById(pid); }
            catch (ArgumentException) { return null; }

            try
            {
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

        public string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(),
            "porchlight-fakehc-" + Guid.NewGuid().ToString("N"));

        public string ExePath => Path.Combine(DirectoryPath, "Porchlight.FakeHc.exe");

        public FakeHcSandbox(string mode)
        {
            Directory.CreateDirectory(DirectoryPath);
            var sourceDir = Path.Combine(AppContext.BaseDirectory, "FakeHc");
            foreach (var file in Directory.EnumerateFiles(sourceDir, "Porchlight.FakeHc.*"))
                File.Copy(file, Path.Combine(DirectoryPath, Path.GetFileName(file)), overwrite: true);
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
                        return verified;
                    }
                    // If the file exists atomically and the process already exited (e.g. wrapper-exits-first),
                    // let callers distinguish via WaitForExitOrMissingAsync.
                    throw new InvalidOperationException($"Fixture process in {identityFileName} exited before handle verification.");
                }
                await Task.Delay(15);
            }
            throw new TimeoutException($"FakeHc did not publish {identityFileName} within {timeout}.");
        }

        public async Task WaitUntilIdentityFileAppearsAsync(string identityFileName, TimeSpan timeout)
        {
            var path = Path.Combine(DirectoryPath, identityFileName);
            var sw = Stopwatch.StartNew();
            while (!File.Exists(path))
            {
                if (sw.Elapsed >= timeout)
                    throw new TimeoutException($"FakeHc did not publish {identityFileName} within {timeout}.");
                await Task.Delay(15);
            }
        }

        public VerifiedProcess? TryOpenTracked(string identityFileName)
        {
            var verified = VerifiedProcess.TryOpen(Path.Combine(DirectoryPath, identityFileName), ExePath);
            if (verified != null) tracked.Add(verified);
            return verified;
        }

        public void Dispose()
        {
            // Clean up any tracked verified handles first, plus any untracked fixture identities still alive.
            foreach (var name in new[] { "child.pid", "parent.pid" })
            {
                using var extra = VerifiedProcess.TryOpen(Path.Combine(DirectoryPath, name), ExePath);
                extra?.KillIfAlive();
            }
            foreach (var proc in tracked)
            {
                proc.KillIfAlive();
                proc.Dispose();
            }
            tracked.Clear();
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
    [SupportedOSPlatform("windows")]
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

            // 1. File-level execute denial (GetFileAttributesW sees file, Process.Start hits ERROR_ACCESS_DENIED).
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
        Assert.IsTrue(exited.StdoutPrefix.Length <= 64);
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
    public async Task RunHcPreCanceledTokenThrowsWithoutSpawning()
    {
        using var sandbox = new FakeHcSandbox("connect-eof-exit");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Connect, cts.Token));
        Assert.IsFalse(File.Exists(Path.Combine(sandbox.DirectoryPath, "result.txt")));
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
    public async Task RunHcVersionWrapperExitsFirstStillKillsOrphanedWorkerHoldingStdout()
    {
        using var sandbox = new FakeHcSandbox("version-wrapper-exits-worker-hangs");
        using var cts = new CancellationTokenSource();
        var runTask = WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Version, cts.Token);

        var child = await sandbox.WaitForProcessAsync("child.pid", Limit);
        await sandbox.WaitUntilIdentityFileAppearsAsync("parent.pid", Limit);
        // Wait until the top-level wrapper has actually exited while the worker still holds stdout open.
        if (sandbox.TryOpenTracked("parent.pid") is { } wrapper)
            await wrapper.WaitForExitAsync(Limit);
        Assert.IsTrue(child.IsAlive);
        Assert.IsFalse(runTask.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));
        await child.WaitForExitAsync(Limit);
    }

    [TestMethod]
    public async Task RunHcStalledAcquisitionCancelsPromptlyAndCleansUpLateStartedProcess()
    {
        using var sandbox = new FakeHcSandbox("late-spawn-hold");
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var watchedLate = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);

        var runTask = WindowsLaunch.RunHcAsync(
            sandbox.ExePath,
            HcCommand.Version,
            cts.Token,
            startProcess: (path, _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("--version");
                var proc = Process.Start(psi)!;
                // Open an independent handle before handing ownership of proc to WindowsLaunch.
                watchedLate.TrySetResult(Process.GetProcessById(proc.Id));
                return proc;
            });

        Assert.IsTrue(entered.Wait(Limit));
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));

        // Release the stalled acquisition after RunHcAsync already canceled: the late-started process
        // must be killed and cleaned up automatically instead of leaking.
        release.Set();
        using var watch = await watchedLate.Task.WaitAsync(Limit);
        using var waitExitCts = new CancellationTokenSource(Limit);
        await watch.WaitForExitAsync(waitExitCts.Token);
        Assert.IsTrue(watch.HasExited, "Late-started process must be terminated immediately when abandoned.");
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
