using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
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

    /// <summary>单次运行的传输并发上限；默认 1。</summary>
    public int MaxTransferConcurrency { get; init; } = 1;

    /// <summary>
    /// 排除规则（T4.5）：这些相对路径**在判定表里不存在**。
    ///
    /// ★ 语义边界（写在这里是为了让每个读到这个字段的人都先看到）：
    /// 排除**绝不产生删除结论**，也**不改已提交的 Base**。
    /// 详见 <see cref="ExcludeRuleSet"/> 的类注释。
    /// </summary>
    public ExcludeRuleSet Excludes { get; init; } = ExcludeRuleSet.Empty;
}
