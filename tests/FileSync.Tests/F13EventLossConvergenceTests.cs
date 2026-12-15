using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Audit;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Model;
using FileSync.Engine.Recovery;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// F13：丢事件后的最终一致性验收（阶段 3 T3.5，G3 出口门禁）。
///
/// 规范的原话（<c>docs/故障注入矩阵.md</c> F13）：
/// **事件队列溢出 / USN Journal 重建 → 标记 NeedReconcile 并完成补偿扫描**。
/// G3 的门禁是「人为丢事件/队列溢出后仍能收敛」与「监控关闭时功能等价（监控只是加速）」。
///
/// 这几条是**整个阶段 3 的存在理由**：事件只是提示，
/// 提示可能丢、可能溢出、可能整个源都失效 ——
/// 但系统必须**最终**收敛。所以这里用「会丢事件的源」去驱动真实的引擎，
/// 断言收敛，而不是断言「提示收到了」。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class F13EventLossConvergenceTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    /// <summary>注入时钟：审计到期判定必须可复现，不能靠真实时间睡觉。</summary>
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public F13EventLossConvergenceTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-f13-" + Guid.NewGuid().ToString("N"));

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
            TaskId = "task-f13",
            Name = "f13",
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
    public async Task 队列溢出_置脏_下一轮强制全量_变化被收敛()
    {
        // 事件源只报「溢出」：这是「我们可能漏了别的变化」的唯一可信信号。
        await using var monitor = new ChangeMonitor(
            [new ScriptedChangeSource([new ChangeHint
            {
                Kind = ChangeHintKind.Overflow,
                Path = RelativePath.Root,
                Source = "fake",
                ObservedAtUtc = DateTimeOffset.UtcNow,
            }])],
            _workspace.Layout.MonitorStatePath);

        await monitor.StartAsync(HealthyStartup(), CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var monitorLoop = monitor.RunAsync(cts.Token);

        // 等到置脏（提示被消费 → 标记变脏）。
        await WaitForDirtyAsync(cts.Token);

        // 用户在这期间改了 A 侧 —— 事件可能已经丢了，但完整扫描会看见。
        File.WriteAllText(Path.Combine(_rootA, "after-overflow.txt"), "x");

        var result = await RunAsync(audit: null);

        Assert.True(result.ReconcileRequired);
        Assert.True(result.ReconcileForced);
        Assert.True(result.ForcedFullScan);
        Assert.True(
            File.Exists(Path.Combine(_rootB, "after-overflow.txt")),
            "溢出后的强制全量扫描必须把变化同步过去。");

        cts.Cancel();
        await monitorLoop;
    }

    [Fact]
    public async Task 事件全部丢失_靠周期对账仍然收敛()
    {
        // 一个**什么都不报**的源 = 事件全丢（服务重启、缓冲区溢出没上报、NAS 不支持……）。
        await using var monitor = new ChangeMonitor(
            [new ScriptedChangeSource([])],
            _workspace.Layout.MonitorStatePath);

        await monitor.StartAsync(HealthyStartup(), CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var monitorLoop = monitor.RunAsync(cts.Token);

        // 第一轮：建立基线（本轮审计到期 → 强制全量）。
        var first = await RunAsync(audit: AuditOptions());
        Assert.True(first.AuditForced);
        Assert.False(first.ReconcileRequired);

        // 用户改了 A 侧，但事件**全丢**了：监控层什么都不知道。
        File.WriteAllText(Path.Combine(_rootA, "lost-event.txt"), "x");

        await Task.Delay(300);

        var dirty = await DirtyFlag.ReadAsync(_workspace.Layout.MonitorStatePath, CancellationToken.None);
        Assert.False(dirty?.Dirty ?? false);

        // 时间推进到审计到期（时钟是注入的，不靠真实时间睡觉）。
        _now = _now.AddHours(2);

        var second = await RunAsync(audit: AuditOptions());

        // 事件丢了，但周期对账兜住了：这一轮强制全量，变化被看见。
        Assert.True(second.AuditForced);
        Assert.True(second.ForcedFullScan);
        Assert.False(second.ReconcileRequired);
        Assert.True(
            File.Exists(Path.Combine(_rootB, "lost-event.txt")),
            "事件全丢时，周期对账必须兜住（否则变更永久漏掉）。");

        cts.Cancel();
        await monitorLoop;
    }

    [Fact]
    public async Task 监控关闭时功能等价_监控只是加速()
    {
        // 两对**内容相同但互不相干**的目录（各自独立的基线），
        // 否则第二轮看到的已经是「同步完了」的世界，比的就不是同一件事了。
        var pairA = await CreatePairAsync("with-monitor");
        var pairB = await CreatePairAsync("without-monitor");

        File.WriteAllText(Path.Combine(pairA.RootA, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(pairB.RootA, "a.txt"), "alpha");

        // 一边接入监控（但没有任何事件 → 标记永远不脏），一边完全不接入。
        var withMonitor = await new SyncEngine(
                pairA.Workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(pairA.Task, pairA.Workspace.Journal, pairA.Workspace.BaseStore, CancellationToken.None);

        var withoutMonitor = await new SyncEngine(
                pairB.Workspace.BuildEngineOptions(runStartupSequence: false) with { MonitorStatePath = null })
            .RunAsync(pairB.Task, pairB.Workspace.Journal, pairB.Workspace.BaseStore, CancellationToken.None);

        // 两次的结论必须一致：监控只是加速，不是正确性的来源。
        Assert.False(withMonitor.ReconcileRequired);
        Assert.False(withMonitor.ForcedFullScan);

        Assert.Equal(withMonitor.Plan.ItemCount, withoutMonitor.Plan.ItemCount);
        Assert.Equal(withMonitor.Plan.CopyCount, withoutMonitor.Plan.CopyCount);
        Assert.Equal(withMonitor.Plan.DeleteCount, withoutMonitor.Plan.DeleteCount);
        Assert.Equal(withMonitor.DestructiveAllowed, withoutMonitor.DestructiveAllowed);
        Assert.Equal(withMonitor.BaseAdvanced, withoutMonitor.BaseAdvanced);

        // 两边都必须真的把文件同步过去了（等价不是「都没干活」）。
        Assert.Equal(1, withMonitor.Plan.CopyCount);
        Assert.True(File.Exists(Path.Combine(pairA.RootB, "a.txt")));
        Assert.True(File.Exists(Path.Combine(pairB.RootB, "a.txt")));
    }

    [Fact]
    public async Task 脏标记在扫描未完成时不被清掉_下一轮仍然强制全量()
    {
        // 置脏 → 跑一轮（两侧都完整 → 标记被清）→ 再置脏 → 下一轮仍强制全量。
        await DirtyFlag.MarkDirtyAsync(_workspace.Layout.MonitorStatePath, "溢出", CancellationToken.None);

        var first = await RunAsync(audit: null);
        Assert.True(first.ReconcileForced);

        var afterFirst = await DirtyFlag.ReadAsync(_workspace.Layout.MonitorStatePath, CancellationToken.None);
        Assert.NotNull(afterFirst);
        Assert.False(afterFirst!.Dirty);

        await DirtyFlag.MarkDirtyAsync(_workspace.Layout.MonitorStatePath, "又溢出", CancellationToken.None);

        var second = await RunAsync(audit: null);
        Assert.True(second.ReconcileForced);
    }

    /// <summary>建一对独立的目录 + 工作区（用于「等价性」这类需要同起点对比的用例）。</summary>
    private async Task<(string RootA, string RootB, TaskWorkspace Workspace, SyncTask Task)> CreatePairAsync(string name)
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-f13-" + Guid.NewGuid().ToString("N"));
        var rootA = Path.Combine(basePath, "A");
        var rootB = Path.Combine(basePath, "B");
        var state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(rootA, resolveFileIds: false, stateRootPath: state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(rootB, resolveFileIds: false, stateRootPath: state);

        var task = new SyncTask
        {
            TaskId = "task-f13-" + name,
            Name = name,
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        var workspace = TaskWorkspace.Create(state, task);
        await workspace.InitializeAsync(CancellationToken.None);

        return (rootA, rootB, workspace, task);
    }

    /// <summary>审计配置：间隔 1 秒、最小间隔 0（时钟是注入的，所以判定完全可复现）。</summary>
    private AuditScheduleOptions AuditOptions() => new()
    {
        Interval = TimeSpan.FromSeconds(1),
        MinimumGapBetweenAudits = TimeSpan.Zero,
        MaxRunsBetweenAudits = 24,
        Clock = () => _now,
    };

    private async Task<SyncRunResult> RunAsync(AuditScheduleOptions? audit)
    {
        var options = _workspace.BuildEngineOptions(runStartupSequence: false, audit: audit) with
        {
            Clock = () => _now,
        };

        return await new SyncEngine(options)
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task WaitForDirtyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var state = await DirtyFlag.ReadAsync(_workspace.Layout.MonitorStatePath, ct).ConfigureAwait(false);

            // Generation > 0：排除「原子替换期间读不出来」的保守回退（Dirty=true / Generation=0）。
            if (state is { Dirty: true, Generation: > 0 })
            {
                return;
            }

            await Task.Delay(20, ct);
        }

        throw new TimeoutException("等待置脏超时。");
    }

    private static StartupSequenceReport HealthyStartup() => new()
    {
        Recovery = new RecoveryReport
        {
            JournalHealthy = true,
            TruncatedBytes = 0,
            PendingOperationCount = 0,
            ResolvedCount = 0,
            RetryableCount = 0,
            ManualRecoveryCount = 0,
            BaseAdvanced = false,
        },
        Cleanup = new TemporaryFileCleanupReport
        {
            ScannedCount = 0,
            TemporaryFileCount = 0,
            DeletedCount = 0,
            QuarantinedCount = 0,
            KeptCount = 0,
            SkippedCount = 0,
            DeletedBytes = 0,
            Truncated = false,
            ReasonCounts = new Dictionary<CleanupReason, int>(),
            Actions = [],
        },
        CleanupExecuted = true,
    };

    /// <summary>按脚本产出提示的测试替身（空脚本 = 事件全丢）。</summary>
    private sealed class ScriptedChangeSource : IChangeSource
    {
        private readonly IReadOnlyList<ChangeHint> _hints;

        public ScriptedChangeSource(IReadOnlyList<ChangeHint> hints) => _hints = hints;

        public string SourceId => "scripted";

        public bool IsReliable => false;

        public ValueTask StartAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<ChangeHint> WatchAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var hint in _hints)
            {
                ct.ThrowIfCancellationRequested();
                yield return hint;
            }

            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
