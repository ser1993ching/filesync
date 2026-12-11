using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Changes;

/// <summary>变化提示类型。事件不是事实，只产生 Dirty 提示。</summary>
public enum ChangeHintKind
{
    Unknown = 0,
    Created,
    Changed,
    Deleted,
    Renamed,
    Overflow,
    SourceLost,
}

/// <summary>变化提示。Overflow / SourceLost 必须触发对账。</summary>
public sealed record ChangeHint
{
    public required ChangeHintKind Kind { get; init; }

    public RelativePath Path { get; init; } = RelativePath.Root;

    public DateTimeOffset ObservedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>提示来源（FSW、USN、SMB CN 等）。</summary>
    public string Source { get; init; } = "Unknown";

    /// <summary>是否需要触发完整对账。</summary>
    public bool RequiresReconcile => Kind is ChangeHintKind.Overflow or ChangeHintKind.SourceLost;
}

/// <summary>变化源契约。FSW / USN / SMB Change Notification 都通过本接口进入引擎。</summary>
public interface IChangeSource
{
    /// <summary>变化源标识。</summary>
    string SourceId { get; }

    /// <summary>是否可信（可信度不足时引擎必须走完整对账）。</summary>
    bool IsReliable { get; }

    ValueTask StartAsync(CancellationToken ct);

    ValueTask StopAsync(CancellationToken ct);

    /// <summary>流式产出变化提示；有界队列，溢出时产出 Overflow 提示。</summary>
    IAsyncEnumerable<ChangeHint> WatchAsync(CancellationToken ct);
}
