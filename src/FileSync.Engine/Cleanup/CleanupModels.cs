using FileSync.Abstractions.Leases;

namespace FileSync.Engine.Cleanup;

/// <summary>临时文件的处置结论。</summary>
public enum TemporaryFileDisposition
{
    /// <summary>已证明是孤儿 → 删除。</summary>
    Deleted = 0,

    /// <summary>归属存疑 → 移入隔离区（绝不直接删除）。</summary>
    Quarantined,

    /// <summary>仍在使用或属于证据 → 保留并报告。</summary>
    Kept,

    /// <summary>不是本工具的临时文件 → 完全不动。</summary>
    Skipped,
}

/// <summary>处置原因（报告里按原因分类统计）。</summary>
public enum CleanupReason
{
    /// <summary>无特别原因（正常删除）。</summary>
    None = 0,

    /// <summary>文件名不符合临时文件命名约定（可能是用户文件，完全不动）。</summary>
    NotTemporaryName,

    /// <summary>journal 里找不到对应操作 → 无法确认归属。</summary>
    UnknownOperation,

    /// <summary>对应操作仍在进行（恢复判定中引用的临时文件不得被清理）。</summary>
    LiveOperation,

    /// <summary>对应操作待人工恢复，临时文件是证据，不得动。</summary>
    ManualRecoveryPending,

    /// <summary>任务租约仍有效（可能有别的实例在工作）。</summary>
    TaskLeaseActive,

    /// <summary>文件仍被句柄占用。</summary>
    FileInUse,

    /// <summary>无法判断文件是否被占用。</summary>
    UsageUnknown,

    /// <summary>删除失败。</summary>
    DeleteFailed,

    /// <summary>本次配置不允许删除（只保留与报告）。</summary>
    DeleteDisabled,

    /// <summary>本次配置不允许移入隔离区（只保留与报告）。</summary>
    QuarantineDisabled,

    /// <summary>隔离区不可用（没有任务数据目录）。</summary>
    QuarantineUnavailable,

    /// <summary>移入隔离区失败。</summary>
    QuarantineFailed,

    /// <summary>
    /// 处理单个候选时出意外（非预期异常）：文件保留，记账后继续处理下一个。
    /// 清理器的失败只影响这一个文件，不得让整轮同步退出。
    /// </summary>
    ProcessingFailed,
}

/// <summary>单个临时文件的处置明细。</summary>
public sealed record TemporaryFileCleanupAction
{
    /// <summary>端点标识（A / B）。</summary>
    public required string Side { get; init; }

    /// <summary>临时文件路径（端点内相对路径）。</summary>
    public required string Path { get; init; }

    /// <summary>解析出的操作编号。</summary>
    public string? OperationId { get; init; }

    /// <summary>处置结论。</summary>
    public required TemporaryFileDisposition Disposition { get; init; }

    /// <summary>处置原因。</summary>
    public required CleanupReason Reason { get; init; }

    /// <summary>隔离区路径（被隔离时非空）。</summary>
    public string? QuarantinePath { get; init; }

    /// <summary>说明文本。</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 一次临时文件清理的结构化摘要（供 Host/CLI 与 UI 使用；UI 属阶段 4）。
/// </summary>
public sealed record TemporaryFileCleanupReport
{
    /// <summary>扫描到的文件总数（两个端点根下的所有文件）。</summary>
    public required int ScannedCount { get; init; }

    /// <summary>其中属于本工具的临时文件候选数（文件名符合临时文件命名约定）。</summary>
    public required int TemporaryFileCount { get; init; }

    /// <summary>删除数（已证明是孤儿）。</summary>
    public required int DeletedCount { get; init; }

    /// <summary>隔离数（归属存疑，移入隔离区等人工判断）。</summary>
    public required int QuarantinedCount { get; init; }

    /// <summary>保留数（仍在使用 / 是证据 / 无法判断占用状态）。</summary>
    public required int KeptCount { get; init; }

    /// <summary>跳过数（本次配置不允许处理：既不删也不隔离）。</summary>
    public required int SkippedCount { get; init; }

    /// <summary>删除释放的字节数。</summary>
    public required long DeletedBytes { get; init; }

    /// <summary>是否因达到单次上限而提前停止扫描。</summary>
    public required bool Truncated { get; init; }

    /// <summary>按原因分类的统计。</summary>
    public required IReadOnlyDictionary<CleanupReason, int> ReasonCounts { get; init; }

    /// <summary>逐个文件的处置明细（有界）。</summary>
    public required IReadOnlyList<TemporaryFileCleanupAction> Actions { get; init; }

    /// <summary>诊断信息。</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>
    /// 本轮未能枚举的目录数（权限拒绝、目录消失、端点抖动等）。
    ///
    /// 只统计**子目录**：根目录枚举失败按端点不可用处理（直接抛出），不会走到这里。
    /// </summary>
    public int UnreadableDirectoryCount { get; init; }

    /// <summary>
    /// 未能枚举的目录路径（有界，`a:` / `b:` 前缀标明端点）。
    ///
    /// 这些子树里的文件本轮**完全没被观察**，因此绝不会成为删除或隔离的依据 ——
    /// 看不见不等于已消失，与规范 §6 五条件同源。
    /// </summary>
    public IReadOnlyList<string> UnreadableDirectories { get; init; } = [];

    /// <summary>
    /// 两个端点根是否都被完整枚举过。
    ///
    /// false 表示报告是**部分观察**的结果：统计口径只覆盖能看到的子树。
    /// </summary>
    public bool IsScanComplete => UnreadableDirectoryCount == 0;

    /// <summary>是否没有任何动作（清理本身可重复执行：第二次跑必然无动作）。</summary>
    public bool IsNoop => DeletedCount == 0 && QuarantinedCount == 0;
}

/// <summary>临时文件清理的配置。</summary>
public sealed record TemporaryFileCleanupOptions
{
    /// <summary>是否启用清理。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// 租约提供方。
    ///
    /// 为 null 表示**本次运行不使用租约**（单客户端模式），
    /// 此时「没有有效任务租约」这一条件视为已确认不成立。
    /// 多客户端模式下必须传入，否则可能在别的实例正在工作时删掉它的临时文件。
    /// </summary>
    public ILeaseProvider? LeaseProvider { get; init; }

    /// <summary>
    /// 本次运行的身份标识（用于忽略**自己**持有的租约）。
    /// 与租约记录的 OwnerId 相同时，该租约不阻止清理。
    /// </summary>
    public string? OwnOwnerId { get; init; }

    /// <summary>单次最多处理的临时文件数（限制单次运行的工作量与风险）。</summary>
    public int MaxEntriesPerRun { get; init; } = 1000;

    /// <summary>扫描的最大目录深度（超深的子树不扫描，留待下次）。</summary>
    public int MaxDepth { get; init; } = 64;

    /// <summary>是否允许删除（关闭时只隔离与报告）。</summary>
    public bool AllowDelete { get; init; } = true;

    /// <summary>是否允许移入隔离区（关闭时只保留并报告）。</summary>
    public bool AllowQuarantine { get; init; } = true;

    /// <summary>明细最多保留多少条（报告体积有界）。</summary>
    public int MaxReportedActions { get; init; } = 256;
}
