using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Core.Model;

namespace FileSync.Engine.Model;

/// <summary>计划项动作类型。</summary>
public enum SyncAction
{
    Unknown = 0,
    Copy,
    Move,
    DeleteToRecycle,
    DeletePermanent,
    KeepBoth,
    Skip,

    /// <summary>内容相同，只更新 Base（不复制）。</summary>
    AdoptBase,

    /// <summary>两端均已删除：确认墓碑后清理 Base 记录。</summary>
    RemoveBase,

    /// <summary>在目标端创建目录；目录不携带文件内容指纹。</summary>
    CreateDirectory,

    /// <summary>
    /// 删除目标端目录。语义是「仅空目录移入回收区」，绝不递归删除。
    /// 执行阶段在 T1.5 的仅空目录回收能力就绪前一律拒绝执行（见 Executors）。
    /// </summary>
    DeleteDirectory,

    /// <summary>
    /// 清理目录基线记录（写目录墓碑），不触碰文件系统。
    /// 用于两侧都已确认目录不存在的情况。
    /// </summary>
    RemoveDirectoryBase,

    /// <summary>
    /// 直接删除目标端空目录（<see cref="DeleteMode.Permanent"/> 侧）。
    /// 与 <see cref="DeleteDirectory"/> 的唯一区别是不留回收占位，
    /// 因此**先落审计记录再删**，且空目录校验（非空拒绝、不递归）完全一致。
    /// </summary>
    DeleteDirectoryPermanent,
}

/// <summary>计划项方向。</summary>
public enum PlanDirection
{
    None = 0,
    ToB,
    ToA,
}

/// <summary>
/// 计划项。执行前必须重新验证源和目标条件；文件已变化则标记 StalePlan 并重新扫描。
/// </summary>
public sealed record SyncPlanItem
{
    public required string OperationId { get; init; }

    public required string TaskId { get; init; }

    public required Guid ScanEpochId { get; init; }

    public required SyncAction Action { get; init; }

    public required PlanDirection Direction { get; init; }

    public required RelativePath RelativePath { get; init; }

    /// <summary>源端预期身份与摘要。</summary>
    public ContentFingerprint? ExpectedSourceFingerprint { get; init; }

    public string? ExpectedSourceFileId { get; init; }

    public long ExpectedLength { get; init; }

    /// <summary>目标端预期状态（不存在，或预期旧版本指纹）。</summary>
    public ContentFingerprint? ExpectedTargetFingerprint { get; init; }

    public string? ExpectedTargetFileId { get; init; }

    public bool TargetExpectedToExist { get; init; }

    /// <summary>回收位置（回收区命名空间）；删除类动作必填。</summary>
    public RecyclePath? RecyclePath { get; init; }

    /// <summary>
    /// 备用目标路径。KeepBoth 冲突副本写入这里；
    /// 为空表示写入正式路径 <see cref="RelativePath"/>。
    /// </summary>
    public RelativePath? AlternateTargetPath { get; init; }

    /// <summary>重试分类。</summary>
    public RetryClass RetryClass { get; init; } = RetryClass.None;
}

/// <summary>重试分类。</summary>
public enum RetryClass
{
    None = 0,
    Transient,
    Permanent,
    RequiresRescan,
}

/// <summary>
/// 可持久化、可复核的同步计划。计划分批生成、分批执行。
/// </summary>
public sealed record SyncPlan
{
    public required string PlanId { get; init; }

    public required string TaskId { get; init; }

    public required Guid ScanEpochId { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>计划总项数。</summary>
    public required int TotalItemCount { get; init; }
}
