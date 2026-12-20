using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class CreateResultTests
{
    [TestMethod]
    public void ConfirmationIdentifiesBothTheSpaceAndItsTab()
    {
        SpaceId space = new("library");
        TabId tab = new("index");
        Assert.Throws<ArgumentException>(() => new CreateResult.Created(default, tab));
        Assert.Throws<ArgumentException>(() => new CreateResult.Created(space, default));
        Assert.AreEqual(new CreateResult.Created(space, tab), new CreateResult.Created(new("library"), new("index")));
        Assert.AreNotEqual(new CreateResult.Created(space, tab), new CreateResult.Created(new("archive"), tab));
    }

    [TestMethod]
    public void OnlyFailureCarriesADiagnostic()
    {
        foreach (var message in new string?[] { null, "", " \t" })
            Assert.Throws<ArgumentException>(() => new CreateResult.Failed(message!));
        Assert.AreEqual(new CreateResult.Failed("Unavailable"), new CreateResult.Failed("Unavailable"));
        Assert.AreEqual(new CreateResult.Disconnected(), new CreateResult.Disconnected());
        Assert.IsNull(typeof(CreateResult.Disconnected).GetProperty("Message"));
    }
}
