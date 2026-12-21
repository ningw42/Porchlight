using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class AttachmentContractTests
{
    [TestMethod]
    public void BothDimensionsCoverExactlyTheNonzeroUnsigned16BitRange()
    {
        Assert.AreEqual(1, new TerminalSize(1, 65535).Rows);
        Assert.AreEqual(65535, new TerminalSize(1, 65535).Columns);
        Assert.AreEqual(65535, new TerminalSize(65535, 1).Rows);
        Assert.AreEqual(1, new TerminalSize(65535, 1).Columns);
        foreach (int invalid in new[] { -1, 0, 65536 })
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalSize(invalid, 80));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalSize(24, invalid));
        }
    }

    [TestMethod]
    public void DisplayUsesValueEqualityAndOnlyPositiveCellPixels()
    {
        var colors = new TerminalDisplay(new(205, 214, 244), new(30, 30, 46), new(245, 224, 220));
        Assert.IsNull(colors.Cell);
        var measured = colors with { Cell = new(9, 21) };
        Assert.AreEqual(new TerminalDisplay(colors.Foreground, colors.Background, colors.Cursor, new(9, 21)), measured);
        Assert.AreEqual(9, measured.Cell.Width);
        Assert.AreEqual(21, measured.Cell.Height);
        foreach (int invalid in new[] { -1, 0 })
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CellPixels(invalid, 1));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CellPixels(1, invalid));
        }
    }

    [TestMethod]
    public void OnlyDetachIsSilentAndOnlyDefinedOutcomesAreValid()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AttachmentEnd((AttachmentEndKind)42, "unknown"));
        Assert.IsNull(new AttachmentEnd(AttachmentEndKind.Detached, null).Message);
        foreach (string message in new[] { "", " ", "notice" })
            Assert.Throws<ArgumentException>(() => new AttachmentEnd(AttachmentEndKind.Detached, message));

        foreach (var kind in new[] { AttachmentEndKind.Unavailable, AttachmentEndKind.Exited, AttachmentEndKind.Disconnected })
        {
            foreach (var invalid in new string?[] { null, "", " 	" })
                Assert.Throws<ArgumentException>(() => new AttachmentEnd(kind, invalid));
            var end = new AttachmentEnd(kind, "notice");
            Assert.AreEqual(kind, end.Kind);
            Assert.AreEqual("notice", end.Message);
        }
    }

    [TestMethod]
    public void ByteNativeSinkDoesNotNeedAFlushHandler()
    {
        ITerminalOutput sink = new ByteSink();
        sink.EndOfStream();
    }

    sealed class ByteSink : ITerminalOutput
    {
        public void Write(ReadOnlySpan<byte> bytes) => Assert.Fail("Flushing must not synthesize output.");
    }
}
