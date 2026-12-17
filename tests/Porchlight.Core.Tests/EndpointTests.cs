using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core;

namespace Porchlight.Core.Tests;

[TestClass]
public class EndpointTests
{
    [TestMethod]
    public void EndpointResolutionMatchesWindowsCore_NotHostingTerminalHint()
    {
        var env = new Dictionary<string, string>
        {
            ["USERNAME"] = "A_B!",
            ["HC_SESSION"] = " work ",
            ["HC_TERMINAL_SOCKET"] = @"\\.\pipe\parent",
            ["XDG_CONFIG_HOME"] = @"C:\config"
        };
        CoreEndpoint Resolve(string config) => CoreEndpoint.Discover(k => env.GetValueOrDefault(k), path =>
        {
            Assert.AreEqual(@"C:\config\herdr-core\config.toml", path);
            return config;
        });

        var fromSession = Resolve("[template]\nsocket='not top level'");
        Assert.AreEqual(@"\\.\pipe\herdr-core-AB-work.sock", fromSession.Path);
        Assert.IsFalse(fromSession.IsExplicit);

        var fromConfig = Resolve("socket = '\\\\.\\pipe\\custom' # comment");
        Assert.AreEqual(@"\\.\pipe\custom", fromConfig.Path);
        Assert.IsFalse(fromConfig.IsExplicit);

        var badToml = Assert.ThrowsExactly<CoreException>(() => Resolve("[[invalid"));
        StringAssert.Contains(badToml.Message, "Invalid herdr-core config.toml");

        var duplicateKey = Assert.ThrowsExactly<CoreException>(() => Resolve("a = 1\na = 2"));
        Assert.AreEqual(CoreEndpoint.InvalidConfigMessage, duplicateKey.Message);

        var badSocketType = Assert.ThrowsExactly<CoreException>(() => Resolve("socket = 123"));
        StringAssert.Contains(badSocketType.Message, "config.socket");

        var badPipe = Assert.ThrowsExactly<CoreException>(() => Resolve("socket='/tmp/not-a-windows-pipe'"));
        StringAssert.Contains(badPipe.Message, "local Windows core pipe");

        env["HC_SOCKET"] = @"\\.\pipe\chosen";
        var fromSocket = Resolve("[[invalid");
        Assert.AreEqual(env["HC_SOCKET"], fromSocket.Path);
        Assert.IsFalse(fromSocket.IsExplicit);

        var selected = CoreEndpoint.Select(env["HC_SOCKET"]);
        Assert.AreEqual(env["HC_SOCKET"], selected.Path);
        Assert.IsTrue(selected.IsExplicit);

        env["HC_SOCKET"] = @"\\remote\pipe\denied";
        Assert.ThrowsExactly<CoreException>(() => Resolve(""));
    }

    [TestMethod]
    public void InvalidHcSessionFailsDiscoveryEvenWithHcSocketOrConfigSocket_ButExplicitPipeStaysIndependent()
    {
        var env = new Dictionary<string, string>
        {
            ["USERNAME"] = "alice",
            ["HC_SESSION"] = "bad/session",
            ["XDG_CONFIG_HOME"] = @"C:\cfg",
            ["HC_SOCKET"] = @"\\.\pipe\valid-socket"
        };
        var withSocket = Assert.ThrowsExactly<CoreException>(() =>
            CoreEndpoint.Discover(k => env.GetValueOrDefault(k), _ => "socket = '\\\\.\\pipe\\from-config'"));
        StringAssert.Contains(withSocket.Message, "HC_SESSION");

        env.Remove("HC_SOCKET");
        var withConfig = Assert.ThrowsExactly<CoreException>(() =>
            CoreEndpoint.Discover(k => env.GetValueOrDefault(k), _ => "socket = '\\\\.\\pipe\\from-config'"));
        StringAssert.Contains(withConfig.Message, "HC_SESSION");

        var explicitEndpoint = CoreEndpoint.Select(@"\\.\pipe\valid-explicit");
        Assert.AreEqual(@"\\.\pipe\valid-explicit", explicitEndpoint.Path);
        Assert.IsTrue(explicitEndpoint.IsExplicit);
    }

    [TestMethod]
    public void ConfigDirectoryFallsBackToUserProfileRoamingThenDriveRootAppDataRoamingUsingInjectedEnv()
    {
        var observedPaths = new List<string>();
        var env = new Dictionary<string, string>
        {
            ["USERNAME"] = "bob",
            ["XDG_CONFIG_HOME"] = "", // empty XDG_CONFIG_HOME is ignored per upstream paths.rs
            ["USERPROFILE"] = @"D:\Profiles\bob"
        };

        var fromProfile = CoreEndpoint.Discover(k => env.GetValueOrDefault(k), path =>
        {
            observedPaths.Add(path);
            return "socket = '\\\\.\\pipe\\from-profile'";
        });
        Assert.AreEqual(@"\\.\pipe\from-profile", fromProfile.Path);
        Assert.AreEqual(@"D:\Profiles\bob\AppData\Roaming\herdr-core\config.toml", observedPaths.Single());

        observedPaths.Clear();
        env.Remove("USERPROFILE");
        var fromRoot = CoreEndpoint.Discover(k => env.GetValueOrDefault(k), path =>
        {
            observedPaths.Add(path);
            return null;
        });
        // Upstream herdr-core platform/windows.rs: profile = USERPROFILE ?? C:\, roaming = APPDATA ?? profile\AppData\Roaming.
        Assert.AreEqual(@"C:\AppData\Roaming\herdr-core\config.toml", observedPaths.Single());
        Assert.AreEqual(@"\\.\pipe\herdr-core-bob-default.sock", fromRoot.Path);
    }

    [TestMethod, DataRow(@"\\.\pipe\anonymous"), DataRow(@"\\.\pipe\ANONYMOUS")]
    public void ReservedAnonymousPipeNameIsRejectedExplicitlyAndViaDiscovery(string pipe)
    {
        var explicitEx = Assert.ThrowsExactly<CoreException>(() => CoreEndpoint.Select(pipe));
        StringAssert.Contains(explicitEx.Message, "local Windows core pipe");

        var env = new Dictionary<string, string> { ["HC_SOCKET"] = pipe };
        var discoveredEx = Assert.ThrowsExactly<CoreException>(() =>
            CoreEndpoint.Discover(k => env.GetValueOrDefault(k), _ => null));
        StringAssert.Contains(discoveredEx.Message, "local Windows core pipe");
    }
}
