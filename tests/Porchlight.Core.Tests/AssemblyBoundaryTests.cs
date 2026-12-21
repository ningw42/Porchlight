using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class AssemblyBoundaryTests
{
    [TestMethod]
    public void ShellCoreReferencesTheContractAndOnlyApprovedDependencies()
    {
        const string contract = "Porchlight.Multiplexer";
        string[] allowed = [
            contract, "Tomlyn", "Microsoft.Win32.Primitives",
            "System.Collections", "System.Collections.Immutable", "System.Linq", "System.Memory",
            "System.Runtime", "System.Runtime.InteropServices", "System.Text.Encoding.Extensions",
            "System.Text.Json", "System.Threading"
        ];
        var references = typeof(WorkspaceSelection).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.Contains(contract, references);
        foreach (var name in references)
            Assert.Contains(name, allowed);
    }
}
