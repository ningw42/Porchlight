using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class CloseResultTests
{
    sealed record ExtraCase(CloseResult Original) : CloseResult(Original);

    [TestMethod]
    public void CopyingAResultCannotIntroduceAnotherOutcome()
    {
        CloseResult accepted = new CloseResult.Accepted();
        Assert.AreEqual(accepted, accepted with { });
        Assert.Throws<ArgumentException>(() => new ExtraCase(accepted));
    }

    [TestMethod]
    public void OnlyRefusalCarriesADiagnostic()
    {
        foreach (var message in new string?[] { null, "", " \t" })
            Assert.Throws<ArgumentException>(() => new CloseResult.Failed(message!));
        Assert.AreEqual(new CloseResult.Failed("Unavailable"), new CloseResult.Failed("Unavailable"));
        Assert.AreNotEqual(new CloseResult.Failed("Busy"), new CloseResult.Failed("Unavailable"));
        Assert.AreEqual(new CloseResult.Accepted(), new CloseResult.Accepted());
        Assert.AreEqual(new CloseResult.Disconnected(), new CloseResult.Disconnected());
        Assert.AreNotEqual<CloseResult>(new CloseResult.Accepted(), new CloseResult.Disconnected());
        Assert.IsNull(typeof(CloseResult.Disconnected).GetProperty("Message"));
    }
}
