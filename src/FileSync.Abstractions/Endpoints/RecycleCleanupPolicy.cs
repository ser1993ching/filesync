namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 回收区保留策略（字节上限 + 保留天数 + 单轮清理条数）。
///
/// 两条阈值是「或」关系：超期条目到期即删；总量超上限时按最旧优先继续删。
/// 无论哪条阈值触发，**都不得删除仍被 Operation 引用的条目**。
///
/// ### 默认值（2026-12-19 起）
/// <list type="bullet">
/// <item>字节上限 **2 GB**（原 10 GB）—— 回收区放在同步 root 内，
/// 它占的是**用户自己的文件夹**，上限必须比「后台目录」更保守；</item>
/// <item>保留 **120 天**（原 30 天）—— 旧版本是「误删可回退」的最后一道保险，
/// 保留太短等于没有；</item>
/// <item>单轮最多删 **1000 条**（不变）—— 限制单次运行的工作量与风险。</item>
/// </list>
///
/// ### 为什么这个类型住在 Abstractions
/// 它同时是**用户配置**（UI / CLI / 落盘的任务定义）与**运行时策略**（引擎执行清理）：
/// 两边共用同一个类型，才不会出现「UI 显示的是一套、引擎执行的是另一套」。
/// </summary>
public sealed record RecycleCleanupPolicy
{
    /// <summary>是否启用清理。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>回收区字节上限；超过时按最旧优先清理。0 表示不限。</summary>
    public long MaxBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>保留天数；超过该天数的条目可被清理。0 表示不按时间清理。</summary>
    public int RetentionDays { get; init; } = 120;

    /// <summary>单次清理最多删除的条目数（限制单次运行的工作量与风险）。</summary>
    public int MaxEntriesPerRun { get; init; } = 1000;
}
