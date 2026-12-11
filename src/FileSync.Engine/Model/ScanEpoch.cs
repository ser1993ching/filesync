using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Tasks;

namespace FileSync.Engine.Model;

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

    public ObservationConfidence Confidence => IsComplete
        ? ObservationConfidence.Complete
        : ObservationConfidence.Incomplete;
}
