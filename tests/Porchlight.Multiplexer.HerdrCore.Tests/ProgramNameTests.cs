using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class ProgramNameTests
{
    static async Task<string> Title(string[]? argv = null, object? foreground = null)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([
            new { address = "t1", state = "live", labels = Peer.Labels, argv, foreground }
        ]);
        return mux.CurrentSnapshot.FindPlacement(mux.SessionId("t1"))!.Tab.Title;
    }

    static async Task Check(string name, params string[] argv) => Assert.AreEqual(name, await Title(argv));

    [TestMethod]
    [DataRow("CLAUDE-Code", "Claude Code", "claude")]
    [DataRow("AGENT", "Cursor", "cursor")]
    [DataRow("dsh-tui", "DeepSeek Harness", "dsh-tui")]
    [DataRow("Company/Agent", "Company/Agent", "company/agent")]
    [DataRow("shell", "Shell", null)]
    [DataRow("program", "Program", null)]
    public async Task AgentIdentityFlowsFromTheReportToTheSessionRosterAndAttention(string app, string name, string? id)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([new { address = "t1", state = "live", labels = Peer.Labels,
            argv = new[] { "pwsh" }, status = new { app, state = "working" } }]);
        var expected = new ProgramIdentity(name, id);
        var placement = mux.CurrentSnapshot.FindPlacement(mux.SessionId("t1"))!;
        Assert.AreEqual(name, placement.Tab.Title);
        Assert.AreEqual(expected, placement.Session.Program);

        await p.TerminalEvent(81, "t1", "status", new { status = new { app, state = "blocked" } });
        Assert.AreEqual(expected, mux.CurrentSnapshot.Agents.Single().Program);
        var raised = Assert.IsInstanceOfType<AttentionChange.Raised>(mux.DrainAttention().Single());
        Assert.AreEqual(expected, raised.Attention.Program);
    }

    [TestMethod]
    public async Task GenericAgentTitleIsStillSuppressedWithoutBecomingTheProgramId()
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([new { address = "t1", state = "live", labels = Peer.Labels,
            title = "AGENT", status = new { app = "My.Tool" } }]);
        var placement = mux.CurrentSnapshot.FindPlacement(mux.SessionId("t1"))!;
        Assert.AreEqual("My.Tool", placement.Tab.Title);
        Assert.AreEqual(new ProgramIdentity("My.Tool", "my.tool"), placement.Session.Program);
    }

    [TestMethod]
    public async Task BackstageUsesEachSessionsOwnProgramWithoutExposingPathsOrArguments()
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([
            new { address = "t1", state = "live", labels = Peer.Labels, argv = new[] { "Rscript" } },
            new { address = "t2", state = "live", parent = "t1", argv = new[] { "/bin/cursor-agent" } },
            new { address = "t3", state = "live", parent = "t1", argv = new[] { "pwsh" },
                foreground = new { argv = new[] { @"C:\private\My.Tool.exe", "--token=private" } } },
            new { address = "t4", state = "live", parent = "t1" }
        ]);
        var snapshot = mux.CurrentSnapshot;
        Assert.AreEqual(new ProgramIdentity("R", "r"), snapshot.FindPlacement(mux.SessionId("t1"))!.Session.Program);
        var children = snapshot.Backstage.Select(b => snapshot.Sessions[b.SessionId]).ToDictionary(s => s.DisplayLocator!);
        Assert.AreEqual(new ProgramIdentity("Cursor", "cursor"), children["t2"].Program);
        Assert.AreEqual(new ProgramIdentity("My.Tool", "my.tool"), children["t3"].Program);
        Assert.AreEqual(new ProgramIdentity("Shell"), children["t4"].Program);
    }

    [TestMethod]
    public async Task LaunchAndForegroundUseExecutableNamesNotOtherArguments()
    {
        await Check("Git Changes", @"C:\bin\--GitUI.ExE", "--path", "secret");
        await Check("Git Changes", "tig");
        await Check("Git", "/bin/git", "lazygit");
        await Check("Cursor", "/opt/agent");
        await Check("zsh", "/bin/-zsh");
        await Check("My.Tool", @"C:\private\My.Tool.exe", "--token=private");
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("{\"argv\":null,\"name\":\"lazygit\"}")]
    [DataRow("{\"argv\":[]}")]
    [DataRow("{\"argv\":\"lazygit\"}")]
    public async Task MissingOrInvalidForegroundArgvFallsBackToTheShell(string json) =>
        Assert.AreEqual("Shell", await Title(foreground: JsonSerializer.Deserialize<JsonElement>(json)));

    [TestMethod, DataRow("---"), DataRow("/"), DataRow(".exe"), DataRow("  "), DataRow("bad\tname")]
    public async Task InvalidBasenamesFallBackToShellOrTheLaunchProgram(string invalid)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([
            new { address = "t1", state = "live", labels = Peer.Labels, argv = new[] { invalid } },
            new { address = "t2", state = "live", labels = Peer.Labels, argv = new[] { "git" },
                foreground = new { argv = new[] { "pwsh", "-NoExit", "-Command", $"& '{invalid}'" } } }
        ]);
        CheckProgram("t1", new("Shell"));
        CheckProgram("t2", new("Git", "git"));

        void CheckProgram(string address, ProgramIdentity expected)
        {
            var placement = mux.CurrentSnapshot.FindPlacement(mux.SessionId(address))!;
            Assert.AreEqual(expected, placement.Session.Program);
            Assert.AreEqual(expected.DisplayName, placement.Tab.Title);
        }
    }

    [TestMethod]
    public async Task UndecodableArgumentDiscardsTheWholeVectorWithoutLosingTheGateway()
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([]);
        var observe = mux.Observe();
        const string line = """{"method":"event","params":{"seq":81,"type":"created","terminal":"t1","data":{"address":"t1", """ +
            """ "state":"live","labels":{"porchlight.space":"work"},"argv":["git","\ud800"],"foreground":{"argv":["\udfff"]}}}}""";
        var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
        await p.Write(9, 0, bytes);
        var snapshot = await observe();
        Assert.AreEqual(ConnectionState.Connected, snapshot.Connection);
        var session = snapshot.Sessions.Values.Single();
        Assert.AreEqual(new ProgramIdentity("Shell"), session.Program);
        Assert.AreEqual("Shell", snapshot.FindPlacement(session.Id)!.Tab.Title);
        await p.Credit(9, bytes.Length);
        await p.Fence();
    }

    [TestMethod]
    public async Task InterpretersFindTheFirstKnownNonInterpreterScript()
    {
        await Check("Vite", "env", "node", "--require", "/tmp/unknown.cjs", @"C:\scripts\vite.mjs", "jest");
        await Check("pytest", "uv", "run", "pytest.py");
        await Check("Python", "python3", "-m", "http.server");
        await Check("Node", "node", "-vite.js", "server.js", "vite.json");
    }

    [TestMethod]
    public async Task UnixAndFishLaunchWrappersCanNest()
    {
        await Check("Git Changes", "/bin/bash", "-ic", "\"$@\"; exec \"$0\" -i", "bash", "tig");
        await Check("Vim", "/bin/zsh", "-lic", "\"$@\"; exec \"$0\" -li", "zsh",
            "/bin/fish", "-lic", "command $argv[2..]; exec $argv[1] -li", "fish", "vi");
        await Check("Vim", "fish", "-ic", "command $argv[2..]; exec $argv[1] -i", "fish", "vi");
        await Check("fish", "fish", "-ic", "command $argv[2..]", "fish", "vi");
        await Check("sh", "sh", "-c", "echo tig", "sh", "tig");
    }

    [TestMethod]
    public async Task PowerShellUnwrapsLiteralWordsNotGeneralCommands()
    {
        const string pwsh = @"C:\Program Files\PowerShell\7\pwsh.EXE";
        await Check("Git Changes", pwsh, "-NoExit", "-Command", "& 'node' '/dir with spaces/tig.js' ''");
        await Check("O’Brien's tool", pwsh, "-NoExit", "-Command", "& ‘O’’Brien''s tool’ 'second word'");
        await Check("pwsh", pwsh, "-NoExit", "-Command", "& 'tig'; git");
        await Check("pwsh", pwsh, "-noexit", "-Command", "& 'tig'");
        await Check("pwsh", pwsh, "-NoExit", "-Command", "& 'tig'", "extra");
    }

    [TestMethod, DoNotParallelize, DataRow(false), DataRow(true)]
    public async Task ShellTitleIgnoresExternalProgramTables(bool setAppHome)
    {
        var temp = Directory.CreateTempSubdirectory();
        var app = Environment.GetEnvironmentVariable("HERDR_APP_HOME");
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            File.WriteAllText(Path.Combine(temp.FullName, "programs.json"), """{"programs":{"shell":{"name":"App"}}}""");
            string xdgApp = temp.CreateSubdirectory("herdr-app").FullName;
            File.WriteAllText(Path.Combine(xdgApp, "programs.json"), """{"programs":{"shell":{"name":"XDG"}}}""");
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", temp.FullName);
            Environment.SetEnvironmentVariable("HERDR_APP_HOME", setAppHome ? temp.FullName : null);
            Assert.AreEqual("Shell", await Title());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HERDR_APP_HOME", app);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", xdg);
            temp.Delete(true);
        }
    }
}
