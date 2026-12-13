using FileSync.Abstractions.Paths;
using Xunit;

namespace FileSync.Tests;

/// <summary>
/// 冲突副本命名（保留名约定）。
///
/// 这里单独测名字生成：执行器要靠"第几代"来决定落点，
/// 生成规则一旦回归（比如第二代又变回第一代的名字），
/// 同路径反复冲突的项就会永远失败（随机模型的 seed 21/22 就是踩到这个）。
/// </summary>
public sealed class ReservedPathsTests
{
    [Fact]
    public void First_Conflict_Copy_Keeps_Historic_Name()
    {
        Assert.Equal(
            "report.txt.filesync-conflict-b",
            ReservedPaths.ConflictFileName("report.txt", "b"));
    }

    [Fact]
    public void Later_Conflict_Copies_Get_Ordinal_Suffix()
    {
        Assert.Equal("report.txt.filesync-conflict-b-2", ReservedPaths.ConflictFileName("report.txt", "b", 2));
        Assert.Equal("report.txt.filesync-conflict-a-3", ReservedPaths.ConflictFileName("report.txt", "a", 3));
    }

    [Fact]
    public void Ordinal_One_Is_Identical_To_The_Legacy_Overload()
    {
        Assert.Equal(
            ReservedPaths.ConflictFileName("report.txt", "a"),
            ReservedPaths.ConflictFileName("report.txt", "a", 1));
    }

    [Fact]
    public void Ordinal_Must_Be_Positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReservedPaths.ConflictFileName("report.txt", "a", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReservedPaths.ConflictFileName("report.txt", "a", -1));
    }

    [Fact]
    public void Empty_Names_Are_Rejected()
    {
        Assert.ThrowsAny<ArgumentException>(() => ReservedPaths.ConflictFileName(string.Empty, "a"));
        Assert.ThrowsAny<ArgumentException>(() => ReservedPaths.ConflictFileName("report.txt", string.Empty));
    }
}
