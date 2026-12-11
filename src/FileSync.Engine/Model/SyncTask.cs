using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Tasks;

namespace FileSync.Engine.Model;

/// <summary>
/// 同步任务：包含 A、B 两个端点及唯一 TaskId。A/B 对等端点。
/// </summary>
public sealed record SyncTask
{
    public required string TaskId { get; init; }

    public required string Name { get; init; }

    public required IFileSystemEndpoint EndpointA { get; init; }

    public required IFileSystemEndpoint EndpointB { get; init; }

    public SyncDirection Direction { get; init; } = SyncDirection.TwoWay;

    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.KeepBoth;

    /// <summary>删除是否先进入回收区（产品默认开启）。</summary>
    public bool UseRecycleBin { get; init; } = true;

    /// <summary>单次运行的传输并发上限；默认 1。</summary>
    public int MaxTransferConcurrency { get; init; } = 1;
}
