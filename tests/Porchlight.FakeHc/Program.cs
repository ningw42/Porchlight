using System.Diagnostics;
using System.Runtime.InteropServices;

var baseDir = AppContext.BaseDirectory;
if (args is ["--intermediate"])
{
    WriteIdentity(Path.Combine(baseDir, "intermediate.pid"));
    SpawnHolder();
    return WaitForRelease() ? 0 : 3;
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

    case "version-ok":
        if (arg != "--version") return 2;
        Console.Write("hc 0.1.23-fake\n");
        Console.Write(new string('A', 16384));
        Console.Error.Write(new string('E', 16384));
        return 0;

    case "version-hang-tree" when arg == "--version":
    case "connect-shim-cancel" when arg == "connect":
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        SpawnHolder();
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;

    case "version-wrapper-exits-worker-hangs":
    case "version-multi-hop":
        if (arg != "--version") return 2;
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        SpawnHolder(mode == "version-multi-hop" ? "--intermediate" : "--child-hold");
        Console.Write("hc 0.1.23-fake\n");
        Console.Out.Flush();
        return WaitForRelease() ? 0 : 3;

    case "exit-with-worker":
        if (arg is not ("--version" or "connect")) return 2;
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        SpawnHolder(redirectOutput: arg == "--version");
        if (!WaitForRelease()) return 3;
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

// Tests pin every relevant process before allowing a launcher to exit.
bool WaitForRelease() => SpinWait.SpinUntil(
    () => File.Exists(Path.Combine(baseDir, "release")), TimeSpan.FromSeconds(10));

static void WriteIdentity(string path)
{
    using var current = Process.GetCurrentProcess();
    var tmp = path + ".tmp";
    File.WriteAllText(tmp, $"{current.Id}\n{current.StartTime.ToUniversalTime().Ticks}");
    File.Move(tmp, path, overwrite: true);
}

static void SpawnHolder(string argument = "--child-hold", bool redirectOutput = false)
{
    // RedirectStandardOutput alone still passes the original pipe as an extra inheritable handle.
    const int StdOutputHandle = -11, HandleFlagInherit = 1;
    if (redirectOutput && !SetHandleInformation(GetStdHandle(StdOutputHandle), HandleFlagInherit, 0))
        throw new InvalidOperationException("Failed to exclude inherited stdout.");

    var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No ProcessPath.");
    var startInfo = new ProcessStartInfo
    {
        FileName = exe,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = redirectOutput
    };
    startInfo.ArgumentList.Add(argument);
    using var child = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start child.");
}

[DllImport("kernel32.dll")]
static extern nint GetStdHandle(int id);

[DllImport("kernel32.dll")]
static extern bool SetHandleInformation(nint handle, int mask, int flags);
