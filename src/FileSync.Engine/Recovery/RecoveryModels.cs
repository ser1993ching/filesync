namespace FileSync.Engine.Recovery;

/// <summary>
/// 启动恢复判定（docs/v3-文件操作事务与崩溃恢复.md §5 的七行判定表）。
///
/// 判定必须严格按证据分支，不得猜测（docs/experiments/08-commit-and-recovery.md 结论 6）。
/// </summary>
public enum RecoveryDecision
{
    /// <summary>未判定（证据不足或操作类型不支持自动恢复）。</summary>
    Undetermined = 0,

    /// <summary>行 1：正式目标已是预期新内容 → 补记提交记录并幂等推进 Base。</summary>
    AlreadyCommitted,

    /// <summary>行 2：临时文件完整且目标仍是旧版 → 重放提交阶段（含「旧目标移入回收区」）。</summary>
    ReplayCommit,

    /// <summary>行 3：临时文件不完整且目标仍是旧版 → 删除临时文件并标记 Retryable。</summary>
    DiscardTemporaryRetryable,

    /// <summary>行 4：正式目标与预期新/旧内容都不匹配 → TargetChanged，停手并重新扫描。</summary>
    TargetChanged,

    /// <summary>行 5：旧目标已进入回收区、新目标尚未提交 → 校验回收版本后继续提交。</summary>
    ReplayCommitAfterRecycle,

    /// <summary>行 6：源端已变化且临时文件与预期不符 → 丢弃临时文件并重新扫描。</summary>
    DiscardTemporaryRescan,

    /// <summary>行 7：证据不足（或 journal 损坏）→ RecoveryRequired，禁止猜测。</summary>
    RecoveryRequired,

    /// <summary>
    /// 行 5 的退化分支：旧版本已在回收区、新版本不可用 → 回滚旧版本，不得留下空目标。
    /// </summary>
    RestoreFromRecycle,

    /// <summary>停止自动恢复并重新扫描（不改文件系统）。</summary>
    Rescan,

    /// <summary>目录创建已落地（或已幂等补齐）。</summary>
    DirectoryCreated,

    /// <summary>目录回收已完成：源空目录已非递归删除。</summary>
    DirectoryRecycled,

    /// <summary>文件删除已完成：旧版本在回收区，正式路径已消失。</summary>
    FileDeleted,

    /// <summary>无事可做（操作尚未开始，或已由别处完成）。</summary>
    NothingToDo,
}

/// <summary>恢复器配置。</summary>
public sealed record RecoveryOptions
{
    /// <summary>是否允许恢复阶段推进 Base（默认允许）。</summary>
    public bool AllowBaseAdvance { get; init; } = true;

    /// <summary>
    /// 单次恢复最多处理多少个未完成操作。
    /// 超过时停止处理并报告（内存不得随未完成操作数无界增长）。
    /// </summary>
    public int MaxPendingOperations { get; init; } = 4096;

    /// <summary>
    /// 是否允许恢复阶段删除临时文件（行 3 / 行 6）。
    /// 关闭时只报告不删除（保留现场供人工判断）。
    /// </summary>
    public bool AllowTemporaryDeletion { get; init; } = true;
}

/// <summary>单个操作的恢复结果。</summary>
public sealed record RecoveryOutcome
{
    /// <summary>操作编号（与 journal、回收区路径一致）。</summary>
    public required string OperationId { get; init; }

    /// <summary>任务编号。</summary>
    public required string TaskId { get; init; }

    /// <summary>相对路径。</summary>
    public required string Path { get; init; }

    /// <summary>目标端（a / b）。</summary>
    public required string Side { get; init; }

    /// <summary>动作类型（Copy / DeleteToRecycle / CreateDirectory / DeleteDirectory …）。</summary>
    public required string Action { get; init; }

    /// <summary>判定结果。</summary>
    public required RecoveryDecision Decision { get; init; }

    /// <summary>该操作是否已收敛（不需要再次自动恢复）。</summary>
    public required bool Resolved { get; init; }

    /// <summary>是否可重试（需要重新执行该操作）。</summary>
    public required bool Retryable { get; init; }

    /// <summary>是否需要重新扫描（计划已失效，必须重扫后再生成计划）。</summary>
    public required bool RequiresRescan { get; init; }

    /// <summary>是否必须人工恢复（恢复器禁止猜测，不得自动写入）。</summary>
    public required bool RequiresManualRecovery { get; init; }

    /// <summary>本次恢复是否推进了 Base。</summary>
    public bool BaseAdvanced { get; init; }

    /// <summary>说明文本。</summary>
    public string? Message { get; init; }
}

/// <summary>一次启动恢复的汇总结果。</summary>
public sealed record RecoveryReport
{
    /// <summary>journal 是否健康（尾部半写已按截断规则处理）。</summary>
    public required bool JournalHealthy { get; init; }

    /// <summary>journal 尾部被截断的字节数（半写记录）。</summary>
    public required long TruncatedBytes { get; init; }

    /// <summary>中间损坏位置；非空表示已停机（不得继续写入）。</summary>
    public long? CorruptAtOffset { get; init; }

    /// <summary>中间损坏原因。</summary>
    public string? CorruptReason { get; init; }

    /// <summary>未完成操作总数（判定前）。</summary>
    public required int PendingOperationCount { get; init; }

    /// <summary>已收敛的操作数。</summary>
    public required int ResolvedCount { get; init; }

    /// <summary>可重试（需要重新执行 / 重扫）的操作数。</summary>
    public required int RetryableCount { get; init; }

    /// <summary>需要人工恢复的操作数。</summary>
    public required int ManualRecoveryCount { get; init; }

    /// <summary>是否推进了 Base。</summary>
    public required bool BaseAdvanced { get; init; }

    /// <summary>逐个操作的恢复结果。</summary>
    public IReadOnlyList<RecoveryOutcome> Outcomes { get; init; } = [];

    /// <summary>诊断信息（损坏位置、截断字节数等）。</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>
    /// 是否可以进入监控与新计划阶段。
    /// journal 中间损坏或存在人工恢复项时为 false —— 恢复阶段必须先于监控与新计划启动。
    /// </summary>
    public bool CanStartMonitoring => JournalHealthy && ManualRecoveryCount == 0;

    /// <summary>是否存在需要重新扫描的操作。</summary>
    public bool RequiresRescan => Outcomes.Any(outcome => outcome.RequiresRescan);
}
