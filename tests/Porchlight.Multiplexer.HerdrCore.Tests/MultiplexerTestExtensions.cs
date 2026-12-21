using System.Threading.Channels;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

static class MultiplexerTestExtensions
{
    internal static async Task<IMultiplexer> OpenMultiplexer(this Peer peer, object[] terminals, bool remote = false) =>
        new HerdrCoreMultiplexer(await peer.OpenSnapshot(terminals, docs: false, remote: remote));

    internal static TerminalSessionId SessionId(this IMultiplexer mux, string address = Peer.Address) =>
        mux.CurrentSnapshot.Sessions.Values.Single(t => t.DisplayLocator == address).Id;

    internal static IEnumerable<LiveTerminal> TerminalsIn(this MachineDirectory directory, Machine machine, TerminalSpace space) =>
        directory.On(machine).Where(t => t.Space.Id == space.Id);

    internal static string?[] BackstageLocators(this MultiplexerSnapshot snapshot, TerminalSessionId pane) =>
        snapshot.Backstage.Where(b => b.OriginPaneSessionId == pane)
            .Select(b => snapshot.Sessions[b.SessionId].DisplayLocator).ToArray();

    internal static Func<Task<MultiplexerSnapshot>> Observe(this IMultiplexer mux)
    {
        var signals = Channel.CreateUnbounded<MultiplexerSnapshot>();
        mux.SnapshotChanged += () => signals.Writer.TryWrite(mux.CurrentSnapshot);
        return () => signals.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
    }
}
