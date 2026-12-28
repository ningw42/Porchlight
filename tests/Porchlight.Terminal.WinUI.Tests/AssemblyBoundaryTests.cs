using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class AssemblyBoundaryTests
{
    [TestMethod]
    [DataRow("Porchlight.Terminal.WinUI")]
    [DataRow("Porchlight.Terminal.Playground")]
    public void TerminalStackHasNoShellBackendOrTermControlDependencies(string assembly)
    {
        var root = Assembly.Load(assembly);
        foreach (var reference in root.GetReferencedAssemblies()) AssertAllowed(reference.Name!);

        // Follow the resolved runtime graph too: unused project references and
        // transitive packages may not appear in the compiler's assembly refs.
        var path = Path.ChangeExtension(GetType().Assembly.Location, ".deps.json");
        using var deps = JsonDocument.Parse(File.ReadAllBytes(path));
        var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var libraries = deps.RootElement.GetProperty("targets").GetProperty(target).EnumerateObject()
            .ToDictionary(p => p.Name.Split('/')[0], p => p.Value, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string name)
        {
            if (!visited.Add(name)) return;
            AssertAllowed(name);
            if (libraries[name].TryGetProperty("dependencies", out var edges))
                foreach (var edge in edges.EnumerateObject()) Visit(edge.Name);
        }
        Visit(assembly);
        Assert.Contains("Porchlight.Terminal.WinUI", visited);
    }

    private static void AssertAllowed(string name)
    {
        Assert.IsFalse(name is "Porchlight" or "Porchlight.App" or "Porchlight.Core" or "XamlToolkit.WinUI.Terminal"
            || name.StartsWith("Porchlight.Multiplexer", StringComparison.OrdinalIgnoreCase), name);
    }
}
