using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class AssemblyBoundaryTests
{
    [TestMethod]
    public void ContractReferencesOnlyBaseClassLibraryAssemblies()
    {
        // A System.* prefix alone would also admit UI and third-party assemblies.
        string[] allowed = ["System.Collections", "System.Collections.Immutable", "System.Linq", "System.Runtime"];
        foreach (var reference in typeof(IMultiplexer).Assembly.GetReferencedAssemblies())
            Assert.Contains(reference.Name, allowed);
    }
}
