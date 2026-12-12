using FileSync.Abstractions.Endpoints;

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

    /// <summary>扫描器版本，写入 ScanEpoch 以便追溯。</summary>
    public string ScannerVersion { get; init; } = "1.0";
}
