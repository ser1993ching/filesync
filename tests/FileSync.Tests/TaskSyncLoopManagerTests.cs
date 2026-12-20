using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Host.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// 常驻自动同步循环管理器（#40 方案 A 第 4 步）。
///
/// 盯三件事：
/// <list type="number">
/// <item>只为 <c>AutoSyncEffective</c> 的任务起循环（关掉的不起，没有任务时为空）；</item>
/// <item><b>超上限显式报</b>：超过 <see cref="TaskSyncLoopManager.MaxAutoSyncLoops"/>
/// 的任务不启循环，但必须能在 <c>Snapshot</c> 里看到「因上限未启用」——不得静默截断；</item>
/// <item>实时生效：<c>ApplyAsync</c> 关掉后循环停掉、打开后循环起来、删除配置后不剩孤儿。</item>
/// </list>
/// </summary>
[Trait("Category", "UnitTests")]
public sealed class TaskSyncLoopManagerTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public TaskSyncLoopManagerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-loopmgr-" + Guid.NewGuid().ToString("N")[..12]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响断言。
        }
    }

    [Fact]
    public async Task 没有任务_启动返回零且快照为空()
    {
        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        var (started, overLimit) = manager.StartAll(CancellationToken.None);

        Assert.Equal(0, started);
        Assert.Equal(0, overLimit);
        Assert.Empty(manager.Snapshot());
    }

    [Fact]
    public async Task 只为启用了自动同步的任务起循环()
    {
        AddTask("on-1", autoSync: true);
        AddTask("off-1", autoSync: false);
        AddTask("legacy-1", autoSync: null); // 缺省 → 开

        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        var (started, overLimit) = manager.StartAll(CancellationToken.None);

        Assert.Equal(2, started);
        Assert.Equal(0, overLimit);

        var ids = manager.Snapshot().Select(s => s.TaskId).OrderBy(x => x).ToArray();

        Assert.Equal(["legacy-1", "on-1"], ids);
    }

    [Fact]
    public async Task 超过上限_不启循环但快照里看得到原因()
    {
        var total = TaskSyncLoopManager.MaxAutoSyncLoops + 1;

        for (var i = 0; i < total; i++)
        {
            AddTask($"t-{i:D2}", autoSync: true);
        }

        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        var (started, overLimit) = manager.StartAll(CancellationToken.None);

        Assert.Equal(TaskSyncLoopManager.MaxAutoSyncLoops, started);
        Assert.Equal(1, overLimit);

        var snapshot = manager.Snapshot();

        Assert.Equal(total, snapshot.Count);

        var over = snapshot.Single(s => s.State == "over-limit");

        Assert.Contains("上限", over.Reason);
        Assert.Contains(TaskSyncLoopManager.MaxAutoSyncLoops.ToString(), over.Reason);
    }

    [Fact]
    public async Task 实时生效_关掉后循环停掉()
    {
        AddTask("t1", autoSync: true);

        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        manager.StartAll(CancellationToken.None);

        Assert.Single(manager.Snapshot());

        // 模拟 UI 改勾并保存后 Host 调 ApplyAsync。
        SaveTask("t1", autoSync: false);

        await manager.ApplyAsync("t1", CancellationToken.None);

        Assert.Empty(manager.Snapshot());
    }

    [Fact]
    public async Task 实时生效_打开后循环起来()
    {
        AddTask("t1", autoSync: false);

        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        manager.StartAll(CancellationToken.None);

        Assert.Empty(manager.Snapshot());

        SaveTask("t1", autoSync: true);

        await manager.ApplyAsync("t1", CancellationToken.None);

        Assert.Single(manager.Snapshot());
    }

    [Fact]
    public async Task 任务被删除_循环停掉且不留孤儿()
    {
        AddTask("t1", autoSync: true);

        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        manager.StartAll(CancellationToken.None);

        Assert.Single(manager.Snapshot());

        new TaskStore(_dataRoot).Remove("t1");

        await manager.ApplyAsync("t1", CancellationToken.None);

        Assert.Empty(manager.Snapshot());
    }

    [Fact]
    public async Task Dispose_停掉所有循环()
    {
        AddTask("t1", autoSync: true);
        AddTask("t2", autoSync: true);

        var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate());

        manager.StartAll(CancellationToken.None);

        Assert.Equal(2, manager.Snapshot().Count);

        await manager.DisposeAsync();

        Assert.Empty(manager.Snapshot());
    }

    // ------------------------------------------------------------ helpers

    private void AddTask(string taskId, bool? autoSync)
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = taskId,
            RootA = _rootA,
            RootB = _rootB,
            AutoSync = autoSync,
        });
    }

    private void SaveTask(string taskId, bool? autoSync)
    {
        var store = new TaskStore(_dataRoot);
        var existing = store.Find(taskId)!;

        store.Update(existing with { AutoSync = autoSync });
    }
}
