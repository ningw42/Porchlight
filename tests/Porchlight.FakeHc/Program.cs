using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Porchlight.Multiplexer.HerdrCore;
using Windows.Win32;
using Windows.Win32.System.JobObjects;

[assembly: SupportedOSPlatform("windows6.0.6000")]

var baseDir = AppContext.BaseDirectory;
if (args is ["--shim-version" or "--shim-intermediate"])
{
    // Don't run the shim target until its parent has assigned it to the nested job.
    if (!WaitForFile("assigned")) return 4;
    if (args[0] == "--shim-version")
    {
        Console.Write("hc 0.1.23-shim");
        return 0;
    }
}
if (args is ["--intermediate" or "--shim-intermediate"])
{
    WriteIdentity(Path.Combine(baseDir, "intermediate.pid"));
    StartChild().Dispose();
    return WaitForFile("release") ? 0 : 3;
}
if (args is ["--child-hold"])
{
    WriteIdentity(Path.Combine(baseDir, "child.pid"));
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return 0;
}

var mode = File.ReadAllText(Path.Combine(baseDir, "mode.txt")).Trim();
var arg = args.Length == 1 ? args[0] : "";

switch (mode)
{
    case "sentinel":
        File.WriteAllText(Path.Combine(baseDir, "invoked.txt"), $"{Environment.ProcessId}:{string.Join(' ', args)}");
        return 1;

    case "nested-caller" when arg == "--version":
        using (var caller = Process.GetCurrentProcess())
        {
            if (!IsProcessInJob(caller.SafeHandle, 0, out bool inJob) || !inJob) return 5;
            string candidate = File.ReadAllText(Path.Combine(baseDir, "candidate.txt"));
            var result = await WindowsLaunch.CreateIo().RunHc(candidate, HcCommand.Version, CancellationToken.None);
            if (result is not HcRunResult.Exited exited) return 6;
            Console.Write(exited.StdoutPrefix);
            return exited.ExitCode;
        }

    case "version-shim" when arg == "--version":
    case "version-shim-worker" when arg == "--version":
        return RunShim(mode == "version-shim-worker");

    case "version-ok":
        if (arg != "--version") return 2;
        Console.Write("hc 0.1.23-fake\n");
        Console.Write(new string('A', 16384));
        Console.Error.Write(new string('E', 16384));
        return 0;

    case "version-hang-tree" when arg == "--version":
    case "connect-shim-cancel" when arg == "connect":
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        StartChild().Dispose();
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;

    case "version-wrapper-exits-worker-hangs":
    case "version-multi-hop":
        if (arg != "--version") return 2;
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        StartChild(mode == "version-multi-hop" ? "--intermediate" : "--child-hold").Dispose();
        Console.Write("hc 0.1.23-fake\n");
        Console.Out.Flush();
        return WaitForFile("release") ? 0 : 3;

    case "exit-with-worker":
        if (arg is not ("--version" or "connect")) return 2;
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        StartChild(detachStdout: arg == "--version").Dispose();
        if (!WaitForFile("release")) return 3;
        Console.Write("hc 0.1.23-fake");
        return 0;

    case "connect-eof-exit":
        if (arg != "connect") return 2;
        var stdin = Console.In.ReadToEnd();
        File.WriteAllText(Path.Combine(baseDir, "result.txt"),
            $"stdin={stdin.Length};hc_socket={Environment.GetEnvironmentVariable("HC_SOCKET") ?? "<null>"}");
        Console.Write(new string('O', 16384));
        Console.Error.Write(new string('R', 16384));
        return 0;

    default:
        return 99;
}

bool WaitForFile(string name) => SpinWait.SpinUntil(
    () => File.Exists(Path.Combine(baseDir, name)), TimeSpan.FromSeconds(10));

int RunShim(bool spawnWorker)
{
    // Like a Scoop shim, own the immediate target but let its descendants leave
    // this inner job. The outer probe job must still own the stdout holder.
    using var job = PInvoke.CreateJobObject(null, null);
    var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE |
        JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK;
    if (job.IsInvalid || !PInvoke.SetInformationJobObject(job, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
        MemoryMarshal.AsBytes(new ReadOnlySpan<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(in limits)))) return 7;

    WriteIdentity(Path.Combine(baseDir, "parent.pid"));
    using var target = StartChild(spawnWorker ? "--shim-intermediate" : "--shim-version");
    if (!AssignProcessToJobObject(job, target.SafeHandle)) return 8;
    File.WriteAllText(Path.Combine(baseDir, "assigned"), "");
    return target.WaitForExit(15000) ? target.ExitCode : 9;
}

static void WriteIdentity(string path)
{
    using var current = Process.GetCurrentProcess();
    var tmp = path + ".tmp";
    File.WriteAllText(tmp, $"{current.Id}\n{current.StartTime.ToUniversalTime().Ticks}");
    File.Move(tmp, path, overwrite: true);
}

static Process StartChild(string argument = "--child-hold", bool detachStdout = false)
{
    // RedirectStandardOutput alone still passes the original pipe as an extra inheritable handle.
    const int StdOutputHandle = -11, HandleFlagInherit = 1;
    if (detachStdout && !SetHandleInformation(GetStdHandle(StdOutputHandle), HandleFlagInherit, 0))
        throw new InvalidOperationException("Failed to exclude inherited stdout.");

    var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No ProcessPath.");
    var startInfo = new ProcessStartInfo
    {
        FileName = exe,
        UseShellExecute = false,
        CreateNoWindow = true,
        // Force STARTF_USESTDHANDLES so the target writes to the shim's stdout even without a console.
        RedirectStandardInput = true,
        RedirectStandardOutput = detachStdout
    };
    startInfo.ArgumentList.Add(argument);
    var child = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start child.");
    child.StandardInput.Close();
    return child;
}

[DllImport("kernel32.dll")]
static extern nint GetStdHandle(int id);

[DllImport("kernel32.dll")]
static extern bool SetHandleInformation(nint handle, int mask, int flags);

[DllImport("kernel32.dll")]
static extern bool IsProcessInJob(SafeHandle process, nint job, out bool inJob);

[DllImport("kernel32.dll")]
static extern bool AssignProcessToJobObject(SafeHandle job, SafeHandle process);
