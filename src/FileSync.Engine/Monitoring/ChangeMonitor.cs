using FileSync.Abstractions.Changes;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Sync;

namespace FileSync.Engine.Monitoring;

/// <summary>
/// 监控层的可观测计数（报告用）。
/// </summary>
public sealed record ChangeMonitorReport
{
    /// <summary>收到的提示总数。</summary>
    public required long HintCount { get; init; }

    /// <summary>其中「必须对账」的提示数（溢出 / 来源丢失）。</summary>
    public required long ReconcileHintCount { get; init; }

    /// <summary>置脏次数（合并后的实际写入次数）。</summary>
    public required long DirtyTransitionCount { get; init; }

    /// <summary>最近一次置脏的原因。</summary>
    public string? LastDirtyReason { get; init; }
}

/// <summary>
/// 持续监控的编排层（阶段 3 T3.4）。
///
/// 它做三件事，一件不多：
/// <list type="number">
/// <item><b>把变化提示变成「下一轮必须全量对账」的标记</b>（<see cref="DirtyFlag"/>）；</item>
/// <item><b>保证监控启动不早于恢复完成</b>（恢复没收敛就不许开监视）；</item>
/// <item><b>把提示与溢出如实计数</b>（可观测，不静默）。</item>
/// </list>
///
/// 它**不做**的事同样重要：
/// <list type="bullet">
/// <item>不产生任何删除结论 —— 「某文件没了」只能由完整扫描得出（docs/监控设计.md 第 4/5 条）；</item>
/// <item>不直接改基线、不直接写文件 —— 它只写一个标记文件；</item>
/// <item>不决定「多久跑一轮」 —— 那是调度层（Host/服务层）的事。</item>
/// </list>
/// </summary>
public sealed class ChangeMonitor : IAsyncDisposable
{
    private readonly IReadOnlyList<IChangeSource> _sources;

    private readonly string _dirtyFlagPath;

    private long _hintCount;

    private long _reconcileHintCount;

    private long _dirtyTransitions;

    private string? _lastDirtyReason;

    private bool _started;

    private bool _disposed;

    /// <summary>建监控。</summary>
    /// <param name="sources">变化源（FSW / USN / SMB CN 都实现 <see cref="IChangeSource"/>）。</param>
    /// <param name="dirtyFlagPath">置脏标记文件路径（<see cref="DirtyFlag"/>）。</param>
    public ChangeMonitor(IReadOnlyList<IChangeSource> sources, string dirtyFlagPath)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentException.ThrowIfNullOrEmpty(dirtyFlagPath);

        _sources = sources;
        _dirtyFlagPath = dirtyFlagPath;
    }

    /// <summary>置脏标记文件路径。</summary>
    public string DirtyFlagPath => _dirtyFlagPath;

    /// <summary>可观测计数。</summary>
    public ChangeMonitorReport Report => new()
    {
        HintCount = Interlocked.Read(ref _hintCount),
        ReconcileHintCount = Interlocked.Read(ref _reconcileHintCount),
        DirtyTransitionCount = Interlocked.Read(ref _dirtyTransitions),
        LastDirtyReason = _lastDirtyReason,
    };

    /// <summary>
    /// 启动监视。
    ///
    /// **恢复未收敛时拒绝启动**（规范硬约束：监控启动永不早于 Recovery 完成）：
    /// journal 损坏或存在需人工恢复的操作时，上半状态是未知的，
    /// 此时开监视只会把「半个状态」当成事实（监控层不产生删除结论，但会置脏，
    /// 置脏又会让下一轮强制全量 —— 在未收敛的状态上做全量是危险的）。
    /// </summary>
    /// <exception cref="RecoveryBlockedException">恢复未收敛。</exception>
    public async Task StartAsync(StartupSequenceReport startup, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(startup);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!startup.CanStartMonitoring)
        {
            throw new RecoveryBlockedException(
                "启动恢复未收敛（journal 损坏或存在需人工恢复的操作），持续监控已拒绝启动。",
                startup.Recovery);
        }

        foreach (var source in _sources)
        {
            await source.StartAsync(ct).ConfigureAwait(false);
        }

        _started = true;
    }

    /// <summary>
    /// 消费变化提示，直到取消。
    ///
    /// 每条提示都会置脏（合并写入）；「必须对账」的提示（溢出 / 来源丢失）另计，
    /// 因为它们是「我们可能漏了」的证据，诊断时要能一眼看见。
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var consumers = new List<Task>(_sources.Count);

        foreach (var source in _sources)
        {
            consumers.Add(ConsumeAsync(source, ct));
        }

        await Task.WhenAll(consumers).ConfigureAwait(false);
    }

    /// <summary>停止监视（幂等）。</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        foreach (var source in _sources)
        {
            try
            {
                await source.StopAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // 停监视失败不影响主流程结论（它只是不再产生提示而已）。
            }
        }
    }

    private async Task ConsumeAsync(IChangeSource source, CancellationToken ct)
    {
        try
        {
            await foreach (var hint in source.WatchAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _hintCount);

                if (hint.RequiresReconcile)
                {
                    Interlocked.Increment(ref _reconcileHintCount);
                }

                await MarkDirtyAsync(source, hint, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 取消是调用方的事：原样退出。
        }
    }

    private async Task MarkDirtyAsync(IChangeSource source, ChangeHint hint, CancellationToken ct)
    {
        var reason = hint.RequiresReconcile
            ? $"变化源「{source.SourceId}」报告事件丢失或溢出（{hint.Kind}）"
            : $"变化提示：{hint.Kind} {hint.Path}（来源 {source.SourceId}）";

        var before = await DirtyFlag.ReadAsync(_dirtyFlagPath, ct).ConfigureAwait(false);

        var after = await DirtyFlag.MarkDirtyAsync(_dirtyFlagPath, reason, ct).ConfigureAwait(false);

        if (after.Dirty && (before is null or { Dirty: false }))
        {
            // 真的发生了一次「干净 → 脏」的转变（合并写入生效了）。
            Interlocked.Increment(ref _dirtyTransitions);
            _lastDirtyReason = reason;
        }
    }

    /// <summary>释放资源（停止监视）。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_started)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var source in _sources)
        {
            if (source is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
