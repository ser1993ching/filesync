using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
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

    /// <summary>A 侧删除落点策略；默认进回收区（可恢复）。</summary>
    public DeleteMode DeleteModeA { get; init; } = DeleteMode.Recycle;

    /// <summary>B 侧删除落点策略；默认进回收区（可恢复）。</summary>
    public DeleteMode DeleteModeB { get; init; } = DeleteMode.Recycle;

    /// <summary>
    /// A 侧回收区保留策略（字节上限 / 保留天数 / 单轮条数）。
    ///
    /// 逐侧各一份：两个端点可能落在不同的卷（本地盘 vs NAS 共享），
    /// 容量占用与清理节奏互不相干。
    /// </summary>
    public RecycleCleanupPolicy RecycleCleanupA { get; init; } = new();

    /// <summary>B 侧回收区保留策略；语义同 <see cref="RecycleCleanupA"/>。</summary>
    public RecycleCleanupPolicy RecycleCleanupB { get; init; } = new();

    /// <summary>单次运行的传输并发上限；默认 1。</summary>
    public int MaxTransferConcurrency { get; init; } = 1;

    /// <summary>
    /// 任务状态目录的瘦身策略（总量上限 / 「不在用中」年龄门槛 / 单次清理文件数上限）。
    ///
    /// 任务级（不逐侧）：状态目录是**每个任务一份**（<c>&lt;数据根&gt;/tasks/&lt;task-id&gt;</c>），
    /// 两个端点的回收区在各自的卷上，与状态目录不是一回事。
    /// </summary>
    public StateDirectoryPolicy StateDirectory { get; init; } = new();

    /// <summary>
    /// journal 自动收敛阈值（MB）；<c>null</c> = 未配置（用引擎默认 8 MB），<c>0</c> = 显式关闭。
    /// Q2 定稿（WORKLOG §151.9）：原台账的 256 MB / 未收敛数 / 按天保留 / 压缩前备份作废。
    /// </summary>
    public long? JournalCompactThresholdMb { get; init; }

    /// <summary>
    /// 审计报告保留策略（份数上限 / 保留天数）；默认 30 份 / 90 天。
    ///
    /// 任务级一份：报告落在 <c>&lt;任务数据目录&gt;/reports/</c>。
    /// 不可空的原因：这里已经是「生效值」，引擎与 Host 读同一个数，
    /// 「未配置」这件事在 <c>TaskDefinition</c> 层就已经解析完了。
    /// </summary>
    public AuditReportRetentionPolicy AuditReportRetention { get; init; } = new();

    /// <summary>
    /// 排除规则（T4.5）：这些相对路径**在判定表里不存在**。
    ///
    /// ★ 语义边界（写在这里是为了让每个读到这个字段的人都先看到）：
    /// 排除**绝不产生删除结论**，也**不改已提交的 Base**。
    /// 详见 <see cref="ExcludeRuleSet"/> 的类注释。
    /// </summary>
    public ExcludeRuleSet Excludes { get; init; } = ExcludeRuleSet.Empty;
}
