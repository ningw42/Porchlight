using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class BackstagePickerLayoutTests
{
    [TestMethod]
    [DataRow(440, 2, 80)]
    [DataRow(440, 10, 400)]
    [DataRow(440, 11, 400)]
    [DataRow(436, 11, 400)]
    [DataRow(435, 11, 360)]
    [DataRow(700, 30, 400)]
    public void FlatViewportEndsAtTheLastCompleteRow(int available, int count, int expected)
    {
        Assert.AreEqual(expected, BackstagePickerLayout.ResultsHeight(available, 36, 40, 0, [count]));
    }

    [TestMethod]
    [DataRow(440, 400)]
    [DataRow(280, 220)]
    [DataRow(316, 280)]
    public void EachHeadingNeedsRoomForItsFirstTerminal(int available, int expected)
    {
        Assert.AreEqual(expected, BackstagePickerLayout.ResultsHeight(available, 36, 40, 20, [5, 4, 3]));
    }

    [TestMethod]
    [DataRow(260, 146)]
    [DataRow(112, 64)]
    [DataRow(48, 24)]
    [DataRow(40, 20)]
    [DataRow(0, 0)]
    public void UseMeasuredSizesAndAllowScrollingWhenEvenTheFirstGroupCannotStart(int available, int expected)
    {
        Assert.AreEqual(expected, BackstagePickerLayout.ResultsHeight(available, 48, 60, 26, [2, 1]));
    }
}
