namespace FileSync.Storage.Recycle;

/// <summary>一次清理的结果（可审计）。</summary>
/// <remarks>
/// 留在 Storage：这是**运行时结果**，不是用户配置；
/// 用户可配的那一份（字节上限 / 保留天数 / 单轮条数）在
/// <see cref="FileSync.Abstractions.Endpoints.RecycleCleanupPolicy"/>。
/// </remarks>
public sealed record RecycleCleanupReport
{
    /// <summary>删除的条目数。</summary>
    public required int DeletedCount { get; init; }

    /// <summary>释放的字节数。</summary>
    public required long DeletedBytes { get; init; }

    /// <summary>因仍被 Operation 引用而跳过的条目数。</summary>
    public required int SkippedReferencedCount { get; init; }

    /// <summary>因未超期而跳过的条目数。</summary>
    public required int SkippedRetainedCount { get; init; }

    /// <summary>清理后回收区剩余字节数。</summary>
    public required long RemainingBytes { get; init; }

    /// <summary>清理前回收区总字节数。</summary>
    public required long TotalBytes { get; init; }

    /// <summary>被删除的条目路径（有界，最多若干条）。</summary>
    public required IReadOnlyList<string> DeletedPaths { get; init; }
}
