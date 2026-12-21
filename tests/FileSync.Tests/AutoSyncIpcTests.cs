using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Host.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// 自动同步的 IPC 接线（#40 第 6 步 + 第 9 步）。
///
/// 盯两件事：
/// <list type="number">
/// <item>
/// <b>实时生效</b>：<c>SaveTaskConfig</c> 之后不用重启 Host，循环就跟着配置走；
/// <c>DeleteTask</c> 之后不留孤儿循环。
/// </item>
/// <item>
/// <b>状态可见</b>：任务列表里能看到「配置说开」与「状态说在跑 / 为什么没跑」。
/// </item>
/// </list>
///
/// ### root 用真实目录
///
/// 任务配置校验要求同步目录**存在**（否则直接拒绝保存）。
/// 每个用例一套自己的目录（_rootA/_rootB 按用例隔离），所以不会互相踩；
/// 循环的能力探测会在这些目录里建了再删文件，但每个用例只有 1 个任务。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class AutoSyncIpcTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public AutoSyncIpcTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-asipc-" + Guid.NewGuid().ToString("N")[..12]);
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
    public async Task 保存配置后_循环实时启停_不用重启Host()
    {
        var gate = new TaskSerialGate();
        await using var manager = new TaskSyncLoopManager(_dataRoot, gate);

        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            onShutdownRequested: null,
            runs: null,
            centers: null,
            settings: null,
            recycle: null,
            configs: new TaskConfigService(_dataRoot),
            autoSync: manager);

        // 新建一个**关闭**自动同步的任务。
        var save = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig(autoSync: false) }),
            CancellationToken.None);

        var saveResponse = Assert.IsType<SaveTaskConfigResponse>(save.Response);

        Assert.True(saveResponse.Ok);
        var taskId = saveResponse.Config!.TaskId;

        // 还没开 → 不该有循环。
        await WaitForStable(() => manager.Snapshot().Count, 0);

        // 改成开 → 实时生效。
        await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest
            {
                Config = saveResponse.Config with { AutoSync = true },
            }),
            CancellationToken.None);

        await WaitForStable(() => manager.Snapshot().Count, 1);

        Assert.Single(manager.Snapshot());

        // 再改回关 → 循环停掉。
        await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest
            {
                Config = saveResponse.Config with { AutoSync = false },
            }),
            CancellationToken.None);

        await WaitForStable(() => manager.Snapshot().Count, 0);

        Assert.Empty(manager.Snapshot());
    }

    [Fact]
    public async Task 首次新建任务不写AutoSync字段_也立刻开始自动同步()
    {
        // 现场反馈：「首次配置完还要再点一次『立即同步』才开始自动同步」。
        //
        // 新建界面**不写** AutoSync 字段（`null` = 用户从没选过 = 生效值 true，
        // 见 UiNewTaskView）。所以这条链路必须自己把循环起起来 ——
        // 不能指望用户在界面上再补一次「开」或者按一次「立即同步」。
        var gate = new TaskSerialGate();
        await using var manager = new TaskSyncLoopManager(_dataRoot, gate);

        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            onShutdownRequested: null,
            runs: null,
            centers: null,
            settings: null,
            recycle: null,
            configs: new TaskConfigService(_dataRoot),
            autoSync: manager);

        var save = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig(autoSync: null) }),
            CancellationToken.None);

        var response = Assert.IsType<SaveTaskConfigResponse>(save.Response);

        Assert.True(response.Ok);
        Assert.Null(response.Config!.AutoSync);
        Assert.True(response.Config.AutoSyncEffective, "不写该字段时生效值必须是「开」。");

        // 保存完就该有循环（不需要重启 Host，也不需要再手动同步一次）。
        //
        // 这里用「等到出现」而不是「等到稳定」：本条只保存一次，
        // 不存在后续 Apply 把它停掉的可能，不需要稳定判据（也免得并行跑时钟窗口不够）。
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (manager.Snapshot().Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        var loop = Assert.Single(manager.Snapshot());

        Assert.Equal(response.Config.TaskId, loop.TaskId);
    }

    [Fact]
    public async Task 删除任务后_循环停掉不留孤儿()
    {
        var gate = new TaskSerialGate();
        await using var manager = new TaskSyncLoopManager(_dataRoot, gate);

        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            onShutdownRequested: null,
            runs: null,
            centers: null,
            settings: null,
            recycle: null,
            configs: new TaskConfigService(_dataRoot),
            autoSync: manager);

        var save = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig(autoSync: true) }),
            CancellationToken.None);

        var saveResponse = Assert.IsType<SaveTaskConfigResponse>(save.Response);
        var taskId = saveResponse.Config!.TaskId;

        await WaitForStable(() => manager.Snapshot().Count, 1);

        await host.DispatchAsync(
            IpcProtocol.Serialize(new DeleteTaskRequest { TaskId = taskId }),
            CancellationToken.None);

        await WaitForStable(() => manager.Snapshot().Count, 0);

        Assert.Empty(manager.Snapshot());
    }

    [Fact]
    public async Task 任务列表能看到自动同步的开关与运行状态()
    {
        var gate = new TaskSerialGate();
        await using var manager = new TaskSyncLoopManager(_dataRoot, gate);

        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            onShutdownRequested: null,
            runs: null,
            centers: null,
            settings: null,
            recycle: null,
            configs: new TaskConfigService(_dataRoot),
            autoSync: manager);

        var save = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig(autoSync: true) }),
            CancellationToken.None);

        var saveResponse = Assert.IsType<SaveTaskConfigResponse>(save.Response);

        await WaitForStable(() => manager.Snapshot().Count, 1);

        var list = await host.DispatchAsync(
            IpcProtocol.Serialize(new ListTasksRequest { Offset = 0, Limit = 10 }),
            CancellationToken.None);

        var listResponse = Assert.IsType<ListTasksResponse>(list.Response);

        Assert.True(listResponse.Ok);

        var summary = Assert.Single(listResponse.Page.Items);

        Assert.True(summary.AutoSyncEnabled);
        Assert.Equal("running", summary.AutoSyncState);
    }

    [Fact]
    public async Task 没装循环管理器时_任务列表照常返回_只是没有自动同步状态()
    {
        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            onShutdownRequested: null,
            runs: null,
            centers: null,
            settings: null,
            recycle: null,
            configs: new TaskConfigService(_dataRoot));

        var save = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig(autoSync: true) }),
            CancellationToken.None);

        var saveResponse = Assert.IsType<SaveTaskConfigResponse>(save.Response);

        Assert.True(saveResponse.Ok);

        var list = await host.DispatchAsync(
            IpcProtocol.Serialize(new ListTasksRequest { Offset = 0, Limit = 10 }),
            CancellationToken.None);

        var listResponse = Assert.IsType<ListTasksResponse>(list.Response);

        Assert.True(listResponse.Ok);
        Assert.Single(listResponse.Page.Items);

        // 配置说开，但本 Host 没跑循环 —— 状态必须是 null，**不能假装在跑**。
        Assert.True(listResponse.Page.Items[0].AutoSyncEnabled);
        Assert.Null(listResponse.Page.Items[0].AutoSyncState);
    }

    // ------------------------------------------------------------ helpers

    private TaskConfig NewConfig(bool? autoSync) => new()
    {
        Name = "任务",
        RootA = _rootA,
        RootB = _rootB,
        Direction = SyncDirection.TwoWay,
        ConflictPolicy = ConflictPolicy.KeepBoth,
        DeleteModeA = DeleteMode.Recycle,
        DeleteModeB = DeleteMode.Recycle,
        AutoSync = autoSync,
    };

    /// <summary>
    /// 等待状态**稳定**在期望值上（连续一段时间不变）。
    ///
    /// ★ 为什么不能只等「条件成立」：保存配置是**异步生效**的
    /// （<c>RequestApply</c> 是 fire-and-forget），一次保存可能对应多次
    /// 「起循环 → 停循环」的过渡。看到「循环数为 1」就断言是不行的 ——
    /// 紧跟着的那次 Apply 会把它停掉。
    ///
    /// 等待「稳定」才是正确口径：产品语义是「最后一次保存生效」。
    /// </summary>
    /// <param name="count">当前循环数。</param>
    /// <param name="expected">期望的循环数。</param>
    /// <param name="stableMs">要连续保持多久才算稳定。</param>
    private static async Task WaitForStable(Func<int> count, int expected, int stableMs = 400)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(8000);
        var last = count();
        var lastChangeAt = DateTime.UtcNow;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);

            var current = count();

            if (current != last)
            {
                last = current;
                lastChangeAt = DateTime.UtcNow;
                continue;
            }

            if (current == expected && DateTime.UtcNow - lastChangeAt >= TimeSpan.FromMilliseconds(stableMs))
            {
                return;
            }
        }

        Assert.Fail($"等待循环数稳定在 {expected} 超时（实际 {last}）。");
    }
}
