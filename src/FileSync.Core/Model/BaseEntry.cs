using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Core.Model;

/// <summary>
/// 基线条目。Base 是最近一次已确认同步结果的共同基线，不是 A 或 B 的副本。
/// 墓碑用于区分"已确认删除"与"暂时不可见"。
/// </summary>
public sealed record BaseEntry
{
    public required RelativePath Path { get; init; }

    public required EntryKind Kind { get; init; }

    /// <summary>已确认删除的基线记录。</summary>
    public bool IsTombstone { get; init; }

    public bool Exists => !IsTombstone;

    public ContentFingerprint? Fingerprint { get; init; }

    public long Length { get; init; }

    public DateTimeOffset LastWriteTimeUtc { get; init; } = DateTimeOffset.MinValue;

    /// <summary>最近一次成功提交该路径的 OperationId。</summary>
    public string? LastOperationId { get; init; }

    public DateTimeOffset? LastConfirmedAtUtc { get; init; }
}
