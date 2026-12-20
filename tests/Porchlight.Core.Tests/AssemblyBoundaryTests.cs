using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class AssemblyBoundaryTests
{
    [TestMethod]
    public void ShellCoreReferencesTheContractButNoAdapter()
    {
        var references = typeof(WorkspaceSelection).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.Contains("Porchlight.Multiplexer", references);
        Assert.IsEmpty(references.Where(name => name?.StartsWith("Porchlight.Multiplexer.", StringComparison.Ordinal) == true));
    }
}
