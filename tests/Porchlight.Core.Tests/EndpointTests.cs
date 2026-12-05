using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core;

namespace Porchlight.Core.Tests;

[TestClass]
public class EndpointTests
{
    [TestMethod]
    public void EndpointResolutionMatchesWindowsCore_NotHostingTerminalHint()
    {
        var env = new Dictionary<string,string> { ["USERNAME"] = "A_B!", ["HC_SESSION"] = " work ",
            ["HC_TERMINAL_SOCKET"] = @"\\.\pipe\parent", ["XDG_CONFIG_HOME"] = @"C:\config" };
        CoreEndpoint Resolve(string config) => CoreEndpoint.Discover(k => env.GetValueOrDefault(k), path => {
            Assert.AreEqual(@"C:\config\herdr-core\config.toml", path); return config;
        });
        var fromSession = Resolve("[template]\nsocket='not top level'");
        Assert.AreEqual(@"\\.\pipe\herdr-core-AB-work.sock", fromSession.Path);
        Assert.IsFalse(fromSession.IsExplicit);
        var fromConfig = Resolve("socket = '\\\\.\\pipe\\custom' # comment");
        Assert.AreEqual(@"\\.\pipe\custom", fromConfig.Path);
        Assert.IsFalse(fromConfig.IsExplicit);
        Assert.ThrowsExactly<FormatException>(() => Resolve("[[invalid"));
        Assert.ThrowsExactly<ArgumentException>(() => Resolve("socket='/tmp/not-a-windows-pipe'"));
        env["HC_SOCKET"] = @"\\.\pipe\chosen";
        var fromSocket = Resolve("[[invalid");
        Assert.AreEqual(env["HC_SOCKET"], fromSocket.Path);
        Assert.IsFalse(fromSocket.IsExplicit);
        var selected = CoreEndpoint.Select(env["HC_SOCKET"]);
        Assert.AreEqual(env["HC_SOCKET"], selected.Path);
        Assert.IsTrue(selected.IsExplicit);
        env["HC_SOCKET"] = @"\\remote\pipe\denied";
        Assert.ThrowsExactly<ArgumentException>(() => Resolve(""));
    }
}
