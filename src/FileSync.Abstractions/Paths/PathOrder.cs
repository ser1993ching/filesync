namespace FileSync.Abstractions.Paths;

/// <summary>
/// 路径排序（前序遍历序）。
///
/// 约定：<b>目录必须排在自己的子项之前</b>。这样「按序输出」与「深度优先遍历」得到同一个序列，
/// 两侧端点的有序结果可以直接做 merge-walk（v3 同步引擎 §3.2）。
///
/// 比较键保留原始名称；大小写规则由调用方通过 <see cref="StringComparison"/> 传入，
/// 不在全局写死 OrdinalIgnoreCase（v3 NAS 适配层 §5）。
///
/// 比较过程不分配内存：按分段扫描字符串，不做 Split。
/// </summary>
public static class PathOrder
{
    /// <summary>
    /// 按前序遍历序比较两个相对路径。
    /// 目录前缀排在它的子项之前；分段内部按给定的大小写规则比较；
    /// 比较键完全相同时按原文字典序比较，保证是全序（索引校验依赖严格递增）。
    /// </summary>
    public static int Compare(RelativePath left, RelativePath right, StringComparison comparison)
    {
        var result = CompareSegmentWise(left.Value, right.Value, comparison);
        return result != 0 ? result : string.CompareOrdinal(left.Value, right.Value);
    }

    /// <summary>
    /// 只比较比较键（不附加原文字典序收尾）。
    /// 比较键相同但原始名称不同的两个路径就是**名称冲突**：
    /// 例如区分大小写时 "Report.txt" 与 "report.txt"（v3 同步引擎 §3.2、§5）。
    /// </summary>
    public static int CompareKeys(RelativePath left, RelativePath right, StringComparison comparison) =>
        CompareSegmentWise(left.Value, right.Value, comparison);

    /// <summary>
    /// 比较两个单级名称（同一目录下的兄弟项）。
    /// 主键按给定规则比较；比较键相同但原始名称不同时按序号比较，
    /// 保证「比较键相同的项必定相邻」，名称冲突检测依赖这一点。
    /// </summary>
    public static int CompareNames(string left, string right, StringComparison comparison)
    {
        var primary = string.Compare(left, right, comparison);
        return primary != 0 ? primary : string.CompareOrdinal(left, right);
    }

    /// <summary>路径比较器（前序遍历序）。</summary>
    public static IComparer<RelativePath> Comparer(StringComparison comparison) => new PathComparer(comparison);

    /// <summary>名称比较器（同一目录内的兄弟项）。</summary>
    public static IComparer<string> NameComparer(StringComparison comparison) => new NameComparerImpl(comparison);

    /// <summary>
    /// 逐段比较两个路径字符串。
    /// 规则：先按分段逐个比较；全部相同的长度里，短路径（目录）排在前。
    /// </summary>
    private static int CompareSegmentWise(string left, string right, StringComparison comparison)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        var i = 0;
        var j = 0;

        while (true)
        {
            var li = left.IndexOf(RelativePath.Separator, i);
            var lj = right.IndexOf(RelativePath.Separator, j);

            var leftSegment = li < 0 ? left.AsSpan(i) : left.AsSpan(i, li - i);
            var rightSegment = lj < 0 ? right.AsSpan(j) : right.AsSpan(j, lj - j);

            var result = leftSegment.CompareTo(rightSegment, comparison);
            if (result != 0)
            {
                return result;
            }

            // 两边都没有更多分段：分段比较结果相同（可能只是大小写不同）。
            if (li < 0 && lj < 0)
            {
                return 0;
            }

            // 一边没有更多分段：它是另一边的目录前缀，排在前面。
            if (li < 0)
            {
                return -1;
            }

            if (lj < 0)
            {
                return 1;
            }

            i = li + 1;
            j = lj + 1;
        }
    }

    private sealed class PathComparer(StringComparison comparison) : IComparer<RelativePath>
    {
        public int Compare(RelativePath x, RelativePath y) => CompareSegmentWise(x.Value, y.Value, comparison);
    }

    private sealed class NameComparerImpl(StringComparison comparison) : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            return CompareNames(x, y, comparison);
        }
    }
}
