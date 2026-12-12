using FileSync.Abstractions.Endpoints;

namespace FileSync.Storage.Recycle;

/// <summary>
/// 回收区保留策略（`docs/任务计划.md` T1.5 第 5 条：字节上限 + 保留天数双阈值）。
///
/// 两条阈值是「或」关系：超期条目到期即删；总量超上限时按最旧优先继续删。
/// 无论哪条阈值触发，**都不得删除仍被 Operation 引用的条目**。
/// </summary>
public sealed record RecycleCleanupPolicy
{
    /// <summary>是否启用清理。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>回收区字节上限；超过时按最旧优先清理。0 表示不限。</summary>
    public long MaxBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    /// <summary>保留天数；超过该天数的条目可被清理。0 表示不按时间清理。</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary>单次清理最多删除的条目数（限制单次运行的工作量与风险）。</summary>
    public int MaxEntriesPerRun { get; init; } = 1000;
}

/// <summary>一次清理的结果（可审计）。</summary>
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
