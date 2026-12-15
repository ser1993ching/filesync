using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Paths;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Recovery;
using FileSync.Engine.Sync;

namespace FileSync.Tests;

/// <summary>
/// 持续监控编排层（阶段 3 T3.4）。
///
/// 三条被钉死的纪律：
/// <list type="number">
/// <item>变化提示 → 置脏（下一轮强制全量对账）；</item>
/// <item>恢复未收敛 → **拒绝启动监控**（监控启动永不早于 Recovery 完成）；</item>
/// <item>溢出 / 来源丢失单独计数（「我们可能漏了」必须看得见）。</item>
/// </list>
/// </summary>
public sealed class ChangeMonitorTests : IDisposable
{
    private readonly string _directory;

    private readonly string _flagPath;

    public ChangeMonitorTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "filesync-monitor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _flagPath = Path.Combine(_directory, "dirty.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论。
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 变化提示会把标记置脏()
    {
        await using var monitor = new ChangeMonitor(
            [new FakeChangeSource([Hint(ChangeHintKind.Changed)])],
            _flagPath);

        await monitor.StartAsync(HealthyStartup(), CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = monitor.RunAsync(cts.Token);

        var state = await WaitForDirtyAsync(cts.Token);

        Assert.True(state.Dirty);
        Assert.Equal(1, state.Generation);
        Assert.Contains("变化提示", state.Reason!, StringComparison.Ordinal);

        cts.Cancel();
        await running;

        Assert.True(monitor.Report.HintCount >= 1);
    }

    [Fact]
    public async Task 溢出提示单独计数_并把可能漏了写进原因()
    {
        await using var monitor = new ChangeMonitor(
            [new FakeChangeSource([Hint(ChangeHintKind.Overflow)])],
            _flagPath);

        await monitor.StartAsync(HealthyStartup(), CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = monitor.RunAsync(cts.Token);

        var state = await WaitForDirtyAsync(cts.Token);

        Assert.True(state.Dirty);
        Assert.Contains("溢出", state.Reason!, StringComparison.Ordinal);
        Assert.True(monitor.Report.ReconcileHintCount >= 1);

        cts.Cancel();
        await running;
    }

    [Fact]
    public async Task 恢复未收敛时拒绝启动监控()
    {
        await using var monitor = new ChangeMonitor(
            [new FakeChangeSource([])],
            _flagPath);

        var blocked = await Assert.ThrowsAsync<RecoveryBlockedException>(
            () => monitor.StartAsync(BlockedStartup(), CancellationToken.None));

        Assert.Contains("持续监控已拒绝启动", blocked.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 已经是脏的时候不再重复置脏()
    {
        await DirtyFlag.MarkDirtyAsync(_flagPath, "先脏了", CancellationToken.None);

        await using var monitor = new ChangeMonitor(
            [new FakeChangeSource([Hint(ChangeHintKind.Changed)])],
            _flagPath);

        await monitor.StartAsync(HealthyStartup(), CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = monitor.RunAsync(cts.Token);

        // 等到提示确实被消费过（计数变了）再断言。
        while (monitor.Report.HintCount == 0 && !cts.IsCancellationRequested)
        {
            await Task.Delay(20);
        }

        cts.Cancel();
        await running;

        var state = await DirtyFlag.ReadAsync(_flagPath, CancellationToken.None);

        Assert.NotNull(state);
        Assert.True(state!.Dirty);
        Assert.Equal(1, state.Generation);
        Assert.Equal(0, monitor.Report.DirtyTransitionCount);
    }

    private async Task<DirtyFlagState> WaitForDirtyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var state = await DirtyFlag.ReadAsync(_flagPath, ct);

            // Generation > 0：排除掉「文件正在被原子替换、这次没读出来」的保守回退
            // （ReadAsync 读不出来时返回 Dirty=true / Generation=0 / Reason=不可读）。
            // 那是瞬态，等下次轮询就行 —— 否则会把回退当成真正的置脏，Assert Reason 假红。
            if (state is { Dirty: true, Generation: > 0 })
            {
                return state;
            }

            await Task.Delay(20, ct);
        }

        throw new TimeoutException("等待置脏超时。");
    }

    private static ChangeHint Hint(ChangeHintKind kind) => new()
    {
        Kind = kind,
        Path = RelativePath.Root,
        Source = "fake",
        ObservedAtUtc = DateTimeOffset.UtcNow,
    };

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
        Cleanup = EmptyCleanup(),
        CleanupExecuted = true,
    };

    private static StartupSequenceReport BlockedStartup() => new()
    {
        Recovery = new RecoveryReport
        {
            JournalHealthy = true,
            TruncatedBytes = 0,
            PendingOperationCount = 1,
            ResolvedCount = 0,
            RetryableCount = 0,
            ManualRecoveryCount = 1,
            BaseAdvanced = false,
        },
        Cleanup = EmptyCleanup(),
        CleanupExecuted = false,
    };

    private static TemporaryFileCleanupReport EmptyCleanup() => new()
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
    };

    /// <summary>测试替身：按固定顺序产出若干提示，然后一直阻塞到取消。</summary>
    private sealed class FakeChangeSource : IChangeSource
    {
        private readonly IReadOnlyList<ChangeHint> _hints;

        public FakeChangeSource(IReadOnlyList<ChangeHint> hints) => _hints = hints;

        public string SourceId => "fake";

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
