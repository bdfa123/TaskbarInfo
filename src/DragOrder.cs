namespace TaskbarInfo;

public static class DragOrder
{
    /// <summary>
    /// 把第 from 个拖到坐标 at 时应处的新位置。指针离开自己、并且换位后仍落在自己里面才换，
    /// 所以宽度不同的格子之间也不会来回跳。
    /// </summary>
    public static int IndexAt(IReadOnlyList<double> sizes, int from, double at)
    {
        var start = sizes.Take(from).Sum();
        var to = from;
        while (to + 1 < sizes.Count && at >= start + Math.Max(sizes[from], sizes[to + 1])) start += sizes[++to];
        if (to > from) return to;
        while (to > 0 && at < Math.Min(start, start - sizes[to - 1] + sizes[from])) start -= sizes[--to];
        return to;
    }
}
