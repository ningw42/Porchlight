using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class AssemblyBoundaryTests
{
    [TestMethod]
    public void AdapterReferencesTheContractButNotShellCore()
    {
        var references = typeof(HerdrCoreMultiplexer).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.Contains("Porchlight.Multiplexer", references);
        Assert.DoesNotContain("Porchlight.Core", references);
    }

    [TestMethod]
    public void AdapterExportsOnlyLaunchOptionsAndTheMultiplexer()
    {
        CollectionAssert.AreEquivalent(new[] { typeof(HerdrCoreLaunch), typeof(HerdrCoreMultiplexer) },
            typeof(HerdrCoreMultiplexer).Assembly.GetExportedTypes());
    }
}
