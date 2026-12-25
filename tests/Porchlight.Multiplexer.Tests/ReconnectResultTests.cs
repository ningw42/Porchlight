using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class ReconnectResultTests
{
    sealed record ExtraCase(ReconnectResult Original) : ReconnectResult(Original);

    [TestMethod]
    public void CopyingAResultCannotIntroduceAnotherOutcome()
    {
        ReconnectResult accepted = new ReconnectResult.Accepted();
        Assert.AreEqual(accepted, accepted with { });
        Assert.Throws<ArgumentException>(() => new ExtraCase(accepted));
    }

    [TestMethod]
    public void OnlyRefusalCarriesADiagnostic()
    {
        foreach (var message in new string?[] { null, "", " \t" })
            Assert.Throws<ArgumentException>(() => new ReconnectResult.Failed(message!));
        Assert.AreEqual(new ReconnectResult.Failed("Unavailable"), new ReconnectResult.Failed("Unavailable"));
        Assert.AreNotEqual(new ReconnectResult.Failed("Busy"), new ReconnectResult.Failed("Unavailable"));
        Assert.AreEqual(new ReconnectResult.Accepted(), new ReconnectResult.Accepted());
        Assert.AreEqual(new ReconnectResult.Disconnected(), new ReconnectResult.Disconnected());
        Assert.AreNotEqual<ReconnectResult>(new ReconnectResult.Accepted(), new ReconnectResult.Disconnected());
        Assert.IsNull(typeof(ReconnectResult.Disconnected).GetProperty("Message"));
    }
}
