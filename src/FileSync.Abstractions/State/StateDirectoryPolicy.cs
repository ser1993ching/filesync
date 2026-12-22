namespace FileSync.Abstractions.State;

/// <summary>
/// 任务状态目录的瘦身策略（总量上限 / 「不在用中」年龄门槛 / 单次清理文件数上限）。
///
/// ### 这三个阀原来是什么
/// §107 把状态目录瘦身（过期索引清理 + 超限按最旧清）落了地，但三个阀写死在
/// <c>StatePruneOptions</c> 的默认值里（4 GB / 10 分钟 / 200 个文件）。
/// 用户改不了、CLI 与 UI 没有入口、<c>status --json</c> 也看不到状态目录的**总量**与上限
/// —— 换句话说「占满了」这件事只有引擎知道，用户看不到。
///
/// ### 为什么这个类型住在 Abstractions
/// 与 <see cref="Endpoints.RecycleCleanupPolicy"/> 同理：它同时是**用户配置**
/// （UI / CLI / 落盘的任务定义）与**运行时策略**（引擎执行瘦身）。
/// 两边共用一个类型，才不会出现「UI 显示 8 GB、引擎按 4 GB 砍」这种分叉。
///
/// ### 三条安全纪律（**不随配置放宽**）
/// <list type="number">
/// <item>只删**自己生成的**命名（<c>scans/&lt;侧&gt;/scan-&lt;32hex&gt;.idx</c>、
/// <c>plans/plan-&lt;32hex&gt;.plan</c>、<c>scans/spill/**/run-*.tmp</c>）；</item>
/// <item>只删**不在用中**的（仍被 checkpoint 引用的片段索引受保护）；</item>
/// <item>删了**写审计**（journal 记一条 <c>StateArtifactPruned</c>）。</item>
/// </list>
/// 配多大都不改变这三条 —— 配置只决定「删多少」，不决定「删什么」。
/// </summary>
public sealed record StateDirectoryPolicy
{
    /// <summary>状态目录总量上限的默认值：4 GB。</summary>
    public const long DefaultMaxTotalBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>「不在用中」年龄门槛的默认值：10 分钟。</summary>
    public const int DefaultMinimumAgeMinutes = 10;

    /// <summary>单次清理文件数上限的默认值：200。</summary>
    public const int DefaultMaxFilesPerPass = 200;

    /// <summary>
    /// 状态目录总量上限（字节）；超过时按最旧优先清理。0 表示不限。
    /// </summary>
    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;

    /// <summary>
    /// 「不在用中」的年龄门槛（分钟）：文件最后一次写入距今不足该时长时**不算在用外**，本轮跳过。
    /// 0 表示不按年龄跳过（只要不在用中就可以删）。
    /// </summary>
    public int MinimumAgeMinutes { get; init; } = DefaultMinimumAgeMinutes;

    /// <summary>单次清理最多删除的文件数（限制单轮的工作量与风险）。</summary>
    public int MaxFilesPerPass { get; init; } = DefaultMaxFilesPerPass;
}
