using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class WindowsLaunchTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    sealed class FakeHcSandbox : IDisposable
    {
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

        public async Task WaitReadyAsync(TimeSpan timeout)
        {
            var ready = Path.Combine(DirectoryPath, "ready.txt");
            var sw = Stopwatch.StartNew();
            while (!File.Exists(ready))
            {
                if (sw.Elapsed >= timeout) throw new TimeoutException("FakeHc did not reach ready state.");
                await Task.Delay(20);
            }
        }

        public int ReadPid(string name) => int.Parse(File.ReadAllText(Path.Combine(DirectoryPath, name)).Trim());

        public void Dispose()
        {
            TryKillPidFile("child.pid");
            TryKillPidFile("parent.pid");
            try
            {
                if (Directory.Exists(DirectoryPath))
                    Directory.Delete(DirectoryPath, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void TryKillPidFile(string fileName)
        {
            var path = Path.Combine(DirectoryPath, fileName);
            if (!File.Exists(path)) return;
            if (!int.TryParse(File.ReadAllText(path).Trim(), out int pid)) return;
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
    }

    static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    static async Task WaitForExitAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (IsProcessAlive(pid))
        {
            if (sw.Elapsed >= timeout)
                Assert.Fail($"Expected process {pid} to exit within {timeout}.");
            await Task.Delay(25);
        }
    }

    [TestMethod]
    public async Task OpenPipeReturnsNullOnlyForConfirmedAbsentPipeAndThrowsTimeoutForBusyPipe()
    {
        // 1. Nonexistent random local pipe is confirmed absent via WaitNamedPipeW(ERROR_FILE_NOT_FOUND).
        var absentEndpoint = CoreEndpoint.Select(CoreEndpoint.Prefix + "porchlight-winlaunch-absent-" + Guid.NewGuid().ToString("N"));
        var absent = await WindowsLaunch.OpenPipeAsync(absentEndpoint, 80, CancellationToken.None).WaitAsync(Limit);
        Assert.IsNull(absent);

        // 2. Active single-instance pipe that already has a connected client is busy, not absent.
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

    [TestMethod]
    public async Task RunHcReturnsNotFoundForMissingExecutableWithoutSpawning()
    {
        string missing = Path.Combine(Path.GetTempPath(), "porchlight-missing-" + Guid.NewGuid().ToString("N"), "hc.exe");
        var result = await WindowsLaunch.RunHcAsync(missing, HcCommand.Version, CancellationToken.None).WaitAsync(Limit);
        Assert.IsInstanceOfType<HcRunResult.NotFound>(result);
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
        await sandbox.WaitReadyAsync(Limit);
        int parentPid = sandbox.ReadPid("parent.pid");
        int childPid = sandbox.ReadPid("child.pid");
        Assert.IsTrue(IsProcessAlive(childPid));

        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(Limit));
        await WaitForExitAsync(parentPid, Limit);
        await WaitForExitAsync(childPid, Limit);
    }

    [TestMethod]
    public async Task RunHcConnectCancellationCompletesPromptlyWithoutBlockingOnInheritedStdioOrKillingDetachedChild()
    {
        using var sandbox = new FakeHcSandbox("connect-shim-cancel");
        using var cts = new CancellationTokenSource();
        var runTask = WindowsLaunch.RunHcAsync(sandbox.ExePath, HcCommand.Connect, cts.Token);
        await sandbox.WaitReadyAsync(Limit);
        int parentPid = sandbox.ReadPid("parent.pid");
        int childPid = sandbox.ReadPid("child.pid");
        Assert.IsTrue(IsProcessAlive(childPid));

        var sw = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(3)));
        sw.Stop();

        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(2), $"Cancellation took {sw.Elapsed}, likely blocked on inherited stdio.");
        await WaitForExitAsync(parentPid, Limit);
        // The child holds inherited stdio handles and has parentPid as its parent, simulating a detached daemon
        // under a Scoop shim: single-process kill must leave it alive.
        Assert.IsTrue(IsProcessAlive(childPid), "connect cancellation must not tree-kill a child/detached process.");
    }
}
