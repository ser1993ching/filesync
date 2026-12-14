using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Layout;

namespace FileSync.Tests;

/// <summary>
/// 引擎侧的「置脏 → 强制全量对账」接线（阶段 3 T3.4）。
///
/// 这些用例守的是最终一致性的那条腿：
/// **外面发生了变化（或我们可能漏了变化）→ 下一轮必须重新完整地看一遍**。
///
/// 用真实 NTFS 临时目录 + 真实端点：判定链（扫描 → 三方 → 计划 → 执行）必须在
/// 真实文件系统上成立，合成端点会掩盖「文件到底有没有被复制过去」这类问题。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SyncEngineMonitorTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    public SyncEngineMonitorTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-mon-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _task = new SyncTask
        {
            TaskId = "task-monitor",
            Name = "monitor",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);
    }

    public void Dispose()
    {
        _workspace.Dispose();

        var basePath = Path.GetDirectoryName(_rootA)!;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(basePath))
                {
                    Directory.Delete(basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 没有置脏时_引擎行为与阶段2完全一致()
    {
        await RunAsync();

        var result = await RunAsync();

        Assert.False(result.ReconcileRequired);
        Assert.False(result.ReconcileForced);
        Assert.False(result.ForcedFullScan);
    }

    [Fact]
    public async Task 监控层置脏后_本轮强制全量扫描_并把变化收敛掉()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        // 第一轮：建立基线。
        await RunAsync();

        // 模拟监控层：用户改了 B 侧，同时事件队列溢出了（我们可能漏了别的变化）。
        File.WriteAllText(Path.Combine(_rootB, "b.txt"), "beta");
        await DirtyFlag.MarkDirtyAsync(
            _workspace.Layout.MonitorStatePath,
            "变化源「fsw:…」报告事件丢失或溢出（Overflow）",
            CancellationToken.None);

        var result = await RunAsync();

        Assert.True(result.ReconcileRequired);
        Assert.True(result.ReconcileForced);
        Assert.True(result.ForcedFullScan);
        Assert.Contains("溢出", result.ReconcileReason!, StringComparison.Ordinal);

        // 强制全量的意义在于「重新完整地看一遍」：B 侧的新文件必须被复制过去。
        Assert.True(File.Exists(Path.Combine(_rootA, "b.txt")), "B 侧新增文件应被同步到 A 侧。");
        Assert.Equal(1, result.Plan.CopyCount);
    }

    [Fact]
    public async Task 完整扫描之后_标记被清掉_下一轮回到普通模式()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");
        await RunAsync();

        await DirtyFlag.MarkDirtyAsync(_workspace.Layout.MonitorStatePath, "变化提示", CancellationToken.None);

        var forced = await RunAsync();
        Assert.True(forced.ReconcileForced);

        var state = await DirtyFlag.ReadAsync(_workspace.Layout.MonitorStatePath, CancellationToken.None);
        Assert.NotNull(state);
        Assert.False(state!.Dirty);

        var next = await RunAsync();
        Assert.False(next.ReconcileRequired);
        Assert.False(next.ReconcileForced);
    }

    [Fact]
    public async Task 不接入监控时_即使标记文件是脏的_引擎也不看它()
    {
        await DirtyFlag.MarkDirtyAsync(_workspace.Layout.MonitorStatePath, "变化提示", CancellationToken.None);

        var options = _workspace.BuildEngineOptions(runStartupSequence: false) with { MonitorStatePath = null };

        var result = await new SyncEngine(options)
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.False(result.ReconcileRequired);
        Assert.False(result.ForcedFullScan);
    }

    private async Task<FileSync.Engine.Sync.SyncRunResult> RunAsync()
    {
        var engine = new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false));

        return await engine.RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }
}
