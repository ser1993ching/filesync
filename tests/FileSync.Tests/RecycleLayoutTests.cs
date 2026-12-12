using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Storage.Recycle;

namespace FileSync.Tests;

/// <summary>
/// 回收区布局与状态目录落位门禁（`docs/任务计划.md` T1.5 第 1 条）。
///
/// 布局：<c>&lt;state&gt;/recycle/&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;</c>。
/// F15：任务数据目录误放在同步 root 内必须拒绝运行。
/// </summary>
public sealed class RecycleLayoutTests
{
    private static readonly DateTimeOffset Timestamp = new(2026, 3, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RecyclePath_UsesDateOperationAndOriginalNameLayout()
    {
        var path = RecyclePath.ForOperation(Timestamp, "op-20260305-0001", "readme.txt");

        Assert.Equal("20260305/op-20260305-0001/readme.txt", path.Value);
        Assert.Equal("20260305", path.DateBucket);
        Assert.Equal("op-20260305-0001", path.OperationId);
        Assert.Equal("readme.txt", path.OriginalName);
    }

    [Fact]
    public void RecyclePath_RoundTripsThroughText()
    {
        var path = RecyclePath.ForOperation(Timestamp, "op-1", "a b.txt");

        Assert.True(RecyclePath.TryParse(path.Value, out var parsed));
        Assert.Equal(path, parsed);
        Assert.Equal(path, RecyclePath.Parse(path.Value));
    }

    [Theory]
    [InlineData("2026030", "op-1", "a.txt")]
    [InlineData("202603051", "op-1", "a.txt")]
    [InlineData("20260305", "op 1", "a.txt")]
    [InlineData("20260305", "op/1", "a.txt")]
    [InlineData("20260305", "op-1", "")]
    [InlineData("20260305", "op-1", "a/b.txt")]
    [InlineData("20260305", "op-1", "a.txt ")]
    public void RecyclePath_RejectsMalformedSegments(string bucket, string operationId, string name)
    {
        Assert.False(RecyclePath.TryCreate(bucket, operationId, name, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void RecycleLayout_PlacesRecycleAreaUnderStateRoot()
    {
        var layout = RecycleLayout.ForStateRoot(Path.Combine(Path.GetTempPath(), "filesync-state-x"));

        Assert.Equal(
            Path.Combine(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "filesync-state-x")), "recycle"),
            layout.RecycleRoot);
    }

    [Fact]
    public void RecycleLayout_EntryUsesOperationAndOriginalName()
    {
        var layout = RecycleLayout.ForStateRoot(Path.Combine(Path.GetTempPath(), "filesync-state-y"));

        var entry = layout.CreateEntry("op-1", "folder", Timestamp);

        Assert.Equal("20260305/op-1/folder", entry.Value);
    }

    [Fact]
    public void StateRootGuard_RejectsStateRootInsideSyncRoot()
    {
        // F15：数据目录落在同步 root 内 → 内部状态会被当成用户数据同步出去。
        var syncRoot = Path.Combine(Path.GetTempPath(), "filesync-f15-sync");
        var stateRoot = Path.Combine(syncRoot, "state");

        Assert.True(StateRootGuard.IsOverlapping(stateRoot, syncRoot));
        Assert.Throws<InvalidOperationException>(() => StateRootGuard.EnsureNotOverlapping(stateRoot, syncRoot));
    }

    [Fact]
    public void StateRootGuard_RejectsSyncRootInsideStateRoot()
    {
        // 反向重叠同样危险：同步 root 落在数据目录里，扫描器会把自己的状态目录扫进来。
        var stateRoot = Path.Combine(Path.GetTempPath(), "filesync-f15-state");
        var syncRoot = Path.Combine(stateRoot, "docs");

        Assert.True(StateRootGuard.IsOverlapping(stateRoot, syncRoot));
        Assert.Throws<InvalidOperationException>(() => StateRootGuard.EnsureNotOverlapping(stateRoot, syncRoot));
    }

    [Fact]
    public void StateRootGuard_RejectsIdenticalRoots()
    {
        var root = Path.Combine(Path.GetTempPath(), "filesync-f15-same");

        Assert.True(StateRootGuard.IsOverlapping(root, root));
    }

    [Fact]
    public void StateRootGuard_AcceptsSeparateRoots()
    {
        var stateRoot = Path.Combine(Path.GetTempPath(), "filesync-f15-ok-state");
        var syncRoot = Path.Combine(Path.GetTempPath(), "filesync-f15-ok-sync");

        Assert.False(StateRootGuard.IsOverlapping(stateRoot, syncRoot));
        StateRootGuard.EnsureNotOverlapping(stateRoot, syncRoot);
    }

    [Fact]
    public void RecycleLayout_RejectsStateRootOverlappingSyncRoot()
    {
        var syncRoot = Path.Combine(Path.GetTempPath(), "filesync-f15-layout-sync");
        var stateRoot = Path.Combine(syncRoot, "state");

        Assert.Throws<InvalidOperationException>(() => RecycleLayout.ForStateRoot(stateRoot, syncRoot));
    }
}
