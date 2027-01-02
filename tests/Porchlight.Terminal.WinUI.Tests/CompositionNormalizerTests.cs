using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class CompositionNormalizerTests
{
    [TestMethod]
    [DataRow("", true, null, "")]
    [DataRow("にほん", true, null, "にほん")]
    [DataRow("", false, null, null)]
    [DataRow("日本", false, "日本", null)]
    public void OpenUnresolvedTextIsNeverAFinalCommit(string text, bool active, string? prefix, string? preview)
    {
        var edit = CompositionNormalizer.Normalize(new(text, []), active);
        Assert.IsNotNull(edit);
        Assert.AreEqual(prefix, edit.Value.Committed);
        Assert.AreEqual(preview, edit.Value.Next?.Text);
    }

    [TestMethod]
    public void KoreanInterimBlockIsUnsettledWithoutAComposingRange()
    {
        var edit = CompositionNormalizer.Normalize(new("한ㄱ", [], new(1, 2, ActiveEnd.None, true)), active: true);
        Assert.AreEqual("한", edit?.Committed);
        var next = edit?.Next;
        Assert.IsNotNull(next);
        Assert.AreEqual("ㄱ", next.Text);
        Assert.AreEqual(new CompositionSelection(0, 1, ActiveEnd.None, true), next.Selection);
    }

    [TestMethod]
    public void OffsetsSplittingSurrogatesRejectTheWholeEditEvenInRetiredText()
    {
        var document = new TransitoryDocument("😀x", [(2, 3)]);
        Assert.IsNull(CompositionNormalizer.Normalize(document with { Selection = new(1, 1) }, true));
        Assert.IsNull(CompositionNormalizer.Normalize(document with { Ranges = [(2, 3), (0, 1)] }, true));
        Assert.IsNull(CompositionNormalizer.Normalize(document with { Clauses = [new() { End = 1 }] }, true));
    }

    [TestMethod]
    public void RetiresOnlyTheStableUtf16PrefixAndClipsSurvivingClauses()
    {
        var edit = CompositionNormalizer.Normalize(new("😀日本語", [(4, 5), (3, 4)], new(2, 4, ActiveEnd.Start),
            [new() { End = 2 }, new() { Start = 2, End = 4, Style = ClauseStyle.Converted },
             new() { Start = 4, End = 5, Style = ClauseStyle.TargetConverted }]), active: true);
        Assert.AreEqual("😀日", edit?.Committed);
        var next = edit?.Next;
        Assert.IsNotNull(next);
        Assert.AreEqual("本語", next.Text);
        Assert.AreEqual(new CompositionSelection(0, 1, ActiveEnd.Start), next.Selection);
        CollectionAssert.AreEqual(new PreeditClause[] { new() { End = 1, Style = ClauseStyle.Converted },
            new() { Start = 1, End = 2, Style = ClauseStyle.TargetConverted } }, next.Clauses);
    }
}
