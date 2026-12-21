using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class SpaceNameTests
{
    [TestMethod]
    [DataRow("/home/me/", "/home/me", "~")]
    [DataRow("", "/home/me", "~")]
    [DataRow("/", "/home/me", "/")]
    [DataRow(@"\", @"C:\Users\me", @"\")]
    [DataRow(@"C:\", @"C:\Users\me", "C:")]
    [DataRow(@"\\?\C:\repos\worktree\", @"C:\Users\me", "worktree")]
    [DataRow(@"C:/repos\mixed/path/", @"C:\Users\me", "path")]
    public void FormatsFoldersLikeHerdrApp(string folder, string home, string expected) =>
        Assert.AreEqual(expected, SpaceLayout.FolderName(folder, home));

    [TestMethod]
    [DataRow(@"\\server\share\checkout")]
    [DataRow(@"/\server\share\checkout")]
    [DataRow(@"\\?\UNC\server\share")]
    [DataRow(@"\\.\pipe\test")]
    [DataRow("relative/project")]
    public void UntrustedNonLocalOrRelativePathNeverStartsACheckoutProbe(string path)
    {
        var probes = new CheckoutNames(TimeProvider.System);
        Assert.IsNull(probes.Lookup(new("core-id", "machine", "connected", false), path));
        probes.FinishProjection(() => throw new AssertFailedException("Unexpected request"), _ => Assert.Fail());
    }

    [TestMethod]
    [DataRow("/repo/worktree\nHEAD\n", 0, false, "/repo/worktree")]
    [DataRow("C:/src/repo\r\nmain\r\n", 0, false, "C:/src/repo")]
    [DataRow("/repo\n", 0, false, null)]
    [DataRow("/repo\nmain\nextra\n", 0, false, null)]
    [DataRow("/repo\nmain\n", 1, false, null)]
    [DataRow("/repo\nmain\n", 0, true, null)]
    public void OnlyCompleteTwoLineGitSuccessSuppliesACheckout(string output, int code, bool truncated, string? expected)
    {
        var machine = new Machine("core", "local", "connected", true);
        var probes = new CheckoutNames(TimeProvider.System);
        probes.Lookup(machine, "/repo/sub");
        probes.FinishProjection(() => 17, _ => { });
        var reply = System.Text.Json.JsonSerializer.SerializeToElement(new { result = new { code, truncated,
            stdout = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(output)) } });
        Assert.IsTrue(probes.Receive(17, reply));
        Assert.AreEqual(expected, probes.Lookup(machine, "/repo/sub"));
    }

    [TestMethod]
    public void WindowsHomeComparisonFoldsAsciiCaseOnly()
    {
        Assert.AreEqual(OperatingSystem.IsWindows() ? "~" : "ME", SpaceLayout.FolderName(@"c:\Üsers\ME\", @"C:\Üsers\me"));
        Assert.AreEqual("me", SpaceLayout.FolderName(@"C:\üsers\me", @"C:\Üsers\me"));
    }

    [TestMethod]
    public async Task LocalAndRemoteTwinsUseTheirOwnForegroundFolderAndHomeFallback()
    {
        using var p = new Peer();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await using var s = await p.OpenSnapshot([
            new { address = "t1z", state = "live", foreground = new { cwd = @"C:\Repos\Eureka" } },
            new { address = "studio/t1z", state = "live", foreground = new { cwd = "/repos/Remote" } },
            new { address = "t2", state = "live", cwd = home }], docs: true, remote: true);
        var work = Peer.Space("s", home, "t1z");
        await p.ReplyLayout(work, Peer.Space("empty", home), Peer.Space("home", "/saved", "t2"));
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(work)); await p.Fence();
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        CollectionAssert.AreEqual(new[] { "Eureka", "~", "~" }, s.Directory.SpacesFor(local).Select(x => x.DisplayName).ToArray());
        Assert.AreEqual("t1z", s.Directory.TerminalsIn(local, s.Directory.SpacesFor(local).First()).Single().Address);
        Assert.AreEqual("Remote", s.Directory.SpacesFor(remote).Single().DisplayName);
    }

    [TestMethod]
    public async Task FirstEffectiveMemberNamesAProvisionalSpaceAfterSavedPlacementWins()
    {
        using var p = new Peer();
        var labels = new Dictionary<string, string> { ["porchlight.space"] = "team" };
        object Terminal(string address, string cwd) => new { address, state = "live", cwd, labels };
        await using var s = await p.OpenSnapshot([Terminal("t3", "/later"), Terminal("t1", "/moved"), Terminal("t2", "/repo/src")], docs: true);
        await p.ReplyLayout(Peer.Space("other", "", "t1")); await p.Fence();
        Assert.AreEqual("moved", s.Directory.Terminals.Single(t => t.Address == "t1").Space.DisplayName);
        CollectionAssert.AreEqual(new[] { "t2", "t3" }, s.Directory.Terminals.Where(t => t.Space.DisplayName == "src").Select(t => t.Address).ToArray());
    }
}
