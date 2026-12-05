using System.Diagnostics;

if (args.Length >= 2 && args[0] == "--child-hold")
{
    WriteIdentity(Path.Combine(args[1], "child.pid"));
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return 0;
}

var baseDir = AppContext.BaseDirectory;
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

    case "version-hang-tree":
        if (arg != "--version") return 2;
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        SpawnHolder(baseDir);
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;

    case "version-wrapper-exits-worker-hangs":
        if (arg != "--version") return 2;
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        SpawnHolder(baseDir);
        Console.Write("hc 0.1.23-fake\n");
        Console.Out.Flush();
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
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        SpawnHolder(baseDir);
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;

    case "late-spawn-hold":
        WriteIdentity(Path.Combine(baseDir, "parent.pid"));
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;

    default:
        return 99;
}

static void WriteIdentity(string path)
{
    using var current = Process.GetCurrentProcess();
    var tmp = path + ".tmp";
    File.WriteAllText(tmp, $"{current.Id}\n{current.StartTime.ToUniversalTime().Ticks}");
    File.Move(tmp, path, overwrite: true);
}

static void SpawnHolder(string baseDir)
{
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
}
