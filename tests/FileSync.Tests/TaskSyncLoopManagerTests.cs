using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Host.Monitoring;
using FileSync.Ui;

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
///
/// ### 为什么这些任务的 root 指向**不存在的目录**
///
/// 循环起来后会做端点能力探测，而探测**会在 root 里建了再删文件**
/// （<c>EndpointCapabilityProbe</c>）。若多个任务共用同一对目录，
/// 它们的探测会互相踩（实测报 <c>UnauthorizedAccessException</c>），
/// 还会拖慢整轮测试（几十个循环同时跑）。
/// 指向不存在的目录 = 端点立刻不可达 = 循环快速失败收工，
/// 既不碰磁盘也不会与别的用例抢资源。
/// </summary>
[Trait("Category", "UnitTests")]
public sealed class TaskSyncLoopManagerTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;

    public TaskSyncLoopManagerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-loopmgr-" + Guid.NewGuid().ToString("N")[..12]);
        _dataRoot = Path.Combine(_root, "data");

        Directory.CreateDirectory(_dataRoot);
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

        var logs = new List<string>();
        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate(), m =>
        {
            lock (logs)
            {
                logs.Add(m);
            }
        });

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

        var logs = new List<string>();
        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate(), m =>
        {
            lock (logs)
            {
                logs.Add(m);
            }
        });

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

        var logs = new List<string>();
        await using var manager = new TaskSyncLoopManager(_dataRoot, new TaskSerialGate(), m =>
        {
            lock (logs)
            {
                logs.Add(m);
            }
        });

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

    /// <summary>
    /// 端点异常必须**带得动侧别**，且「不知道」时如实为 null（不许瞎填）。
    ///
    /// ### 这条守的是什么
    ///
    /// 现场问的是「我的 NAS 断了还是本地盘掉了」。而侧别在引擎里本来就有，
    /// 出引擎时被解包丢掉了 —— 于是界面只能说「等待端点恢复」，等于没说。
    /// 修法是在异常上带 <see cref="EndpointException.Side"/>，由引擎在捕获处补上。
    ///
    /// 三条铁律各有对应断言：
    /// <list type="bullet">
    /// <item>补上就记得住（<c>WithSide("b")</c> → <c>Side == "b"</c>）；</item>
    /// <item>**先到先得**：内层已判定过的侧别，外层不得改口；</item>
    /// <item><c>"?"</c>（引擎内部的 UnknownSide 占位符）一律丢弃 ——
    ///       宁可说「不知道」，也不能让界面写出「? 侧不可达」。</item>
    /// </list>
    /// </summary>
    [Fact]
    public void 端点异常带得动侧别_且不认识的占位符被丢弃()
    {
        var ex = new EndpointException(EndpointErrorKind.EndpointUnavailable, "拨不通");

        Assert.Null(ex.Side);

        // 补上侧别后返回自身（堆栈不变，只是多了个答案）。
        Assert.Same(ex, ex.WithSide("b"));
        Assert.Equal("b", ex.Side);

        // 先到先得：外层再说是 a 也不改口。
        ex.WithSide("a");
        Assert.Equal("b", ex.Side);
    }

    /// <summary><c>"?"</c> 是内部占位符，绝不能流到界面上变成「? 侧不可达」。</summary>
    [Fact]
    public void 未知侧占位符不会流到界面上()
    {
        var ex = new EndpointException(EndpointErrorKind.EndpointUnavailable, "拨不通")
            .WithSide("?");

        Assert.Null(ex.Side);
    }

    /// <summary>
    /// 「哪一侧掉的」要一路走到快照上（供 UI 显示）。
    ///
    /// 这条不拨真网络：现场那台 NAS 回不来时 TCP 超时能卡几十秒，
    /// 拿它当单测的输入只会得到一条随机红的用例（本文件第一版就是这么红的）。
    /// 这里直接验证状态对象与 IPC 契约这条**确定性**的链路。
    /// </summary>
    [Fact]
    public void 等待状态带着侧别与错误原因走到IPC契约()
    {
        var status = new AutoSyncLoopStatus(
            "nas-1",
            "running",
            Reason: null,
            ConsecutiveFailures: 0,
            WaitingSinceUtc: new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
            WaitingSide: "b",
            WaitingError: "找不到网络路径（Win32 53）");

        // Host 把循环状态叠进 TaskSummary 时必须原样带上这两项，
        // 少带一个，界面上就少一样用户最想知道的信息。
        var summary = new TaskSummary
        {
            TaskId = status.TaskId,
            Name = "nas-1",
            RootA = @"C:\a",
            RootB = @"\\nas\share\b",
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            State = TaskRunState.Idle,
            AutoSyncEnabled = true,
            AutoSyncState = status.State,
            AutoSyncReason = status.Reason,
            AutoSyncWaitingSinceUtc = status.WaitingSinceUtc,
            AutoSyncWaitingSide = status.WaitingSide,
            AutoSyncWaitingError = status.WaitingError,
        };

        Assert.Equal("b", summary.AutoSyncWaitingSide);
        Assert.Equal("找不到网络路径（Win32 53）", summary.AutoSyncWaitingError);
        Assert.NotNull(summary.AutoSyncWaitingSinceUtc);

        // 界面上必须能说出「B 端」和原因。
        Assert.Equal("A✓ B✗", UiTaskColumns.ReachableText(summary));
        Assert.Equal("开·等", UiTaskColumns.AutoSyncText(summary));
    }

    private void AddTask(string taskId, bool? autoSync)
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = taskId,

            // 指向不存在的目录：端点立刻不可达，循环快速失败收工，
            // 不碰磁盘也不抢别的用例的资源（见类注释）。
            RootA = Path.Combine(_root, "missing", taskId, "a"),
            RootB = Path.Combine(_root, "missing", taskId, "b"),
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
