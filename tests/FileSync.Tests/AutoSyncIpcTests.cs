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
        Assert.Empty(manager.Snapshot());

        // 改成开 → 实时生效。
        await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest
            {
                Config = saveResponse.Config with { AutoSync = true },
            }),
            CancellationToken.None);

        await WaitUntil(() => manager.Snapshot().Count == 1);

        Assert.Single(manager.Snapshot());

        // 再改回关 → 循环停掉。
        await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest
            {
                Config = saveResponse.Config with { AutoSync = false },
            }),
            CancellationToken.None);

        await WaitUntil(() => manager.Snapshot().Count == 0);

        Assert.Empty(manager.Snapshot());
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

        await WaitUntil(() => manager.Snapshot().Count == 1);

        await host.DispatchAsync(
            IpcProtocol.Serialize(new DeleteTaskRequest { TaskId = taskId }),
            CancellationToken.None);

        await WaitUntil(() => manager.Snapshot().Count == 0);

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

        await WaitUntil(() => manager.Snapshot().Count == 1);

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

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"等待条件成立超时（{timeoutMs} ms）。");
    }
}
