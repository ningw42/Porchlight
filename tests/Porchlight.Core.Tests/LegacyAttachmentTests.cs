using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

// Remove with the UTF-16 shim in #150. These are not IMultiplexer semantics.
[TestClass]
public class LegacyAttachmentTests
{
    [TestMethod]
    public async Task AcceptedStillReportsAValidatedGrantCrossingLocalDetach()
    {
        using var p = new Peer();
        await using var session = await p.Connect();
        var lease = session.Attach(new("peer", Peer.Address), 24, 80, _ => { });
        var (id, _) = await p.Request("terminal.attach");
        var close = lease.DisposeAsync();
        await p.Attached(id);
        Assert.IsEmpty(await p.Expect(4, 2));
        await p.Write(4, 2, []);
        await close.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(await lease.Accepted);
        Assert.IsTrue((await lease.Completion).IsLocalDetach);
    }

    [TestMethod]
    public async Task ConfirmedExitFlushesAPartialScalarToTheLegacyViewer()
    {
        using var p = new Peer();
        await using var session = await p.Connect();
        var text = new System.Text.StringBuilder();
        var lease = await p.Attach(session, chars => text.Append(chars));
        await p.Write(4, 0, [65, 0xe2]);
        await p.Credit(4, 2);
        Assert.AreEqual("A", text.ToString());
        await p.Write(4, 2, "{\"reason\":\"exited\"}"u8.ToArray());
        Assert.AreEqual(EndKind.Exited, (await lease.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
        Assert.AreEqual("A\uFFFD", text.ToString());
    }
}
