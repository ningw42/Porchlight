using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Porchlight.Terminal.WinUI.NativeMethods;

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
    public void StreamAndDrawOrdinalsMatchAbiV3()
    {
        Assert.AreEqual(0u, (uint)SourceKind.Empty);
        Assert.AreEqual(1u, (uint)SourceKind.VtRepaint);
        Assert.AreEqual(2u, (uint)SourceKind.Snapshot);
        Assert.AreEqual(0u, (uint)EndReason.Eof);
        Assert.AreEqual(1u, (uint)EndReason.Cancel);
        Assert.AreEqual(1u, DrawForce);
        Assert.AreEqual(2u, DrawInspect);
        Assert.AreEqual(3u, (uint)FrameOutcome.Waiting);
        Assert.AreEqual(512u, (uint)ChangedFlags.Stream);
    }

    [TestMethod]
    public void NativeLayoutsMatchAbiV3()
    {
        Assert.AreEqual(3u, AbiVersion());
        static void Layout<T>(int size, params (string Field, int Offset)[] fields)
        {
            Assert.AreEqual(size, Marshal.SizeOf<T>(), typeof(T).Name);
            foreach (var (field, offset) in fields)
                Assert.AreEqual(offset, Marshal.OffsetOf<T>(field).ToInt32(), $"{typeof(T).Name}.{field}");
        }

        Layout<Rgb>(3, ("R", 0), ("G", 1), ("B", 2));
        Layout<Appearance>(56, ("FontFamilyUtf8", 0), ("FontFamilyLength", 8), ("Palette", 16), ("FontSizeDip", 24),
            ("ScrollbackRows", 28), ("FontWeight", 32), ("PaletteCount", 34), ("DefaultCursorStyle", 36),
            ("DisableScrollback", 37), ("CustomColors", 38), ("Reserved0", 39), ("Foreground", 40), ("Reserved1", 43),
            ("Background", 44), ("Reserved2", 47), ("Cursor", 48), ("Reserved3", 51));
        Layout<Config>(16, ("Columns", 0), ("Rows", 4), ("Appearance", 8));
        Layout<LayoutResult>(8, ("Changed", 0), ("GraphicsHR", 4));
        Layout<SnapshotInfo>(16, ("TotalLength", 0), ("ReadyLength", 8));
        Layout<Snapshot>(88, ("Columns", 0), ("Rows", 2), ("CursorColumn", 4), ("CursorRow", 6), ("Visible", 8),
            ("PendingWrap", 9), ("Screen", 10), ("RenderHold", 11), ("ViewportActive", 12), ("Measured", 13),
            ("FontFallback", 14), ("Reserved0", 15), ("KittyFlags", 16), ("Modes", 20), ("CellWidth", 24),
            ("CellHeight", 28), ("Phase", 32), ("Reserved1", 36), ("TotalRows", 40), ("ScrollOffset", 48),
            ("VisibleRows", 56), ("Revision", 64), ("SnapshotBytes", 72), ("RestoredPrimaryRows", 80));
        Layout<Viewport>(16);
        // Check the record's wire order without relying on compiler-generated field names.
        Viewport viewport = new(120, 80, 2, 1.5f);
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref viewport, 1));
        Assert.AreEqual(120u, BitConverter.ToUInt32(bytes));
        Assert.AreEqual(80u, BitConverter.ToUInt32(bytes[4..]));
        Assert.AreEqual(2f, BitConverter.ToSingle(bytes[8..]));
        Assert.AreEqual(1.5f, BitConverter.ToSingle(bytes[12..]));
        Layout<Frame>(120, ("State", 0), ("Viewport", 88), ("BindSwapChain", 104), ("Outcome", 112), ("GraphicsHR", 116));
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
