using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Changes;

/// <summary>
/// 变化提示类型。事件不是事实，只产生 Dirty 提示。
///
/// 丢提示的两种情况**必须分开报**，因为处置不同：
/// <list type="bullet">
/// <item><see cref="Overflow"/>：<b>丢了一部分</b>提示，源还活着。置「需要对账」后再继续听；</item>
/// <item><see cref="SourceLost"/>：<b>整条源失效</b>（监视被撤销、连接断开、缓冲区永久失效）。
/// 此刻起不能再指望这个源，必须立刻全量对账，并在重新 Start 成功之前按「无源」处理。</item>
/// </list>
/// 把后者报成前者会造成一种难查的错觉：「我们还在监听，只是偶尔丢一点」。
/// </summary>
public enum ChangeHintKind
{
    Unknown = 0,
    Created,
    Changed,
    Deleted,
    Renamed,

    /// <summary>丢了一部分提示，源仍然可用。</summary>
    Overflow,

    /// <summary>整条源失效（不只是丢了一部分），须立刻全量对账。</summary>
    SourceLost,
}

/// <summary>变化提示。Overflow / SourceLost 都必须触发对账（<see cref="RequiresReconcile"/>）。</summary>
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
