namespace Porchlight.Core;

public static class BackstagePickerLayout
{
    public static double ResultsHeight(double availableHeight, double pinnedHeight, double rowHeight,
        double headingHeight, IEnumerable<int> groupSizes)
    {
        double content = Math.Min(440, availableHeight);
        // If search alone would consume the window, share the remaining space
        // between the pinned field and the scrollable viewport.
        if (content <= pinnedHeight) return Math.Max(0, content / 2);
        double budget = content - pinnedHeight;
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
