using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Engine.Scan;

/// <summary>
/// 扫描器配置。
///
/// 内存有界是硬约束（v3 低内存存储与扫描架构 §1、§6）：
/// 任何随文件数量增长的内存结构都必须有明确上限。
/// </summary>
public sealed record ScanOptions
{
    /// <summary>扫描索引目录（扫描结果落盘处）。</summary>
    public required string IndexDirectory { get; init; }

    /// <summary>外部排序临时段目录（用完即清）。</summary>
    public required string SpillDirectory { get; init; }

    /// <summary>
    /// 名称比较规则。必须与任务级规则一致：任务把两侧端点的规则合成一个
    /// （任一端区分大小写 → 用区分大小写；否则用不区分大小写），
    /// 这样两侧的扫描索引才能直接 merge-walk。
    /// </summary>
    public StringComparison NameComparison { get; init; } = StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// 单目录在内存里最多保留多少条目。超过就写临时排序段并归并
    /// （v3 低内存存储与扫描架构 §3「单目录项目数超过内存阈值时，写入临时排序段并归并」）。
    /// </summary>
    public int MaxEntriesInMemory { get; init; } = 1024;

    /// <summary>归并时最多同时打开多少个排序段（超过则多轮归并）。</summary>
    public int MaxOpenRuns { get; init; } = 16;

    /// <summary>索引写入批次大小（小批次落盘，内存占用有界）。</summary>
    public int BatchSize { get; init; } = 256;

    /// <summary>是否在扫描时计算完整内容摘要。</summary>
    public bool ComputeDigests { get; init; }

    /// <summary>
    /// 任务的排除规则（T4.5）。
    ///
    /// 扫描层生效：命中的路径**不算摘要**，被目录前缀规则覆盖的目录**不再枚举子树**。
    /// 被排除的路径仍会写进索引（带排除标记）——
    /// 否则判定层会以为「它不存在了」，而「不存在」会变成删除结论。
    ///
    /// 空规则集（默认）= 行为与以前完全一致。
    /// </summary>
    public ExcludeRuleSet Excludes { get; init; } = ExcludeRuleSet.Empty;

    /// <summary>
    /// 扫描器版本，写入 ScanEpoch 以便追溯。
    ///
    /// 1.1：回收区目录（<c>.filesync-trash</c>）的排除从「只在 root 层」扩到「任意层级」
    /// —— 回收区目录现在就在同步 root 里（默认落点），不扩就会把旧版本当用户文件同步出去。
    /// 版本变了 → 旧 checkpoint 一律作废（整轮重扫），不会拿旧观察续扫。
    /// </summary>
    public string ScannerVersion { get; init; } = "1.1";

    /// <summary>
    /// 是否启用扫描 checkpoint 续扫（T1.8）。默认开启。
    ///
    /// 关闭后每轮都是完整全量扫描，也不会读写任何 checkpoint 文件。
    /// 注意：无论开关如何，扫描中断都**不能**证明删除（v3 低内存存储与扫描架构 §3），
    /// 这个开关只影响「能不能复用上次已看过的子树」。
    /// </summary>
    public bool ResumeEnabled { get; init; } = true;

    /// <summary>
    /// 每完成多少个目录做一次持久化 checkpoint（索引 Flush(flushToDisk) + checkpoint 原子写入）。
    /// 默认 64；必须 ≥ 1。
    ///
    /// 这个值决定「崩溃后最多丢掉多少个目录的观察」：越小越安全，代价是更多刷盘。
    /// </summary>
    public int CheckpointEveryDirectories { get; init; } = 64;

    /// <summary>
    /// checkpoint 里保存的「已完成目录前缀」容量上限（有界）。
    /// checkpoint 不得随文件数增长（v3 低内存存储与扫描架构 §1），
    /// 因此只保留连续覆盖的最长一段前缀；超过上限之后的目录不参与「整棵子树跳过」。
    /// </summary>
    public int MaxCompletedDirectoriesInCheckpoint { get; init; } = 1024;
}
