using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class IdentityTests
{
    [TestMethod]
    public void ProgramIdentityRequiresADisplayNameAndAllowsOnlyNonblankIds()
    {
        var program = new ProgramIdentity("");
        Assert.IsNull(program.Id);
        Assert.Throws<ArgumentNullException>(() => new ProgramIdentity(null!));
        Assert.Throws<ArgumentNullException>(() => program with { DisplayName = null! });
        foreach (var invalid in new[] { "", " \t" })
        {
            Assert.Throws<ArgumentException>(() => new ProgramIdentity("Tool", invalid));
            Assert.Throws<ArgumentException>(() => program with { Id = invalid });
        }
        var tool = program with { DisplayName = "Tool", Id = "company/tool" };
        Assert.AreEqual(new ProgramIdentity("Tool", "company/tool"), tool);
        Assert.IsNull((tool with { Id = null }).Id);
    }

    [TestMethod]
    public void TokensAreNonemptyAndComparedOrdinallyWithinTheirOwnKind()
    {
        Check(value => new MachineId(value));
        Check(value => new SpaceId(value));
        Check(value => new TabId(value));
        Check(value => new TerminalSessionId(value));
        Assert.IsFalse(new TabId("same").Equals((object)new TerminalSessionId("same")));

        static void Check<T>(Func<string, T> create) where T : struct
        {
            Assert.Throws<ArgumentException>(() => create(null!));
            Assert.Throws<ArgumentException>(() => create(""));
            Assert.AreEqual(create(" X / #42 "), create(" X / #42 "));
            Assert.AreNotEqual(create("X"), create("x"));
            Assert.AreNotEqual(create(" X "), create("X"));
            Assert.AreNotEqual(create("é"), create("é"));
        }
    }
}
