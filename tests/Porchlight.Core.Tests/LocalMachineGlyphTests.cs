using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class LocalMachineGlyphTests
{
    [TestMethod]
    [DataRow(8, "\uE7F8")]
    [DataRow(9, "\uE7F8")]
    [DataRow(10, "\uE7F8")]
    [DataRow(14, "\uE7F8")]
    [DataRow(31, "\uE7F8")]
    [DataRow(30, "\uE70A")]
    [DataRow(32, "\uE70A")]
    [DataRow(3, "\uE977")]
    [DataRow(2, "\uE977")]
    [DataRow(99, "\uE977")]
    public async Task UsesTheGlyphForTheReportedChassis(int type, string expected)
    {
        var chassis = Task.FromResult<ushort[]>([(ushort)type]);
        Assert.AreEqual(expected, await LocalMachineGlyph.DetectAsync(chassis));
    }

    [TestMethod]
    public async Task MissingChassisKeepThePcGlyph()
    {
        Assert.AreEqual("\uE977", await LocalMachineGlyph.DetectAsync(Task.FromResult<ushort[]>([])));
    }

    [TestMethod]
    public async Task FailedLookupKeepsThePcGlyph()
    {
        var failure = Task.FromException<ushort[]>(new UnauthorizedAccessException());
        Assert.AreEqual("\uE977", await LocalMachineGlyph.DetectAsync(failure));
    }

    [TestMethod]
    public async Task LateLookupUsesTheFirstRecognizedChassis()
    {
        var lookup = new TaskCompletionSource<ushort[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var glyph = LocalMachineGlyph.DetectAsync(lookup.Task);
        Assert.IsFalse(glyph.IsCompleted);

        lookup.SetResult([2, 32, 9]);
        Assert.AreEqual("\uE70A", await glyph);
    }
}
