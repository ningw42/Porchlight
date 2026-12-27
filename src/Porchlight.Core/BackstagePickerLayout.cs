namespace Porchlight.Core;

public static class BackstagePickerLayout
{
    public static double ResultsHeight(double availableHeight, double pinnedHeight, double rowHeight,
        double headingHeight, IEnumerable<int> groupSizes)
    {
        double budget = Math.Max(0, Math.Min(440, availableHeight) - pinnedHeight);
        double height = 0;
        foreach (int count in groupSizes)
        {
            double rows = Math.Floor((budget - height - headingHeight) / rowHeight);
            if (rows < 1) return height == 0 ? budget : height;
            height += headingHeight + Math.Min(rows, count) * rowHeight;
            if (rows < count) break;
        }
        return height;
    }
}
