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

    /// <summary>
    /// 源端预期的最后修改时间（扫描那一刻的值）。
    ///
    /// ### 它是干什么的
    ///
    /// 搬移（<see cref="SyncAction.Move"/>）在**目标端**改名，源端只读不动。
    /// 源端的复核因此只做**元数据级**（长度 + 修改时间 + 文件身份）：
    /// 源端变了最坏的结果是「这一轮搬了旧内容，下一轮重新同步一次」，
    /// 不会丢数据（详见 <c>Executor.ExecuteMoveAsync</c> 的注释）。
    ///
    /// 目标端那一侧仍然做**内容级**复核（完整摘要）—— 那一侧是我们要动的。
    /// </summary>
    public DateTimeOffset? ExpectedSourceLastWriteTimeUtc { get; init; }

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

    /// <summary>
    /// 这条删除是「改名清理」（对端那份旧副本），不是用户配置的 <see cref="DeleteMode.Permanent"/>。
    ///
    /// ### 为什么必须单独一个标记
    ///
    /// 两者**都**落到 <see cref="SyncAction.DeletePermanent"/>，从动作上看不出来：
    /// - 用户配置的永久删除 = 「用户明确要求不可恢复地删掉」；
    /// - 改名清理 = 「同一份文件换了个位置留下的旧名字」。
    ///
    /// 但只有后者才可能参与「改名就地搬移」（旧路径不删，而是改名到新路径）。
    /// 两者混在一起时，**用户主动删的文件会被当成改名而搬走** —— 那是事故。
    /// 所以必须能分辨。
    /// </summary>
    public bool RenameCleanup { get; init; }

    /// <summary>
    /// 改名搬移的**来源**（目标端上的旧路径）。
    ///
    /// ### 它在计划里只是一个「线索」
    ///
    /// 写在 <see cref="SyncAction.Copy"/> 项上，**不改变动作**；
    /// 真正生效发生在**计划改写阶段**（<c>RenameMoveRewriter</c>：把这一对合成一个
    /// <see cref="SyncAction.Move"/>，并把旧路径那条删除项丢掉）。
    ///
    /// ### 为什么不能直接生成 Move 项
    ///
    /// 判定流有强顺序约束（必须按路径前序序到达），而一对改名的「旧路径」与「新路径」
    /// 哪个在前**不确定**（<c>new.txt</c> &lt; <c>old.txt</c>，但 <c>a.txt</c> &lt; <c>z.txt</c> 反过来）。
    /// 在流里就地合成会破坏顺序；计划文件已经在磁盘上、已经排好序，读两遍就能改写而不乱序。
    /// </summary>
    public RelativePath? MoveSourcePath { get; init; }

    /// <summary>
    /// <see cref="MoveSourcePath"/> 是个目录（阶段 2：目录整棵搬）。
    ///
    /// ### 它只在 <see cref="SyncAction.Move"/> 上有意义
    ///
    /// 为真表示「目标端那次改名是把一整棵目录改过去」，执行层于是走
    /// <c>IFileSystemEndpoint.MoveDirectoryAsync</c>（一次系统调用）而不是
    /// <c>MoveAsync</c>（文件移动，给目录会失败）。
    ///
    /// ### 谁来保证它是安全的
    ///
    /// 计划改写层（<c>RenameMoveRewriter</c>）只有在**整棵子树的每个成员都对得上**时
    /// 才置这个标记；执行层走 <c>Executor.ExecuteDirectoryMoveAsync</c>，只做根级复核
    /// （源端新根是目录、目标端旧根是目录、目标端新根不存在、搬后新在旧不在），
    /// 不枚举成员（枚举 10 万条会抵消阶段 2 的收益）。
    /// </summary>
    public bool MoveSourceIsDirectory { get; init; }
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
