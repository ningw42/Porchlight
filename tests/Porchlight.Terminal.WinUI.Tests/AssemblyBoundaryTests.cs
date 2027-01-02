using System.Reflection;
using System.Reflection.Metadata;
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

        using var image = new PEReader(File.OpenRead(root.Location));
        var metadata = image.GetMetadataReader();
        // OS clipboard access and launches belong to the host.
        bool isView = assembly == "Porchlight.Terminal.WinUI";
        if (isView)
        {
            foreach (var handle in metadata.TypeReferences)
            {
                var type = metadata.GetTypeReference(handle);
                var ns = metadata.GetString(type.Namespace);
                var name = metadata.GetString(type.Name);
                if (ns.EndsWith("Windows.ApplicationModel.DataTransfer", StringComparison.Ordinal))
                    Assert.IsFalse(name.Contains("Clipboard", StringComparison.OrdinalIgnoreCase), $"{ns}.{name}");
                if (ns.EndsWith("Windows.System", StringComparison.Ordinal))
                    Assert.IsFalse(name.Contains("Launcher", StringComparison.OrdinalIgnoreCase), $"{ns}.{name}");
                Assert.IsFalse(ns == "System.Diagnostics" && name is "Process" or "ProcessStartInfo", $"{ns}.{name}");
            }
        }
        foreach (var method in metadata.MethodDefinitions)
        {
            var import = metadata.GetMethodDefinition(method).GetImport();
            if (import.Module.IsNil) continue;
            var library = metadata.GetString(metadata.GetModuleReference(import.Module).Name);
            Assert.IsFalse(library.Contains("ghostty", StringComparison.OrdinalIgnoreCase), library);
            Assert.IsFalse(library.Contains("windowscodecs", StringComparison.OrdinalIgnoreCase), library);
            Assert.IsFalse(library.Contains("dwrite", StringComparison.OrdinalIgnoreCase), library);
            Assert.IsFalse(library.Contains("win2d", StringComparison.OrdinalIgnoreCase), library);
            if (isView) AssertNoHostOperation(metadata.GetString(import.Name));
        }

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

    private static void AssertNoHostOperation(string entryPoint)
    {
        Assert.IsFalse(entryPoint.Contains("Clipboard", StringComparison.OrdinalIgnoreCase), entryPoint);
        Assert.IsFalse(entryPoint.StartsWith("ShellExecute", StringComparison.OrdinalIgnoreCase), entryPoint);
        Assert.IsFalse(entryPoint.StartsWith("CreateProcess", StringComparison.OrdinalIgnoreCase), entryPoint);
        Assert.IsFalse(entryPoint.Equals("WinExec", StringComparison.OrdinalIgnoreCase), entryPoint);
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
            int lookup = imports.ReadInt32();
            imports.Offset += 8;
            int name = imports.ReadInt32();
            if (name == 0) break;
            var reader = image.GetSectionData(name).GetReader();
            int length = reader.IndexOf(0);
            names.Add(reader.ReadUTF8(length).ToLowerInvariant());
            int address = imports.ReadInt32();
            // Both supported architectures use 64-bit thunks. The high bit marks
            // an ordinal; named imports start with a two-byte loader hint.
            var table = image.GetSectionData(lookup == 0 ? address : lookup).GetReader();
            for (long thunk; (thunk = table.ReadInt64()) != 0;)
            {
                if (thunk < 0) continue;
                var symbol = image.GetSectionData(checked((int)thunk + 2)).GetReader();
                AssertNoHostOperation(symbol.ReadUTF8(symbol.IndexOf(0)));
            }
        }
        Assert.Contains("kernel32.dll", names);
        if (file == "Porchlight.Terminal.dll")
        {
            Assert.Contains("ghostty-vt.dll", names);
            Assert.Contains("ole32.dll", names);
        }
        foreach (var name in names)
            Assert.IsTrue(name is "ghostty-vt.dll" or "ntdll.dll" or "kernel32.dll"
                || name.StartsWith("api-ms-win-crt-", StringComparison.Ordinal)
                || (file == "Porchlight.Terminal.dll" && name is "d3d11.dll" or "dxgi.dll" or "d2d1.dll" or "dwrite.dll" or "ole32.dll"), name);
    }

    [TestMethod]
    public void StreamDrawAndInputOrdinalsMatchAbiV8()
    {
        Assert.AreEqual(0u, (uint)TerminalStreamKind.Empty);
        Assert.AreEqual(1u, (uint)TerminalStreamKind.VtRepaint);
        Assert.AreEqual(2u, (uint)TerminalStreamKind.Snapshot);
        Assert.AreEqual(3u, (uint)TerminalPhase.Ready);
        Assert.AreEqual(4u, (uint)TerminalPhase.Live);
        Assert.AreEqual(6u, (uint)TerminalPhase.Cancelled);
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 3 }, Enum.GetValues<TerminalCursorStyle>().Select(x => (byte)x).ToArray());
        Assert.AreEqual(0u, (uint)EndReason.Eof);
        Assert.AreEqual(1u, (uint)EndReason.Cancel);
        Assert.AreEqual(1u, DrawForce);
        Assert.AreEqual(2u, DrawInspect);
        Assert.AreEqual(3u, (uint)FrameOutcome.Waiting);
        Assert.AreEqual(512u, (uint)ChangedFlags.Stream);
        Assert.AreEqual(1024u, (uint)ChangedFlags.Selection);
        Assert.AreEqual(2048u, (uint)ChangedFlags.InputReset);
        TextFlags[] text = [TextFlags.HasPosition, TextFlags.CursorVisible, TextFlags.GraphemeClustering,
            TextFlags.PendingWrap, TextFlags.PreeditActive];
        CollectionAssert.AreEqual(new uint[] { 1, 2, 4, 8, 16 }, text.Select(x => (uint)x).ToArray());
        ClauseStyle[] styles = [ClauseStyle.Input, ClauseStyle.Converted, ClauseStyle.TargetConverted,
            ClauseStyle.TargetUnconverted, ClauseStyle.Error, ClauseStyle.Fixed];
        CollectionAssert.AreEqual(new uint[] { 0, 1, 2, 3, 4, 5 }, styles.Select(x => (uint)x).ToArray());
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2 }, new byte[] {
            (byte)ActiveEnd.End, (byte)ActiveEnd.Start, (byte)ActiveEnd.None });
        PointerAction[] actions = [PointerAction.Begin, PointerAction.Update, PointerAction.Hover,
            PointerAction.Wheel, PointerAction.Exit, PointerAction.AutoscrollTick, PointerAction.Sync, PointerAction.Cancel];
        CollectionAssert.AreEqual(new uint[] { 1, 2, 3, 4, 5, 6, 7, 8 }, actions.Select(x => (uint)x).ToArray());
        PointerButtons[] buttons = [PointerButtons.Left, PointerButtons.Middle, PointerButtons.Right, PointerButtons.X1, PointerButtons.X2];
        CollectionAssert.AreEqual(new byte[] { 1, 2, 4, 8, 16 }, buttons.Select(x => (byte)x).ToArray());
        CollectionAssert.AreEqual(new uint[] { 1, 2, 4, 1, 2, 4, uint.MaxValue, 256, 512 }, new uint[] {
            (uint)PointerFlags.CheckScrollOffset, (uint)PointerFlags.AllowReport, (uint)PointerFlags.Horizontal,
            (uint)PointerEffects.Handled, (uint)PointerEffects.Capture, (uint)PointerEffects.Autoscroll,
            WheelPage, PointerPacketBytes, PointerMaxCopies });
        CollectionAssert.AreEqual(new byte[] { 8, 16, 32 }, new byte[] {
            (byte)PointerFlags.AllowCopy, (byte)PointerFlags.AllowPaste, (byte)PointerFlags.CopyOnSelection });
        Assert.AreEqual(8u, (uint)PointerEffects.Copy);
        Assert.AreEqual(16u, (uint)PointerEffects.Paste);
        Assert.AreEqual(9u, (uint)PointerAction.DiscardFrame);
        CollectionAssert.AreEqual(new byte[] { 64, 128 }, new byte[] { (byte)PointerFlags.AllowLink, (byte)PointerFlags.LinkOnly });
        Assert.AreEqual(32u, (uint)PointerEffects.LinkHover);
        Assert.AreEqual(64u, (uint)PointerEffects.Link);
        Assert.AreEqual(3u, (uint)RequestKind.Link);
        Assert.AreEqual(1u, (uint)RequestKind.PointerCopy);
        Assert.AreEqual(2u, (uint)RequestKind.ProgramWrite);
        Assert.AreEqual(0u, (uint)RequestDisposition.Absent);
        Assert.AreEqual(1u, (uint)RequestDisposition.Clear);
        Assert.AreEqual(2u, (uint)RequestDisposition.Text);
        Assert.AreEqual(64u, (uint)TerminalInputModes.ModifyOtherKeys2);
        Assert.AreEqual(128u, (uint)TerminalInputModes.AutoRepeat);
        KeyFlags[] flags = [KeyFlags.Extended, KeyFlags.Composing, KeyFlags.HasUnicodeChar,
            KeyFlags.AllowWin32Input, KeyFlags.ComposedText, KeyFlags.AltNumpadCandidate];
        CollectionAssert.AreEqual(new ushort[] { 1, 2, 4, 8, 16, 32 }, flags.Select(x => (ushort)x).ToArray());
        Assert.AreEqual(1u, (uint)KeyOutcome.ScrollToBottom);
        Assert.AreEqual(2u, (uint)KeyOutcome.AltNumpad);
        Assert.AreEqual(4u, (uint)KeyOutcome.SuppressedRepeat);
    }

    [TestMethod]
    public void NativeLayoutsMatchAbiV8()
    {
        Assert.AreEqual(8u, AbiVersion());
        Assert.AreEqual(9, (int)Status.Cancelled);
        Assert.AreEqual(10, (int)Status.Rejected);
        static void Layout<T>(int size, params (string Field, int Offset)[] fields)
        {
            Assert.AreEqual(size, Marshal.SizeOf<T>(), typeof(T).Name);
            foreach (var (field, offset) in fields)
                Assert.AreEqual(offset, Marshal.OffsetOf<T>(field).ToInt32(), $"{typeof(T).Name}.{field}");
        }

        Layout<TerminalRgb>(3);
        TerminalRgb rgb = new(12, 34, 56);
        Assert.IsTrue(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref rgb, 1)).SequenceEqual(new byte[] { 12, 34, 56 }));
        Layout<Appearance>(56, ("FontFamilyUtf8", 0), ("FontFamilyLength", 8), ("Palette", 16), ("FontSizeDip", 24),
            ("ScrollbackRows", 28), ("FontWeight", 32), ("PaletteCount", 34), ("DefaultCursorStyle", 36),
            ("DisableScrollback", 37), ("CustomColors", 38), ("Reserved0", 39), ("Foreground", 40), ("Reserved1", 43),
            ("Background", 44), ("Reserved2", 47), ("Cursor", 48), ("CustomSelection", 51), ("Selection", 52), ("Reserved3", 55));
        Layout<Config>(16, ("Columns", 0), ("Rows", 4), ("Appearance", 8));
        Layout<LayoutResult>(8, ("Changed", 0), ("GraphicsHR", 4));
        Layout<KeyEvent>(40, ("Code", 0), ("Action", 4), ("UnshiftedCodepoint", 8), ("Modifiers", 12),
            ("ConsumedModifiers", 14), ("Text", 16), ("TextLength", 24), ("VirtualKey", 32), ("ScanCode", 34),
            ("UnicodeChar", 36), ("Flags", 38));
        Layout<KeyResult>(16, ("Written", 0), ("Outcome", 8), ("Reserved", 12));
        Layout<FocusResult>(8, ("Changed", 0), ("Report", 4), ("ReportLength", 7));
        Layout<SnapshotInfo>(16, ("TotalLength", 0), ("ReadyLength", 8));
        Layout<Snapshot>(88, ("Columns", 0), ("Rows", 2), ("CursorColumn", 4), ("CursorRow", 6), ("Visible", 8),
            ("PendingWrap", 9), ("Screen", 10), ("RenderHold", 11), ("ViewportActive", 12), ("Measured", 13),
            ("FontFallback", 14), ("HasSelection", 15), ("KittyFlags", 16), ("Modes", 20), ("CellWidth", 24),
            ("CellHeight", 28), ("Phase", 32), ("MappingEpoch", 36), ("TotalRows", 40), ("ScrollOffset", 48),
            ("VisibleRows", 56), ("Revision", 64), ("SnapshotBytes", 72), ("RestoredPrimaryRows", 80));
        Layout<PointerEvent>(72, ("XPx", 0), ("YPx", 8), ("TimeNs", 16), ("RepeatIntervalNs", 24),
            ("PresentedScrollOffset", 32), ("Action", 40), ("MappingEpoch", 44), ("WheelDelta", 48),
            ("WheelLines", 52), ("RepeatWidthPx", 56), ("RepeatHeightPx", 58), ("Modifiers", 60), ("Flags", 62), ("Buttons", 63),
            ("PresentedRevision", 64));
        Layout<PointerResult>(276, ("Changed", 0), ("Effects", 4), ("MappingEpoch", 8), ("AutoscrollIntervalMs", 12),
            ("ByteCount", 16), ("Copies", 18), ("Bytes", 20));
        Layout<Viewport>(16);
        // Check the record's wire order without relying on compiler-generated field names.
        Viewport viewport = new(120, 80, 2, 1.5f);
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref viewport, 1));
        Assert.AreEqual(120u, BitConverter.ToUInt32(bytes));
        Assert.AreEqual(80u, BitConverter.ToUInt32(bytes[4..]));
        Assert.AreEqual(2f, BitConverter.ToSingle(bytes[8..]));
        Assert.AreEqual(1.5f, BitConverter.ToSingle(bytes[12..]));
        Layout<Frame>(184, ("State", 0), ("Viewport", 88), ("BindSwapChain", 104), ("Outcome", 112), ("GraphicsHR", 116), ("Text", 120));
        Layout<TextBasis>(64, ("ResetEpoch", 0), ("Revision", 8), ("PreeditRevision", 16), ("Viewport", 24),
            ("CellWidthPx", 40), ("CellHeightPx", 44), ("BarWidthPx", 48), ("Columns", 52), ("Rows", 54),
            ("Column", 56), ("Row", 58), ("Flags", 60));
        Layout<PreeditClause>(12, ("Start", 0), ("End", 4), ("Style", 8));
        Layout<Preedit>(40, ("Text", 0), ("Clauses", 8), ("Length", 16), ("ClauseCount", 20), ("SelectionStart", 24),
            ("SelectionEnd", 28), ("ActiveEnd", 32), ("Interim", 33));
        Layout<CompositionEdit>(32, ("ResetEpoch", 0), ("Commit", 8), ("Next", 16), ("CommitLength", 24));
        Layout<CompositionResult>(24, ("Written", 0), ("PreeditRevision", 8), ("Changed", 16));
        Layout<TextExtent>(20, ("LeftPx", 0), ("TopPx", 4), ("RightPx", 8), ("BottomPx", 12), ("Clipped", 16));
    }

    [TestMethod]
    public unsafe void CompositionRoundTripsThroughTheDeployedSurfaceAndWarpTarget()
    {
        using var surface = new SurfaceHandle(() => Assert.Fail("Stream faulted"), SetViewport, SetAppearance);
        using var target = new TargetHandle(TargetKind.Offscreen, Driver.Warp);
        surface.Begin(TerminalStreamKind.Empty);
        Assert.AreEqual(Status.Ok, SetFocused(surface, 1, 0, out _));
        var viewport = new Viewport(643, 325, 1.25f, 1.5f);
        Assert.AreEqual(Status.Ok, SetViewport(surface, viewport, out _));
        surface.Write("\x1b[?9001h\x1b[?2027h\x1b[?25l\x1b[2;3H"u8, [], out _);
        var epoch = surface.ResetEpoch;
        var before = surface.State;
        fixed (char* prefix = "日", suffix = "😀")
        {
            PreeditClause clause = new() { End = 2, Style = ClauseStyle.TargetConverted };
            Preedit preview = new() { Text = suffix, Length = 2, Clauses = &clause, ClauseCount = 1,
                SelectionStart = 2, SelectionEnd = 2 };
            CompositionEdit edit = new() { ResetEpoch = epoch, Commit = prefix, CommitLength = 1, Next = &preview };
            Assert.AreEqual(Status.BufferTooSmall, ApplyComposition(surface, edit, null, 0, out var probe));
            Assert.AreEqual((nuint)3, probe.Written);
            Assert.AreEqual(before, surface.State);
            byte* bytes = stackalloc byte[3];
            Assert.AreEqual(Status.Ok, ApplyComposition(surface, edit, bytes, 3, out var result));
            Assert.IsTrue(new ReadOnlySpan<byte>(bytes, (int)result.Written).SequenceEqual("日"u8));
            Assert.IsTrue(result.Changed.HasFlag(ChangedFlags.Frame));
            Assert.AreEqual(Status.Ok, Draw(target, surface, 0, out var frame));
            Assert.AreEqual(FrameOutcome.Drawn, frame.Outcome);
            var b = frame.Text;
            Assert.AreEqual(viewport, b.Viewport);
            Assert.AreEqual(TextFlags.HasPosition | TextFlags.GraphemeClustering | TextFlags.PreeditActive, b.Flags);
            Assert.AreEqual(Status.Ok, MeasureText(b, epoch, result.PreeditRevision, &preview, 0, 2, out var box));
            Assert.AreEqual(2 * (int)b.CellWidthPx, box.LeftPx);
            Assert.AreEqual(4 * (int)b.CellWidthPx, box.RightPx);
            Assert.AreEqual((int)b.CellHeightPx, box.TopPx);
            Assert.AreEqual(0u, box.Clipped);
            Assert.IsTrue(surface.Reset().HasFlag(ChangedFlags.InputReset));
            Assert.AreEqual(Status.Cancelled, ApplyComposition(surface, edit, bytes, 3, out _));
            Assert.AreEqual(Status.InvalidState, MeasureText(b, surface.ResetEpoch, result.PreeditRevision, &preview, 0, 0, out _));
        }
    }

    [TestMethod]
    public void SelectionRoundTripsThroughTheNativeAbi()
    {
        using var surface = new SurfaceHandle(() => Assert.Fail("Stream faulted"), SetViewport, SetAppearance);
        surface.Begin(TerminalStreamKind.Empty);
        var appearance = new TerminalAppearance();
        Assert.AreEqual(new TerminalRgb(38, 79, 120), appearance.Selection);
        var black = appearance with { Selection = new(0, 0, 0) };
        Assert.AreNotEqual(appearance, black);
        Assert.IsTrue(surface.TrySetAppearance(black, out _));
        surface.Write("héllo"u8, [], out _);
        var before = surface.State;
        Assert.AreNotEqual(0u, before.MappingEpoch);
        Assert.IsFalse(before.HasSelection);
        Assert.AreEqual(Status.Ok, surface.Pointer(new() { Action = PointerAction.Begin, Buttons = PointerButtons.Left,
            MappingEpoch = before.MappingEpoch }, out var press));
        Assert.AreEqual(PointerEffects.Handled | PointerEffects.Capture, press.Effects);
        Assert.AreEqual(Status.Ok, surface.Pointer(new() { Action = PointerAction.Update, Buttons = PointerButtons.Left,
            XPx = 5 * before.CellSize.WidthPx - 0.1 }, out var drag));
        Assert.IsTrue(drag.Changed.HasFlag(ChangedFlags.Selection));
        Assert.AreEqual(Status.Ok, surface.Pointer(new() { Action = PointerAction.Update }, out var release));
        Assert.AreEqual(PointerEffects.Handled, release.Effects);
        foreach (var result in new[] { press, drag, release })
        {
            Assert.AreEqual((ushort)0, result.ByteCount);
            Assert.AreEqual((ushort)0, result.Copies);
        }
        Assert.IsTrue(surface.State.HasSelection);
        Assert.AreEqual("héllo", surface.ReadSelectedText());
        Assert.IsTrue(surface.ClearSelection().HasFlag(ChangedFlags.Selection));
        Assert.AreEqual("", surface.ReadSelectedText());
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
            || name.Contains("Ghostty", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DirectWrite", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Win2D", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Microsoft.Graphics.Canvas", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Herdr", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Rex", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Porchlight.Rex", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Porchlight.Multiplexer", StringComparison.OrdinalIgnoreCase), name);
    }
}
