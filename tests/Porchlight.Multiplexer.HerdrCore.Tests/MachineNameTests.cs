using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class MachineNameTests
{
    [TestMethod]
    public void CopiesUseTheCurrentAliasAndLocality()
    {
        var remote = new Machine("id", "studio", "connected", false);
        var renamed = remote with { Name = "workshop" };
        Assert.AreEqual("workshop", renamed.DisplayName);

        var local = renamed with { IsLocal = true };
        Assert.AreEqual(LocalMachineName.Value, local.DisplayName);
        Assert.AreEqual("workshop", local.Name);
        Assert.AreEqual("workshop", (local with { IsLocal = false }).DisplayName);
    }

    [TestMethod]
    [DataRow("Work-PC", "Work-PC")]
    [DataRow("", "Local")]
    [DataRow(" \t", "Local")]
    public void LocalLabelPreservesCaseOrFallsBackForBlankNames(string name, string expected) =>
        Assert.AreEqual(expected, LocalMachineName.Resolve(() => name));

    [TestMethod]
    public void HostnameLookupFailureStillSuppliesALocalLabel() =>
        Assert.AreEqual("Local", LocalMachineName.Resolve(() => throw new SocketException((int)SocketError.HostNotFound)));
}
