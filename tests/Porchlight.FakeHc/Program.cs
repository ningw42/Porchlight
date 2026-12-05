using System.Diagnostics;

if (args.Length >= 2 && args[0] == "--child-hold")
{
    var dir = args[1];
    var pidPath = Path.Combine(dir, "child.pid");
    var tmp = pidPath + ".tmp";
    File.WriteAllText(tmp, Environment.ProcessId.ToString());
    File.Move(tmp, pidPath, overwrite: true);
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return 0;
}

var baseDir = AppContext.BaseDirectory;
var mode = File.ReadAllText(Path.Combine(baseDir, "mode.txt")).Trim();
var arg = args.Length == 1 ? args[0] : "";

switch (mode)
{
    case "version-ok":
        if (arg != "--version") return 2;
        Console.Write("hc 0.1.23-fake\n");
        Console.Write(new string('A', 16384));
        Console.Error.Write(new string('E', 16384));
        return 0;

    case "version-hang-tree":
        if (arg != "--version") return 2;
        SpawnHolderAndWait(baseDir);
        return 0;

    case "connect-eof-exit":
        if (arg != "connect") return 2;
        var stdin = Console.In.ReadToEnd();
        File.WriteAllText(Path.Combine(baseDir, "result.txt"),
            $"stdin={stdin.Length};hc_socket={Environment.GetEnvironmentVariable("HC_SOCKET") ?? "<null>"}");
        Console.Write(new string('O', 16384));
        Console.Error.Write(new string('R', 16384));
        return 0;

    case "connect-shim-cancel":
        if (arg != "connect") return 2;
        SpawnHolderAndWait(baseDir);
        return 0;

    default:
        return 99;
}

static void SpawnHolderAndWait(string baseDir)
{
    var parentPath = Path.Combine(baseDir, "parent.pid");
    File.WriteAllText(parentPath, Environment.ProcessId.ToString());

    var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No ProcessPath.");
    var startInfo = new ProcessStartInfo
    {
        FileName = exe,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    startInfo.ArgumentList.Add("--child-hold");
    startInfo.ArgumentList.Add(baseDir);
    using var child = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start child.");

    var childPidPath = Path.Combine(baseDir, "child.pid");
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (!File.Exists(childPidPath) && DateTime.UtcNow < deadline)
        Thread.Sleep(10);

    File.WriteAllText(Path.Combine(baseDir, "ready.txt"), "ready");
    Thread.Sleep(TimeSpan.FromSeconds(30));
}
