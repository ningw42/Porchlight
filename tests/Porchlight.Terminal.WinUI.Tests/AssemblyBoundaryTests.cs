using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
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

    [TestMethod]
    [DataRow("Porchlight.Terminal.dll")]
    [DataRow("ghostty-vt.dll")]
    public void DeployedNativeStackMatchesProcessAndImportsOnlyGhosttyAndWindows(string file)
    {
        using var image = new PEReader(File.OpenRead(Path.Combine(AppContext.BaseDirectory, file)));
        var machine = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64;
        Assert.AreEqual(machine, image.PEHeaders.CoffHeader.Machine);
        Assert.IsFalse(image.HasMetadata);
        var directory = image.PEHeaders.PEHeader!.ImportTableDirectory;
        var imports = image.GetSectionData(directory.RelativeVirtualAddress).GetReader(0, directory.Size);
        var names = new List<string>();
        // IMAGE_IMPORT_DESCRIPTOR: five DWORDs, the fourth points to the DLL name.
        while (imports.RemainingBytes >= 20)
        {
            imports.Offset += 12;
            int name = imports.ReadInt32();
            if (name == 0) break;
            var reader = image.GetSectionData(name).GetReader();
            int length = reader.IndexOf(0);
            names.Add(reader.ReadUTF8(length).ToLowerInvariant());
            imports.Offset += 4;
        }
        Assert.Contains("kernel32.dll", names);
        if (file == "Porchlight.Terminal.dll") Assert.Contains("ghostty-vt.dll", names);
        foreach (var name in names)
            Assert.IsTrue(name is "ghostty-vt.dll" or "ntdll.dll" or "kernel32.dll"
                || name.StartsWith("api-ms-win-crt-", StringComparison.Ordinal)
                || (file == "Porchlight.Terminal.dll" && name is "d3d11.dll" or "dxgi.dll" or "d2d1.dll" or "dwrite.dll"), name);
    }

    [TestMethod]
    public void ManagedPhysicalKeysMatchThePublicCInterface()
    {
        using var header = new StreamReader(GetType().Assembly.GetManifestResourceStream("KeyCodes.inc")!);
        var keys = Enum.GetValues<PhysicalKey>().ToDictionary(k => (uint)k, k => k.ToString());
        while (header.ReadLine() is { } line)
        {
            if (!line.StartsWith("PT_KEY(", StringComparison.Ordinal)) continue;
            var pair = line[7..^1].Split(',');
            Assert.IsTrue(keys.Remove(uint.Parse(pair[1]), out var managed), line);
            Assert.AreEqual(pair[0].Replace("_", ""), managed, ignoreCase: true);
        }
        Assert.IsEmpty(keys);
    }

    private static void AssertAllowed(string name)
    {
        Assert.IsFalse(name is "Porchlight" or "Porchlight.App" or "Porchlight.Core" or "XamlToolkit.WinUI.Terminal"
            || name.StartsWith("Porchlight.Multiplexer", StringComparison.OrdinalIgnoreCase), name);
    }
}
