using FileSync.Abstractions.State;
using FileSync.Engine.Model;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;

namespace FileSync.Engine.Cleanup;

/// <summary>
/// 启动序列的结果。
///
/// 顺序是硬约束：**恢复 → 清理 → 监控/新计划**。
/// 恢复没收敛（或 journal 损坏）时不得进入监控与新计划阶段。
/// </summary>
public sealed record StartupSequenceReport
{
    /// <summary>恢复阶段的报告。</summary>
    public required RecoveryReport Recovery { get; init; }

    /// <summary>清理阶段的报告（未执行时为空报告）。</summary>
    public required TemporaryFileCleanupReport Cleanup { get; init; }

    /// <summary>是否执行了清理。</summary>
    public required bool CleanupExecuted { get; init; }

    /// <summary>
    /// 是否可以启动监控与新计划。
    /// journal 损坏或存在人工恢复项时为 false。
    /// </summary>
    public bool CanStartMonitoring => Recovery.CanStartMonitoring;

    /// <summary>是否存在需要重新扫描的操作（恢复判定结论）。</summary>
    public bool RequiresRescan => Recovery.RequiresRescan;
}

/// <summary>
/// 启动序列编排（恢复 → 清理 → 监控/新计划）。
///
/// 顺序要求（规范 §5、§6）：
/// 1. **先恢复**：崩溃留下的未完成操作必须先收敛，否则新计划会踩到半个状态；
/// 2. **再清理**：孤儿临时文件的清理发生在恢复判定之后 —— 恢复判定引用的临时文件不得被清理；
/// 3. **最后才允许监控与新计划**：恢复未收敛（journal 损坏 / 需人工恢复）时不得启动。
///
/// 清理本身可重复执行：第二次启动没有候选文件，什么都不做。
/// </summary>
public sealed class StartupSequence
{
    private readonly StartupRecovery _recovery;

    private readonly TemporaryFileCleaner _cleaner;

    public StartupSequence(
        StartupRecovery? recovery = null,
        TemporaryFileCleaner? cleaner = null)
    {
        _recovery = recovery ?? new StartupRecovery();
        _cleaner = cleaner ?? new TemporaryFileCleaner();
    }

    /// <summary>
    /// 执行启动序列：恢复 → 清理。
    /// </summary>
    public async Task<StartupSequenceReport> RunAsync(
        SyncTask task,
        IStateStore journal,
        BaseStore? baseStore,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(journal);

        // 1. 恢复。
        var recovery = await _recovery.RecoverAsync(task, journal, baseStore, ct).ConfigureAwait(false);

        // 2. 清理：只在恢复没有停机时才做（journal 损坏时不得写任何东西）。
        if (!recovery.CanStartMonitoring)
        {
            return new StartupSequenceReport
            {
                Recovery = recovery,
                Cleanup = EmptyCleanup(),
                CleanupExecuted = false,
            };
        }

        var cleanup = await _cleaner.CleanupAsync(task, journal, ct).ConfigureAwait(false);

        return new StartupSequenceReport
        {
            Recovery = recovery,
            Cleanup = cleanup,
            CleanupExecuted = true,
        };
    }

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
}
