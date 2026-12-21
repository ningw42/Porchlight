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

    [TestMethod]
    public void ShellCoreDoesNotReferenceWindowsUiOrTerminalControls()
    {
        // The Windows App SDK also ships projections outside Microsoft.Windows.*.
        string[] forbidden = [
            "Windows", "WinRT", "Microsoft.UI", "Microsoft.WinUI", "Microsoft.Windows",
            "Microsoft.WindowsAppSDK", "Microsoft.WindowsAppRuntime", "Microsoft.InteractiveExperiences",
            "Microsoft.Graphics", "Microsoft.Security.Authentication.OAuth",
            "Microsoft.Terminal", "XamlToolkit.WinUI", "CommunityToolkit.WinUI"
        ];
        foreach (var reference in typeof(WorkspaceSelection).Assembly.GetReferencedAssemblies())
        {
            var name = reference.Name!;
            Assert.IsFalse(forbidden.Any(root => name == root || name.StartsWith(root + ".", StringComparison.Ordinal)),
                $"Unexpected UI assembly: {name}");
        }
    }
}
