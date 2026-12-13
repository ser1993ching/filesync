namespace FileSync.Engine.Scan;

/// <summary>
/// 一次扫描的续扫信息（T1.8 扫描 checkpoint 续扫）。
///
/// 语义边界（v3 低内存存储与扫描架构 §3「未完成扫描不能证明删除」）：
/// 续扫复用上一次中断扫描已经看过的子树。这些观察**不是在当前 epoch 里重新看到的**，
/// 因此扫描器必须如实报告「本轮有多少目录是复用的、有多少是重新走的」，
/// 由上层决定是否允许把复用部分当作当前观察（例如删除判定）。
///
/// 选择单独返回本记录（而不是给 <c>ScanEpoch</c>/<c>ScanResult</c> 加字段）的理由：
/// 现有 <c>ScanResult</c> 的字段语义是「本轮 epoch 的观察」，
/// 混合进跨 epoch 的统计会让「IsComplete 是否可信」变得含糊。
/// 暴露方式是 <see cref="Scanner.LastResumeInfo"/>（上一次是完整全量扫描时为 null）。
/// </summary>
public sealed record ScanResumeInfo
{
    /// <summary>本轮是否真的用了磁盘上的 checkpoint（false = 全新全量扫描）。</summary>
    public bool UsedCheckpoint { get; init; }

    /// <summary>
    /// 本轮观察是否横跨多个 epoch：复用到的已完成子树属于 **上一次** 中断的扫描，
    /// 当前 epoch 并没有重新看到它们。
    /// </summary>
    public bool ResumedAcrossEpochs { get; init; }

    /// <summary>被复用的观察所属的 epoch（没有复用时为 null）。</summary>
    public Guid? PreviousEpochId { get; init; }

    /// <summary>被复用的已完成目录数（不再重新枚举的子树）。</summary>
    public int ReusedDirectoryCount { get; init; }

    /// <summary>复用时整体跳过的已完成目录根数（前缀覆盖的顶层目录）。</summary>
    public int ReusedSubtreeCount { get; init; }

    /// <summary>本轮重新枚举的目录数（含被中断目录的整段重列）。</summary>
    public int RewalkedDirectoryCount { get; init; }

    /// <summary>续扫前从部分索引里丢弃的残留记录数。</summary>
    public int DiscardedEntryCount { get; init; }

    /// <summary>复用的条目数（已完成子树里的观察条数）。</summary>
    public long ReusedEntryCount { get; init; }

    /// <summary>本轮重新观察到的条目数。</summary>
    public long RewalkedEntryCount { get; init; }
}
