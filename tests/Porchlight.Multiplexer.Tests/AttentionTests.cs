using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class AttentionTests
{
    static readonly TerminalSessionId Session = new("opaque");
    sealed record ExtraCase(AttentionChange Original) : AttentionChange(Original)
    {
        public override TerminalSessionId SessionId => Original.SessionId;
    }

    [TestMethod]
    public void AChangeEitherRaisesThePayloadsSessionOrRetractsOneSession()
    {
        var done = new AgentAttention(Session, AttentionKind.Done, null, new("Editor", "edit"), "Local", "Work", "Review");
        Assert.AreEqual(new ProgramIdentity("Editor", "edit"), done.Program);
        AttentionChange raised = new AttentionChange.Raised(done);
        AttentionChange retracted = new AttentionChange.Retracted(Session);
        Assert.AreEqual(Session, raised.SessionId);
        Assert.AreEqual(Session, retracted.SessionId);
        Assert.AreEqual(raised, new AttentionChange.Raised(done with { }));
        Assert.AreEqual(retracted, new AttentionChange.Retracted(Session));
        Assert.AreNotEqual(retracted, new AttentionChange.Retracted(new("other")));
        Assert.AreNotEqual(raised, retracted);
        Assert.AreEqual(raised, raised with { });
        Assert.Throws<ArgumentNullException>(() => new AttentionChange.Raised(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new AttentionChange.Retracted(default(TerminalSessionId)));
        Assert.Throws<ArgumentException>(() => new ExtraCase(raised));
    }

    [TestMethod]
    public void DisplayFieldsCannotBeNull()
    {
        static AgentAttention Done(string machine = "", string space = "", string title = "") =>
            new(Session, AttentionKind.Done, null, new("Editor"), machine, space, title);

        Assert.Throws<ArgumentNullException>(() => new AgentAttention(Session, AttentionKind.Done, null, null!, "", "", ""));
        Assert.Throws<ArgumentNullException>(() => Done(machine: null!));
        Assert.Throws<ArgumentNullException>(() => Done(space: null!));
        Assert.Throws<ArgumentNullException>(() => Done(title: null!));
        Assert.AreNotEqual(Done(), Done(title: "Review"));
    }

    [TestMethod]
    public void AttentionRequiresASessionAndOnlyPromptsCanRequestInput()
    {
        static AgentAttention Create(TerminalSessionId id, AttentionKind kind, InputRequest? request = null) =>
            new(id, kind, request, new("Editor"), "Local", "Work", "Review");

        Assert.ThrowsExactly<ArgumentException>(() => Create(default, AttentionKind.Done));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Create(Session, (AttentionKind)42));
        Assert.ThrowsExactly<ArgumentException>(() => Create(Session, AttentionKind.NeedsInput, (InputRequest)42));
        Assert.ThrowsExactly<ArgumentException>(() => Create(Session, AttentionKind.Done, InputRequest.Auth));
        var prompt = Create(Session, AttentionKind.NeedsInput);
        Assert.AreEqual(prompt, Create(Session, AttentionKind.NeedsInput));
        Assert.AreNotEqual(prompt, Create(Session, AttentionKind.NeedsInput, InputRequest.Question));
        Assert.AreNotEqual(prompt, Create(Session, AttentionKind.Done));
    }
}
