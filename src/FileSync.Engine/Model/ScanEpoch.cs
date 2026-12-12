using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Tasks;

namespace FileSync.Engine.Model;

/// <summary>扫描遍历方式。</summary>
public enum ScanTraversalMode
{
    /// <summary>完整遍历子树（本机 USN 读取在阶段 0 全部失败，第一版一律完整遍历）。</summary>
    FullTraversal = 0,

    /// <summary>基于可信变化序列的增量扫描（尚未实现）。</summary>
    IncrementalUsn,
}

/// <summary>
/// 一次扫描的唯一编号及完成状态。只有 Complete 的扫描才允许生成基于缺失的删除候选。
/// </summary>
public sealed record ScanEpoch
{
    public required Guid Id { get; init; }

    public required string EndpointId { get; init; }

    public required DateTimeOffset StartedAtUtc { get; init; }

    public DateTimeOffset? CompletedAtUtc { get; init; }

    public ObservationConfidence Confidence { get; init; } = ObservationConfidence.Unknown;

    /// <summary>扫描器版本，写入 ScanResult 以便追溯。</summary>
    public required string ScannerVersion { get; init; }

    public bool IsComplete => Confidence == ObservationConfidence.Complete;
}

/// <summary>
/// 单端点扫描结果（v3 同步引擎 §3.1）。目录级失败列表有界记录，超限写汇总并标记不完整。
/// </summary>
public sealed record ScanResult
{
    public required ScanEpoch Epoch { get; init; }

    public required string EndpointId { get; init; }

    /// <summary>本轮根目录身份；变化时不得复用旧的可信变化序列。</summary>
    public required string RootIdentity { get; init; }

    /// <summary>扫描期间的端点能力快照。</summary>
    public required EndpointCapabilities Capabilities { get; init; }

    public required bool IsComplete { get; init; }

    public bool HasAccessErrors { get; init; }

    public bool HasPermissionErrors { get; init; }

    public bool HasSkippedPaths { get; init; }

    /// <summary>目录级失败清单（有界）。</summary>
    public IReadOnlyList<string> FailedDirectories { get; init; } = [];

    /// <summary>失败条目总数，可能大于 <see cref="FailedDirectories"/> 长度。</summary>
    public int FailedDirectoryCount { get; init; }

    /// <summary>观察到的条目总数（文件 + 目录）。</summary>
    public long ObservedEntryCount { get; init; }

    /// <summary>观察到的文件数。</summary>
    public long ObservedFileCount { get; init; }

    /// <summary>观察到的目录数。</summary>
    public long ObservedDirectoryCount { get; init; }

    /// <summary>观察到的文件总字节数。</summary>
    public long ObservedTotalBytes { get; init; }

    /// <summary>被识别并过滤掉的临时文件数量。</summary>
    public long TemporaryFileCount { get; init; }

    /// <summary>已落盘的有序扫描索引路径。</summary>
    public string? IndexPath { get; init; }

    /// <summary>发生名称冲突的目录（有界）。该子树停止自动写入。</summary>
    public IReadOnlyList<string> ConflictedPaths { get; init; } = [];

    /// <summary>
    /// 被跳过的路径（有界）：联接/符号链接等未跟随的条目。
    /// 这些路径下的内容本轮未被观察，缺失不得视为删除。
    /// </summary>
    public IReadOnlyList<string> SkippedPaths { get; init; } = [];

    /// <summary>被跳过的路径总数，可能大于 <see cref="SkippedPaths"/> 长度。</summary>
    public int SkippedPathCount { get; init; }

    /// <summary>遍历方式。</summary>
    public ScanTraversalMode TraversalMode { get; init; } = ScanTraversalMode.FullTraversal;

    /// <summary>扫描耗时。</summary>
    public TimeSpan Duration { get; init; }

    public ObservationConfidence Confidence => IsComplete
        ? ObservationConfidence.Complete
        : ObservationConfidence.Incomplete;
}
