namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 受端点能力约束的行为（`docs/v3-NAS与本地文件系统适配层.md` §4、§7；任务卡 T2.1）。
///
/// 每一个行为都必须能在**能力缺失**时给出明确结论，而不是等到运行时才崩：
/// 允许（按最强语义做）、降级（用较弱的语义做，并且不宣称强语义）、拒绝（不做）。
/// </summary>
public enum EndpointBehavior
{
    /// <summary>任何写操作（只读端点上必须拒绝）。</summary>
    Write = 0,

    /// <summary>新建文件（缺原子创建时用「临时文件 + 不覆盖重命名」降级）。</summary>
    CreateFile,

    /// <summary>覆盖已有文件（缺原子替换时先入回收区再替换；连旧版本都保不住就必须拒绝）。</summary>
    OverwriteExistingFile,

    /// <summary>文件删除（必须先进回收区；不具备回收语义时不得直接删除）。</summary>
    RecycleFile,

    /// <summary>目录删除（只允许「仅空目录移入回收区」，不得用递归删除降级）。</summary>
    RecycleEmptyDirectory,

    /// <summary>宣称「已持久化」（缺 DurableFlush 时 Flush 成功不等于落盘）。</summary>
    ClaimDurability,

    /// <summary>依赖稳定文件 ID 判定重命名 / 同一文件。</summary>
    TrustFileIdentity,

    /// <summary>重启后仍然信任文件 ID。</summary>
    TrustFileIdentityAcrossRestart,

    /// <summary>用 USN 增量代替全量扫描。</summary>
    IncrementalScan,

    /// <summary>把变化通知（SMB Change Notification / FSW）当成可用提示。</summary>
    TrustChangeNotifications,

    /// <summary>多客户端并发（需要可信租约，否则必须强制单客户端）。</summary>
    MultiClientLease,
}

/// <summary>能力约束下的结论。</summary>
public enum CapabilityVerdict
{
    /// <summary>按规范的最强语义执行。</summary>
    Allowed = 0,

    /// <summary>执行，但只能用较弱语义，且**不得对外宣称**强语义。</summary>
    Degraded = 1,

    /// <summary>不做：不允许用危险手段（递归删除、直接 delete、静默覆盖）绕过。</summary>
    Refused = 2,
}

/// <summary>一个行为在本端点上的结论（含缺哪些能力、为什么）。</summary>
public sealed record CapabilityDecision
{
    /// <summary>被评估的行为。</summary>
    public required EndpointBehavior Behavior { get; init; }

    /// <summary>结论。</summary>
    public required CapabilityVerdict Verdict { get; init; }

    /// <summary>缺失的能力（结论为 Allowed 时为空）。</summary>
    public required EndpointCapabilities Missing { get; init; }

    /// <summary>说明（给人看的，含降级后的实际语义）。</summary>
    public required string Reason { get; init; }

    /// <summary>是否允许（含降级后的允许）。</summary>
    public bool CanProceed => Verdict != CapabilityVerdict.Refused;

    /// <summary>是否为拒绝。</summary>
    public bool IsRefused => Verdict == CapabilityVerdict.Refused;
}

/// <summary>
/// 端点能力 → 行为的判定表（T2.1）。
///
/// 为什么要有这一层：能力分支原来是散在调用点的 `HasFlag` 判断
/// （执行器判目录删除、回收区判目录语义、提交协议判原子替换……），
/// 结果就是「同一个能力缺失，不同地方给出不同结论」，而且没人能回答
/// 「这台 NAS 上到底哪些动作会被降级、哪些会被拒绝」。
///
/// 原则（`docs/v3-NAS与本地文件系统适配层.md` §4「能力未知按保守策略处理」、
/// §7「不支持的能力应导致安全降级或拒绝危险动作」）：
/// <list type="number">
/// <item>缺能力时**先降级**，降级不成立才拒绝 —— 但绝不静默升级成强语义；</item>
/// <item>破坏性动作（覆盖、删除）在**旧版本无法恢复**时一律拒绝，不允许用危险手段绕过
/// （尤其禁止「递归删除」冒充「仅空目录回收」）；</item>
/// <item>能力全无（<see cref="EndpointCapabilities.None"/>，即未探测或探测失败）时，
/// 结论必须与「最保守的实机」一致：写允许但全部降级，破坏性动作全部拒绝。</item>
/// </list>
/// </summary>
public sealed class CapabilityPolicy
{
    private readonly EndpointDescriptor _descriptor;

    public CapabilityPolicy(EndpointDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        _descriptor = descriptor;
    }

    /// <summary>被评估的端点描述符。</summary>
    public EndpointDescriptor Descriptor => _descriptor;

    /// <summary>端点能力是否带探测证据（版本号 + 探测时间）。</summary>
    public bool IsProbed => _descriptor.CapabilityVersion > 0 && _descriptor.ProbedAt != DateTimeOffset.MinValue;

    /// <summary>评估一个行为。</summary>
    public CapabilityDecision Evaluate(EndpointBehavior behavior) => behavior switch
    {
        EndpointBehavior.Write => EvaluateWrite(),
        EndpointBehavior.CreateFile => EvaluateCreateFile(),
        EndpointBehavior.OverwriteExistingFile => EvaluateOverwrite(),
        EndpointBehavior.RecycleFile => EvaluateRecycleFile(),
        EndpointBehavior.RecycleEmptyDirectory => EvaluateRecycleEmptyDirectory(),
        EndpointBehavior.ClaimDurability => EvaluateClaimDurability(),
        EndpointBehavior.TrustFileIdentity => EvaluateTrustFileIdentity(persistAcrossRestart: false),
        EndpointBehavior.TrustFileIdentityAcrossRestart => EvaluateTrustFileIdentity(persistAcrossRestart: true),
        EndpointBehavior.IncrementalScan => EvaluateIncrementalScan(),
        EndpointBehavior.TrustChangeNotifications => EvaluateChangeNotifications(),
        EndpointBehavior.MultiClientLease => EvaluateMultiClientLease(),
        _ => throw new ArgumentOutOfRangeException(nameof(behavior), behavior, "未定义的行为"),
    };

    /// <summary>整张表（供 <c>doctor</c>、UI 与文档使用）。</summary>
    public IReadOnlyList<CapabilityDecision> Describe() =>
        Enum.GetValues<EndpointBehavior>().Select(Evaluate).ToArray();

    // ---------------------------------------------------------------- 逐条规则

    private CapabilityDecision EvaluateWrite() =>
        Has(EndpointCapabilities.ReadOnly)
            ? Refused(EndpointBehavior.Write, EndpointCapabilities.None, "端点标记为只读，拒绝任何写操作。")
            : Allowed(EndpointBehavior.Write, "端点可写。");

    private CapabilityDecision EvaluateCreateFile() =>
        Has(EndpointCapabilities.AtomicCreate)
            ? Allowed(EndpointBehavior.CreateFile, "端点支持不覆盖的原子创建。")
            : Degraded(
                EndpointBehavior.CreateFile,
                EndpointCapabilities.AtomicCreate,
                "端点在目标位置可能不支持原子创建：改用「临时文件 + 不覆盖重命名」，并在提交前复核目标不存在。");

    private CapabilityDecision EvaluateOverwrite()
    {
        var atomicReplace = Has(EndpointCapabilities.AtomicReplace);
        var recoverable = Has(EndpointCapabilities.RecycleBin) && HasStateRoot();

        if (atomicReplace)
        {
            return Allowed(EndpointBehavior.OverwriteExistingFile, "端点支持原子替换。");
        }

        if (!recoverable)
        {
            return Refused(
                EndpointBehavior.OverwriteExistingFile,
                EndpointCapabilities.AtomicReplace | EndpointCapabilities.RecycleBin,
                "端点既不支持原子替换、也没有可用的回收区：覆盖后旧版本无法恢复，拒绝覆盖。");
        }

        return Degraded(
            EndpointBehavior.OverwriteExistingFile,
            EndpointCapabilities.AtomicReplace,
            "端点不支持原子替换：先把旧版本移入回收区，再提交新内容（降级提交，旧版本可恢复）。");
    }

    private CapabilityDecision EvaluateRecycleFile()
    {
        if (!Has(EndpointCapabilities.RecycleBin) || !HasStateRoot())
        {
            return Refused(
                EndpointBehavior.RecycleFile,
                EndpointCapabilities.RecycleBin,
                "端点没有可用的回收区：拒绝删除文件（不得直接 delete 冒充可恢复删除）。");
        }

        return Allowed(EndpointBehavior.RecycleFile, "端点具备回收区语义。");
    }

    private CapabilityDecision EvaluateRecycleEmptyDirectory()
    {
        var recycleFile = EvaluateRecycleFile();
        if (recycleFile.IsRefused)
        {
            return Refused(
                EndpointBehavior.RecycleEmptyDirectory,
                EndpointCapabilities.RecycleBin,
                "没有回收区：拒绝删除目录。");
        }

        if (!Has(EndpointCapabilities.EmptyDirectoryRecycle))
        {
            return Refused(
                EndpointBehavior.RecycleEmptyDirectory,
                EndpointCapabilities.EmptyDirectoryRecycle,
                "端点不能保证「仅空目录」语义：拒绝自动删除目录（禁止用递归删除降级）。");
        }

        return Allowed(EndpointBehavior.RecycleEmptyDirectory, "端点支持仅空目录回收。");
    }

    private CapabilityDecision EvaluateClaimDurability() =>
        Has(EndpointCapabilities.DurableFlush)
            ? Allowed(EndpointBehavior.ClaimDurability, "端点声明 Flush 后服务端已持久化。")
            : Degraded(
                EndpointBehavior.ClaimDurability,
                EndpointCapabilities.DurableFlush,
                "端点不提供持久化保证：仍然 Flush，但对外不宣称「已落盘」，崩溃后按回滚/重放处理。");

    private CapabilityDecision EvaluateTrustFileIdentity(bool persistAcrossRestart)
    {
        var required = persistAcrossRestart
            ? EndpointCapabilities.StableFileId | EndpointCapabilities.PersistentFileId
            : EndpointCapabilities.StableFileId;

        if (Has(required))
        {
            return Allowed(
                persistAcrossRestart ? EndpointBehavior.TrustFileIdentityAcrossRestart : EndpointBehavior.TrustFileIdentity,
                persistAcrossRestart ? "文件 ID 稳定且重启后有效。" : "端点生命周期内文件 ID 稳定。");
        }

        return Degraded(
            persistAcrossRestart ? EndpointBehavior.TrustFileIdentityAcrossRestart : EndpointBehavior.TrustFileIdentity,
            required,
            persistAcrossRestart
                ? "文件 ID 不保证重启后有效：重启后不得用它判重命名，退回完整指纹比较。"
                : "文件 ID 不稳定：不得用它判重命名/同一文件，退回完整指纹比较。");
    }

    private CapabilityDecision EvaluateIncrementalScan() =>
        Has(EndpointCapabilities.UsnJournal)
            ? Allowed(EndpointBehavior.IncrementalScan, "端点支持 USN 增量。")
            : Degraded(
                EndpointBehavior.IncrementalScan,
                EndpointCapabilities.UsnJournal,
                "没有可用的 USN：只能全量扫描（结论仍以完整扫描为准，不得用目录时间跳过子树）。");

    private CapabilityDecision EvaluateChangeNotifications() =>
        Has(EndpointCapabilities.ChangeNotification)
            ? Allowed(EndpointBehavior.TrustChangeNotifications, "端点支持变化通知（仍然只是提示）。")
            : Degraded(
                EndpointBehavior.TrustChangeNotifications,
                EndpointCapabilities.ChangeNotification,
                "没有变化通知：只能靠周期对账触发扫描（功能等价，只是更慢）。");

    private CapabilityDecision EvaluateMultiClientLease() =>
        Has(EndpointCapabilities.ReliableLease)
            ? Allowed(EndpointBehavior.MultiClientLease, "端点支持可信租约，可多客户端。")
            : Refused(
                EndpointBehavior.MultiClientLease,
                EndpointCapabilities.ReliableLease,
                "端点不支持可信租约：只允许单客户端，必须告知用户（不得假装互斥）。");

    // ---------------------------------------------------------------- 辅助

    private bool Has(EndpointCapabilities capability) => (_descriptor.Capabilities & capability) == capability;

    private bool HasStateRoot() => !string.IsNullOrEmpty(_descriptor.StateRootPath);

    private static CapabilityDecision Allowed(EndpointBehavior behavior, string reason) => new()
    {
        Behavior = behavior,
        Verdict = CapabilityVerdict.Allowed,
        Missing = EndpointCapabilities.None,
        Reason = reason,
    };

    private static CapabilityDecision Degraded(
        EndpointBehavior behavior,
        EndpointCapabilities missing,
        string reason) => new()
        {
            Behavior = behavior,
            Verdict = CapabilityVerdict.Degraded,
            Missing = missing,
            Reason = reason,
        };

    private static CapabilityDecision Refused(
        EndpointBehavior behavior,
        EndpointCapabilities missing,
        string reason) => new()
        {
            Behavior = behavior,
            Verdict = CapabilityVerdict.Refused,
            Missing = missing,
            Reason = reason,
        };
}
