using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 路径排序（前序遍历序）测试。
///
/// 排序规则决定了扫描索引的物理顺序与两侧端点 merge-walk 的正确性：
/// 目录必须排在自己的子项之前，且比较必须是全序（比较键相同也要有确定次序）。
/// </summary>
public class PathOrderTests
{
    [Fact]
    public void Directory_Sorts_Before_Its_Children()
    {
        var parent = RelativePath.Parse("a");
        var child = RelativePath.Parse("a/b");

        Assert.True(PathOrder.Compare(parent, child, StringComparison.OrdinalIgnoreCase) < 0);
        Assert.True(PathOrder.Compare(child, parent, StringComparison.OrdinalIgnoreCase) > 0);
    }

    [Fact]
    public void Sibling_With_Prefix_Sorts_By_Full_Segment()
    {
        // "a" 是目录，"a.txt" 是文件：按整段比较，"a" 在前。
        var directory = RelativePath.Parse("a");
        var file = RelativePath.Parse("a.txt");

        Assert.True(PathOrder.Compare(directory, file, StringComparison.OrdinalIgnoreCase) < 0);
        Assert.True(PathOrder.Compare(file, directory, StringComparison.OrdinalIgnoreCase) > 0);
    }

    [Fact]
    public void Nested_Path_Sorts_Before_Sibling_With_Longer_Name()
    {
        // "a/b" 与 "a.txt"："a" 段先比，"a" < "a.txt"。
        var nested = RelativePath.Parse("a/b");
        var file = RelativePath.Parse("a.txt");

        Assert.True(PathOrder.Compare(nested, file, StringComparison.OrdinalIgnoreCase) < 0);
    }

    [Fact]
    public void Case_Insensitive_Comparison_Ignores_Case_But_Stays_Total_Order()
    {
        var upper = RelativePath.Parse("A");
        var lower = RelativePath.Parse("a");

        Assert.NotEqual(0, PathOrder.Compare(upper, lower, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            -Math.Sign(PathOrder.Compare(upper, lower, StringComparison.OrdinalIgnoreCase)),
            Math.Sign(PathOrder.Compare(lower, upper, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Case_Sensitive_Comparison_Treats_Different_Case_As_Different()
    {
        var upper = RelativePath.Parse("A");
        var lower = RelativePath.Parse("a");

        Assert.NotEqual(0, PathOrder.Compare(upper, lower, StringComparison.Ordinal));
    }

    [Fact]
    public void Equal_Paths_Compare_Equal()
    {
        Assert.Equal(0, PathOrder.Compare(RelativePath.Parse("a/b"), RelativePath.Parse("a/b"), StringComparison.Ordinal));
    }

    [Fact]
    public void Name_Comparison_Tie_Breaks_By_Ordinal()
    {
        // 比较键相同（A/a）但原始名称不同：必须给出确定次序，
        // 否则「比较键相同的项必定相邻」不成立，名称冲突检测会漏判。
        Assert.True(PathOrder.CompareNames("A", "a", StringComparison.OrdinalIgnoreCase) < 0);
        Assert.True(PathOrder.CompareNames("a", "A", StringComparison.OrdinalIgnoreCase) > 0);
        Assert.Equal(0, PathOrder.CompareNames("a", "a", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Name_Comparison_Respects_Case_Sensitivity()
    {
        Assert.NotEqual(0, PathOrder.CompareNames("A", "a", StringComparison.Ordinal));
    }

    [Fact]
    public void Comparer_Is_Consistent_With_Compare()
    {
        var comparer = PathOrder.Comparer(StringComparison.OrdinalIgnoreCase);
        var paths = new[]
        {
            RelativePath.Parse("b"),
            RelativePath.Parse("a/z"),
            RelativePath.Parse("a"),
            RelativePath.Parse("a.txt"),
            RelativePath.Parse("a/b"),
        };

        Array.Sort(paths, comparer);

        Assert.Equal(
            ["a", "a/b", "a/z", "a.txt", "b"],
            paths.Select(p => p.Value));
    }
}
