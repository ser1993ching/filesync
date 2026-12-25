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
    /// 是否因「稳态干净」跳过了清理（L0 收尾 §156）：
    /// journal 无未收敛操作、恢复没动手、清理完成标记在。
    /// 跳过的依据与代价都写在 <see cref="StartupSequence"/> 的类注释里。
    /// </summary>
    public bool CleanupSkippedBecauseClean { get; init; }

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
///
/// ### 稳态跳过（L0 收尾 §156，WORKLOG）
///
/// 全树找临时文件的成本 = 每侧再走一遍整棵树（实测占稳态轮分配的 20%，46 MB）。
/// 但「临时文件存在」的**充分条件**是可判定的：
/// 临时文件只会由执行器创建（<c>CreateNewTemporaryAsync</c>），而失败路径与提交路径
/// 都会把临时文件消费掉（提交 = 改名进正式位；失败 = 先删再记 <c>OperationFailed</c>）
/// —— 所以「磁盘上有孤儿临时文件」⟹ 「journal 里有未收敛操作，或恢复阶段刚处理过」。
///
/// 据此，三个条件**同时成立**时跳过全树清理：
/// ① journal 无未收敛操作（<c>PendingOperationCount == 0</c>）；
/// ② 恢复阶段这次没动手（<c>ResolvedCount == 0</c>）—— 恢复的提交/回滚路径可能留下
///    需要清理器接手的现场，不能凭「现在 pending 是 0」断定干净；
/// ③ 清理完成标记在（<see cref="StateLayout.TempCleanupMarkerPath"/>）——
///    标记只在一次**完整跑完**的清理后写入（截断 / 有目录读不到都不写），
///    崩在清理半路的轮次不会留下假标记。
///
/// 跳错的后果是**方向安全的**：漏删一个孤儿临时文件（下一次任一条件变化就会被清），
/// 绝不会把在用的临时文件删掉。标记拿不到路径（null）时保持旧行为：每轮都走。
/// </summary>
public sealed class StartupSequence
{
    private readonly StartupRecovery _recovery;

    private readonly TemporaryFileCleaner _cleaner;

    private readonly string? _cleanupMarkerPath;

    public StartupSequence(
        StartupRecovery? recovery = null,
        TemporaryFileCleaner? cleaner = null,
        string? cleanupMarkerPath = null)
    {
        _recovery = recovery ?? new StartupRecovery();
        _cleaner = cleaner ?? new TemporaryFileCleaner();
        _cleanupMarkerPath = cleanupMarkerPath;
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

        // 2.5 稳态跳过（§156）：三个条件同时成立才跳，缺一就老老实实全树走。
        if (_cleanupMarkerPath is not null
            && recovery.PendingOperationCount == 0
            && recovery.ResolvedCount == 0
            && File.Exists(_cleanupMarkerPath))
        {
            return new StartupSequenceReport
            {
                Recovery = recovery,
                Cleanup = EmptyCleanup(),
                CleanupExecuted = false,
                CleanupSkippedBecauseClean = true,
            };
        }

        var cleanup = await _cleaner.CleanupAsync(task, journal, ct).ConfigureAwait(false);

        // 标记只记「这次清理完整跑完了」：截断（单次上限）或有目录读不到时
        // 都可能有没看过的角落，绝不写 —— 下一轮照旧全树走（方向安全）。
        if (_cleanupMarkerPath is not null && !cleanup.Truncated && cleanup.UnreadableDirectoryCount == 0)
        {
            try
            {
                await File.WriteAllTextAsync(_cleanupMarkerPath, string.Empty, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 写不进标记 = 下一轮多走一遍全树，安全方向，不拦同步。
            }
        }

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
