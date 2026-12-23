namespace FileSync.Abstractions.State;

/// <summary>
/// 审计报告的保留策略（份数上限 / 保留天数）。
///
/// ### 这两个阈值原来是什么
/// 审计报告（<c>&lt;任务数据目录&gt;/reports/audit-&lt;UTC&gt;.md</c>）的保留阈值
/// 写死在 <c>AuditReportWriter.RetentionOptions</c> 的默认值里（30 份 / 90 天）。
/// 用户改不了、CLI 与 UI 没有入口 —— 一份被清理策略盯着的目录，
/// 用户既不知道自己的阈值是几，也没法在磁盘吃紧时先放宽一点。
///
/// ### 为什么这个类型住在 Abstractions
/// 与 <see cref="StateDirectoryPolicy"/> / <see cref="Endpoints.RecycleCleanupPolicy"/> 同理：
/// 它同时是**用户配置**（CLI / UI / 落盘的任务定义）与**运行时策略**（清理器按它判）。
/// 两边共用一个类型，才不会出现「CLI 显示 30 份、清理器按 90 天删」这种分叉。
///
/// ### 两个阈值是「或」的关系
/// 份数超了**或**天数到了，任一满足就清（不是「同时满足」—— 那等于永不清理）。
/// </summary>
public sealed record AuditReportRetentionPolicy
{
    /// <summary>保留份数上限的默认值：30 份（含本轮刚写的那份）。</summary>
    public const int DefaultMaxReports = 30;

    /// <summary>保留天数上限的默认值：90 天。</summary>
    public const int DefaultMaxAgeDays = 90;

    /// <summary>
    /// 最多保留多少份报告（含本轮刚写的那份）。超出即按「最旧优先」清理。
    /// 至少为 1 —— 0 意味着「一份都不留」，那等于关掉这个功能，不是一种保留策略。
    /// </summary>
    public int MaxReports { get; init; } = DefaultMaxReports;

    /// <summary>
    /// 最多保留多少天。**还没到期**的报告才留，到期即清。至少为 1。
    /// </summary>
    public int MaxAgeDays { get; init; } = DefaultMaxAgeDays;

    /// <summary>
    /// 生效策略：<paramref name="configured"/> 为 null（任务里没配）就用默认值。
    ///
    /// **唯一映射点**（与 <c>StatePruneOptions.FromPolicy</c> 同一套道理）：
    /// 「status 显示什么」「清理器按什么删」都从这里取，否则两边会分叉。
    /// </summary>
    public static AuditReportRetentionPolicy Effective(AuditReportRetentionPolicy? configured)
        => configured ?? new AuditReportRetentionPolicy();
}
