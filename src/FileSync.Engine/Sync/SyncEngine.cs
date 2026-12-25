using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Audit;
using FileSync.Engine.Availability;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Model;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Plan;
using FileSync.Engine.Reconcile;
using FileSync.Engine.Recovery;
using FileSync.Engine.Scan;
using FileSync.Engine.State;
using FileSync.Core.Merge;
using FileSync.Core.Model;
using FileSync.Storage.Cleanup;
using FileSync.Storage.Layout;

namespace FileSync.Engine.Sync;

/// <summary>单次同步运行的编排配置。</summary>
public sealed record SyncEngineOptions
{
    /// <summary>扫描器配置（索引目录、排序段目录、有界内存）。</summary>
    public required ScanOptions Scan { get; init; }

    /// <summary>三方判定配置。名称比较规则必须与扫描一致。</summary>
    public ReconcileOptions Reconcile { get; init; } = new();

    /// <summary>计划生成配置。</summary>
    public PlannerOptions Planner { get; init; } = new();

    /// <summary>计划执行配置。</summary>
    public ExecutionOptions Executor { get; init; } = new();

    /// <summary>
    /// 是否在扫描前执行启动序列（恢复 → 孤儿临时文件清理）。
    ///
    /// 正式运行必须开启：崩溃留下的半截操作必须先收敛，否则新计划会踩到半个状态，
    /// 而孤儿临时文件不清理会让后续清理判定把「已完成操作」误当成「仍在进行」（WORKLOG 坑 #25）。
    /// 关闭只用于单测里的纯编排验证。
    /// </summary>
    public bool RunStartupSequence { get; init; } = true;

    /// <summary>
    /// 是否只生成计划、不执行（`sync --preview`）。
    ///
    /// 预览绝不产生任何写操作：调用方拿到 <see cref="SyncRunResult.Plan"/> 自行展示。
    /// </summary>
    public bool PreviewOnly { get; init; }

    /// <summary>计划文件落盘目录（每轮一个独立文件，便于事后取证）。</summary>
    public required string PlanDirectory { get; init; }

    /// <summary>
    /// 连续永久失败台账路径（可空）。
    ///
    /// 配了之后：同一键连续永久失败达到 <see cref="MaxConsecutivePermanentFailures"/> 次后，
    /// 该路径不再进入计划（改列为需人工处理），不再每轮重试。
    /// </summary>
    public string? PermanentFailureLedgerPath { get; init; }

    /// <summary>连续失败多少次后降级为“需人工处理”。</summary>
    public int MaxConsecutivePermanentFailures { get; init; } =
        PermanentFailureLedger.DefaultMaxConsecutiveFailures;

    /// <summary>
    /// 端点不可达时的退避重试配置（T2.3）。
    ///
    /// 触发条件很窄：只有**可用性丢失**类错误（EndpointUnavailable / Timeout / TransientIo）
    /// 才会重试，且要消耗预算；权限拒绝、名称非法、文件被占用这些路径局部错误一律不重试。
    /// </summary>
    public RetryBackoffOptions Retry { get; init; } = RetryBackoffOptions.Default;

    /// <summary>时钟注入（测试用；默认 UTC now）。</summary>
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>抖动采样注入（测试用；返回 [0,1]）。</summary>
    public Func<double>? JitterSample { get; init; }

    /// <summary>等待注入（测试用；默认 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>）。</summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayStrategy { get; init; }

    /// <summary>
    /// 是否确认「某一侧被清空」是用户真实意图。
    ///
    /// 默认 false：当一侧扫描**完整但一个条目都没有**、而另一侧还有内容时，
    /// 引擎拒绝执行该轮（<see cref="EmptySideGuardException"/>）。
    /// 理由（真实 NAS 实测，WORKLOG §34）：把 B 侧目标目录改名后重跑，
    /// B 侧枚举「成功但为空」，引擎据此把 A 侧文件全删了 ——
    /// 共享没挂上、子目录被移走、权限配错都长这个样子，而后果是批量删真实数据。
    /// 用户确实要清空远端时显式传 <c>--confirm-empty-side</c>。
    /// </summary>
    public bool ConfirmEmptySide { get; init; }

    /// <summary>
    /// 周期对账的判定配置（T2.6 第一刀）。
    ///
    /// null = **不启用**（默认）：审计什么时候触发是 Host/服务层的事（后台定时器是另一张卡），
    /// 这里只提供「该不该审计」的判定与强制全量的接线。
    ///
    /// 启用后每轮开始时：读 journal 里的审计状态 → 判定「这一轮该不该做强制全量对账」→
    /// 该做就把本轮扫描切成**不复用 checkpoint**（与 T2.3 补偿对账同一条通路），
    /// 并在 <see cref="SyncRunResult.AuditDue"/> / <see cref="SyncRunResult.AuditForced"/> 上报出来。
    ///
    /// 为什么默认不启用：这一刀只交付「判定骨架」，
    /// 在 Host 侧决定「多久跑一轮」之前，默认打开会惄惄改变每一轮同步的行为。
    /// </summary>
    public AuditScheduleOptions? Audit { get; init; }

    /// <summary>
    /// 「需要对账」标记文件路径（阶段 3 T3.4）。
    ///
    /// 监控层（FSW/USN/SMB CN）收到变化提示或发生事件溢出时，会把这里指向的文件标脏；
    /// 引擎每轮开头读一次：脏 → 本轮**强制全量扫描**（不复用 checkpoint），
    /// 因为「上一轮之后文件可能变过」这件事必须由完整观察来回答。
    ///
    /// null = 不接入监控（默认）：行为与阶段 2 完全一致。
    /// </summary>
    public string? MonitorStatePath { get; init; }

    /// <summary>
    /// 临时文件清理「已完成」标记路径（L0 收尾 §156）。
    ///
    /// 非空时启动序列在「journal 无未收敛操作 + 恢复没动手 + 标记在」时跳过全树清理；
    /// null = 旧行为（每轮都全树走）。语义与跳错方向的论证见 <see cref="Cleanup.StartupSequence"/>。
    /// </summary>
    public string? TempCleanupMarkerPath { get; init; }

    /// <summary>
    /// 任务租约接入（T2.4 第二刀）。
    ///
    /// null = **不接管**（默认）：单客户端行为与以前完全一模一样。
    /// 配了之后引擎会在开跑前拿租约、每个阶段边界续租、**执行破坏性动作前复核**、结束时释放。
    ///
    /// 为什么默认不接管：多客户端互斥一旦打开，行为变化是用户可见的
    /// （第二个客户端会拿到「另一个客户端正在同步」而不是真的去同步）。
    /// 何时打开由 Host 决定（与「多客户端模式」开关一起上），而不是默默改掉每一轮的语义。
    ///
    /// 预览模式（<see cref="PreviewOnly"/>）**不拿租约**：预览只读、不写任何东西，
    /// 不应该把真正在同步的那个客户端挡在外面。
    /// </summary>
    public LeaseWiring? Lease { get; init; }

    /// <summary>
    /// 心跳续租的等待实现（测试注入）：默认 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。
    ///
    /// 为什么要可注入：心跳是时间驱动的 —— 测试里用「零真实等待」的延迟函数
    /// 就能断言「扫描阻塞期间心跳确实续过租」，而不靠真的睡 20 秒。
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task>? HeartbeatDelay { get; init; }

    /// <summary>
    /// 进度回报（可空）。引擎在阶段切换与逐项推进时上报，UI 据此显示进度。
    ///
    /// 默认 null = 不报（单测与 CLI 不需要）。**上报绝不影响同步结论**：
    /// 引擎不吞掉回调抛出的异常 —— 调用方必须自己处理（见 Host 侧实现）。
    /// </summary>
    public IProgress<SyncProgress>? Progress { get; init; }

    /// <summary>
    /// 是否计算**观察指纹**（两侧扫描内容的内容级摘要），并写进 <see cref="SyncRunResult.ObservationFingerprint"/>。
    ///
    /// 只在「需要拿指纹做决策契约」时打开：它要额外读一遍两侧索引（有界内存，多一次顺序读）。
    /// </summary>
    public bool ComputeObservationFingerprint { get; init; }

    /// <summary>
    /// 期望的观察指纹（可空）。
    ///
    /// 非空时：引擎在**扫描之后、执行之前**计算本轮指纹并与它比对，
    /// 不一致就抛 <see cref="PreviewExpiredException"/> —— **一个字节都不写**。
    ///
    /// 这是首次同步「只读预览 → 用户决策 → 执行」三段式里最关键的一道闸：
    /// 用户批准的是预览那一刻的清单，数据变了就必须重新预览。
    /// </summary>
    public string? ExpectedObservationFingerprint { get; init; }

    /// <summary>
    /// 任务状态目录瘦身配置（待办 #31）。
    ///
    /// null = **不做**（默认）：调用方（测试 / 工具）不主动要就不清。
    /// 正式运行由 <c>TaskWorkspace</c> 装配（数据根 + 默认 4 GB 上限）。
    ///
    /// 清理发生在**每轮开头**（扫描之前）：删掉上一轮遗留的扫描索引，
    /// 并在总量超上限时按最旧继续清理自己生成的产物。
    /// 放在轮次开头而不是轮次末尾，是因为轮次末尾那一轮的扫描索引
    /// 可能正被预览流程读取（预览轮次不拿租约）。
    /// </summary>
    public StatePruneOptions? StatePrune { get; init; }

    /// <summary>
    /// journal 自动收敛阈值（字节；2026-12-25 内存优化 L1）。
    ///
    /// ### 为什么需要
    ///
    /// journal 是**只增不减**的：一轮 1 万文件约 +1.15 MB，15 分钟一轮约 +110 MB/天。
    /// 实测：journal 5.4 MB 时进程 WS 51.3 MB、10.2 MB 时 69.7–86.6 MB；
    /// 手动压缩后回落到 51.3 MB —— 这不是泄漏，是**历史未收敛**。
    ///
    /// ### 口径
    ///
    /// - 阈值 &lt;= 0 = **关闭**自动收敛（默认给 8 MB）；
    /// - 收敛在**轮次末尾**做（此时 journal 本轮不再写入）；
    /// - 收敛**失败只记诊断，不中断本轮同步**（用户 2026-12-25 拍板：「只记诊断跳过」）；
    /// - 收敛保留未收敛操作与证据记录（<c>JournalCompactor</c> 已保证压缩前后未收敛集合一致）。
    ///
    /// ### 为什么默认是 8 MB
    ///
    /// 实测（docs/experiments/31）：journal 5.4 MB 时进程 WS 51.3 MB、10.2 MB 时 69.7–86.6 MB，
    /// 即**峰值大致随 journal 体积线性涨**（约 3 倍放大，因为每轮要整本重放）。
    /// 8 MB → 峰值贡献约 24 MB；再大就压不住了。
    /// 代价是每轮多一次重放+重写 —— 相对它压住的峰值，这笔买卖划算。
    /// </summary>
    public const long DefaultJournalCompactThresholdBytes = 8L * 1024 * 1024;

    /// <summary>
    /// journal 自动收敛阈值（字节）；≤ 0 = 关闭自动收敛。
    /// 任务级可配（<c>task add --journal-compact-mb</c>，Q2 定稿 8 MB，0 = 显式关闭），
    /// 落点在 <see cref="TaskWorkspace"/>：调用方注入不覆盖任务配置。
    /// </summary>
    public long JournalCompactThresholdBytes { get; init; } = DefaultJournalCompactThresholdBytes;
}

/// <summary>
/// 预览已过期：本轮观察与用户决策时依据的指纹不一致。
///
/// 处置：**拒绝执行**（不写任何文件），让用户重新预览。
/// 绝不允许「按旧清单继续」—— 那等于替用户批准了他没看过的操作。
/// </summary>
public sealed class PreviewExpiredException : Exception
{
    public PreviewExpiredException(string message, string expected, string actual)
        : base(message)
    {
        Expected = expected;
        Actual = actual;
    }

    /// <summary>决策时依据的指纹。</summary>
    public string Expected { get; }

    /// <summary>本轮实际观察到的指纹。</summary>
    public string Actual { get; }
}

/// <summary>
/// 「一侧完整但为空」保护触发（退出码 5：需人工处理）。
///
/// 与端点不可用区分开：这里端点是**可用**的，只是返回了一个空目录，
/// 因此不能自动重试（重试一万次也是空），必须人工确认这是不是真实意图。
/// </summary>
public sealed class EmptySideGuardException : Exception
{
    public EmptySideGuardException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// 一轮同步的完整结果。
///
/// 编排顺序（`docs/v3-同步引擎与三方状态机.md`）：
/// 扫描 A/B → 三方判定 → 计划 → （可选）执行 → 基线提交。
/// 任何一步停下来都必须说清楚停在哪、为什么，以及是否会推进基线。
/// </summary>
public sealed record SyncRunResult
{
    /// <summary>A 端扫描结果。</summary>
    public required ScanResult ScanA { get; init; }

    /// <summary>B 端扫描结果。</summary>
    public required ScanResult ScanB { get; init; }

    /// <summary>计划文件路径。</summary>
    public required string PlanPath { get; init; }

    /// <summary>计划摘要。</summary>
    public required PlanSummary Plan { get; init; }

    /// <summary>执行摘要；预览模式为 null。</summary>
    public ExecutionSummary? Execution { get; init; }

    /// <summary>启动序列报告；未执行时为 null。</summary>
    public StartupSequenceReport? Startup { get; init; }

    /// <summary>A 端可用性快照（T2.3：断线/超时后可观测）。</summary>
    public required EndpointAvailabilityReport AvailabilityA { get; init; }

    /// <summary>B 端可用性快照。</summary>
    public required EndpointAvailabilityReport AvailabilityB { get; init; }

    /// <summary>本轮因端点不可达而重试的次数（0 = 一次跑通）。</summary>
    public int RetryAttempts { get; init; }

    /// <summary>
    /// 本轮是否允许产生删除结论。
    ///
    /// 两个条件同时成立才允许：
    /// <list type="number">
    /// <item>两侧扫描都完整（`IsComplete`）：未观察到的子树绝不能变成删除
    /// （`docs/低内存存储与扫描架构.md` §3；阶段 0 实验五：断线不得压成「文件不存在」）；</item>
    /// <item>没有待收口的可用性丢失（T2.3 补偿对账）——**上一轮断过线，这一轮即使扫完整也不删**。</item>
    /// </list>
    /// 由引擎判定后写入（不再是派生属性）：补偿对账是跨轮状态，扫描结果本身看不出来。
    /// </summary>
    public required bool DestructiveAllowed { get; init; }

    /// <summary>本轮是否强制了全量扫描（不复用 checkpoint）。</summary>
    /// <remarks>
    /// 两个来源：上一轮断线（T2.3 补偿对账）与周期对账到期（T2.6）。
    /// 两者走**同一条通路**（把扫描器切成不复用 checkpoint），因为它们要回答的是同一个问题：
    /// 「这一轮的观察能不能信」。
    /// </remarks>
    public bool ForcedFullScan { get; init; }

    /// <summary>
    /// 本轮是否判定为「该做强制全量对账了」（T2.6）。
    ///
    /// 与 <see cref="ForcedFullScan"/> 的区别：那个说「有没有强制全量」，
    /// 这个说「是不是因为审计到期而强制」——原因要能被报出来。
    /// </summary>
    public bool AuditDue { get; init; }

    /// <summary>本轮是否**因为审计到期**而强制了全量扫描（T2.6）。</summary>
    public bool AuditForced { get; init; }

    /// <summary>本轮是否因上一轮断线而继续禁止破坏性动作（补偿对账尚未收口）。</summary>
    public bool CompensationPending { get; init; }

    /// <summary>
    /// 本轮开始时监控层是否标记了「需要对账」（T3.4）。
    ///
    /// 与 <see cref="AuditDue"/> 的区别：那个是「周期到了所以查一遍」，
    /// 这个是「**外面发生了变化**（或者我们可能漏了变化），所以这一轮的观察不能从 checkpoint 接着来」。
    /// </summary>
    public bool ReconcileRequired { get; init; }

    /// <summary>本轮是否**因为监控层标记**而强制了全量扫描（T3.4）。</summary>
    public bool ReconcileForced { get; init; }

    /// <summary>监控层置脏的原因（可观测：用户要能知道这一轮为什么变慢）。</summary>
    public string? ReconcileReason { get; init; }

    /// <summary>本轮是否收口了上一轮留下的可用性丢失（健康扫描完成；删除权限在再下一轮恢复）。</summary>
    public bool CompensationCleared { get; init; }

    /// <summary>本轮持有的任务租约标识（未接入租约时为 null）。</summary>
    public string? LeaseId { get; init; }

    /// <summary>
    /// 本轮的观察指纹（未计算时为 null）。
    ///
    /// 口径见 <see cref="ObservationFingerprint"/>：只由观察内容决定，与运行时刻无关。
    /// </summary>
    public string? ObservationFingerprint { get; init; }

    /// <summary>
    /// 执行破坏性动作前是否复核过「租约仍属于本进程」（T2.4）。
    ///
    /// 为 true 是本轮执行可信的第三个前提（前两个是「两侧扫描完整」「不在补偿窗口」）。
    /// 未接入租约时恒为 false，**不代表**「没有复核所以不可信」——
    /// 单客户端模式下本就没有第二个写者。
    /// </summary>
    public bool LeaseVerifiedBeforeExecution { get; init; }

    /// <summary>
    /// 本轮是否真的推进了基线。
    ///
    /// 只有「扫描完整 + 计划非空 + 执行成功且没有失败项」才推进；
    /// 不完整扫描**绝不**推进基线（测试策略 §1.2 性质 3、架构 §6 验收重点 6）。
    /// </summary>
    public bool BaseAdvanced => Execution?.BaseAdvanced == true;

    /// <summary>预览模式。</summary>
    public bool IsPreview => Execution is null;

    /// <summary>
    /// 本轮开头的状态目录瘦身报告（待办 #31）。
    ///
    /// null = 本轮没配瘦身（<see cref="SyncEngineOptions.StatePrune"/> 为 null）。
    /// </summary>
    public StatePruneResult? StatePrune { get; init; }

    /// <summary>
    /// 本轮末尾的 journal 收敛报告（内存优化 L1）。
    ///
    /// null = 本轮没配自动收敛（阈值 &lt;= 0）。
    /// </summary>
    public JournalMaintenanceReport? JournalMaintenance { get; init; }
}

/// <summary>
/// 一轮末尾的 journal 维护（收敛）报告。
///
/// 为什么要单独一个报告而不是塞进执行摘要：收敛是**维护动作**，
/// 它的成败**不代表同步成败**（用户 2026-12-25 拍板：失败只记诊断、跳过）。
/// 把它单列出来，调用方才能既报告结果、又不会因为收敛失败把整轮标成失败。
/// </summary>
public sealed record JournalMaintenanceReport
{
    /// <summary>状态存储是否支持收敛（内存态实现不支持）。</summary>
    public bool Supported { get; init; }

    /// <summary>是否真的重写了 journal（false = 没到阈值或没东西可丢）。</summary>
    public bool Performed { get; init; }

    /// <summary>收敛前的字节数。</summary>
    public long BytesBefore { get; init; }

    /// <summary>收敛后的字节数。</summary>
    public long BytesAfter { get; init; }

    /// <summary>收敛前的记录数。</summary>
    public int RecordsBefore { get; init; }

    /// <summary>收敛后的记录数。</summary>
    public int RecordsAfter { get; init; }

    /// <summary>被整组保留的未收敛操作数。</summary>
    public int UnresolvedOperations { get; init; }

    /// <summary>诊断信息（收敛失败时写在这里，**不影响本轮同步结果**）。</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];
}

/// <summary>
/// 同步引擎：把扫描、判定、计划、执行、基线串成一轮可复现的编排（阶段 1 T1.9）。
///
/// 为什么需要这一层：在它之前，各段能力（扫描器、判定器、计划器、执行器）都有单测，
/// 但没有任何一处代码把它们按正确顺序接起来，因此「能不能跑通一轮真实双向同步」无法验证。
/// 本类只负责**顺序与不变量**，不实现任何具体动作：
/// <list type="number">
/// <item>启动序列（恢复 → 清理），恢复未收敛则整轮不启动；</item>
/// <item>A/B 两侧扫描；</item>
/// <item>三方判定（A、B、Base 三方 merge-walk）；</item>
/// <item>计划生成（判定流 → 有界计划文件）；</item>
/// <item>执行（复制/删除/目录事务 + 基线变更流）；</item>
/// <item>基线提交（只在执行收敛后）。</item>
/// </list>
///
/// 不变量：**扫描不完整 → 不推进基线、不允许删除**。
/// 这条不变量在编排层硬卡，不依赖各段内部实现是否记得检查。
/// </summary>
public sealed class SyncEngine
{
    private readonly SyncEngineOptions _options;

    public SyncEngine(SyncEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// 跑一轮同步。
    ///
    /// **外层带可用性退避重试**（T2.3）：端点整体不可达（断线 / 超时 / 传输错误）时，
    /// 整轮作废并退避重跑 —— 而不是把一个瞬时抖动当成「这一轮失败」直接扔给用户。
    ///
    /// 为什么重试放在整轮外层而不是扫描器内部：
    /// 断线是**端点级**事件，而扫描器已经保证「抛错就封存 checkpoint、不发布完成索引」，
    /// 所以「整轮作废 → 退避 → 重跑」是最容易论证正确的形态（不存在半个观察被当成结论），
    /// 在目录枚举深处做局部重试反而会和续扫/checkpoint 语义缠在一起。
    ///
    /// 硬约束：**不可达期间绝不产生破坏性判定**——预算用尽时直接抛出，不做任何删除。
    /// </summary>
    /// <param name="task">同步任务（两侧端点 + 方向 + 冲突策略）。</param>
    /// <param name="journal">状态 journal（恢复判定与操作审计）。</param>
    /// <param name="baseStore">基线存储；null 表示首次同步（Base 不存在）。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<SyncRunResult> RunAsync(
        SyncTask task,
        IStateStore journal,
        BaseStore? baseStore,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(journal);

        // T2.4（第二刀）：多客户端互斥。拿不到租约就**整轮不启动** —— 一个字节都不读写。
        // 未配租约（默认）→ lease 为 null → 下面所有分支的行为与阶段 2 完全一致。
        var lease = _options.Lease is { } wiring && !_options.PreviewOnly
            ? await LeaseSession.AcquireAsync(wiring, task.TaskId, ct).ConfigureAwait(false)
            : null;

        // 心跳续租（T2.4）：配了 HeartbeatInterval 才启（默认 0 = 不启）。
        // 自己一个 CancellationTokenSource：轮次提前结束时必须把心跳任务停掉，
        // 否则它会在租约释放后还继续续——那是在给一个已经不存在的持有关系续命。
        CancellationTokenSource? heartbeatCts = null;
        Task? heartbeat = null;

        if (lease is not null && _options.Lease is { HeartbeatInterval: var interval } && interval > TimeSpan.Zero)
        {
            heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeat = lease.RunHeartbeatAsync(
                interval,
                _options.HeartbeatDelay ?? Task.Delay,
                heartbeatCts.Token);
        }

        try
        {
            return await RunRoundAsync(task, journal, baseStore, lease, ct).ConfigureAwait(false);
        }
        finally
        {
            // 先停心跳，再释放租约（否则心跳可能在释放后又续一次）。
            if (heartbeatCts is not null)
            {
                await heartbeatCts.CancelAsync().ConfigureAwait(false);

                try
                {
                    await heartbeat!.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 取消导致的退出：正常。
                }

                heartbeatCts.Dispose();
            }

            // 释放放在 finally：中途抛错（端点失败 / 取消）也要把租约还回去，
            // 否则下一个客户端得白等一个租约周期。
            if (lease is not null)
            {
                await lease.ReleaseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>一轮同步的实际编排（租约已在 <see cref="RunAsync"/> 里拿到）。</summary>
    private async Task<SyncRunResult> RunRoundAsync(
        SyncTask task,
        IStateStore journal,
        BaseStore? baseStore,
        LeaseSession? lease,
        CancellationToken ct)
    {
        // 0. 状态目录瘦身（待办 #31）：每轮开头删掉上一轮遗留的扫描索引，
        //    并在总量超上限时按最旧继续清理自己生成的产物。
        //
        //    放在**轮次开头**而不是末尾：轮次末尾那一轮的扫描索引可能正被预览流程读着
        //    （预览轮次只读、不拿租约），末尾删 = 把别人正在读的文件删掉。
        //
        //    清理失败（IO / 权限）绝不影响本轮同步：它只是 housekeeping。
        var pruneResult = await PruneStateAsync(task, journal, ct).ConfigureAwait(false);

        var availability = new Dictionary<string, EndpointAvailabilityTracker>(StringComparer.Ordinal)
        {
            [SideA] = CreateTracker(SideA),
            [SideB] = CreateTracker(SideB),
        };

        // 跨轮证据（T2.3 补偿对账）：上一轮是否因为不可达而放弃过。
        // 有的话：这一轮强制全量扫描 + 继续禁止破坏性动作，健康跑完才收口。
        var compensationPending = await CompensationMarker
            .IsPendingAsync(journal, ct)
            .ConfigureAwait(false);

        // 跨轮证据（T2.6 周期对账）：这一轮该不该做强制全量对账。
        // 审计未启用时（默认）就是「不审计」，不影响任何现有行为。
        AuditState auditState = AuditState.Never;
        AuditDecision? auditDecision = null;

        if (_options.Audit is { } auditOptions)
        {
            auditState = await AuditMarker
                .ReadStateAsync(journal, ct)
                .ConfigureAwait(false);

            auditDecision = new AuditSchedule(auditOptions).Decide(auditState, Now());
        }

        var auditDue = auditDecision?.Due == true;

        // 跨轮证据（阶段 3 T3.4）：监控层标记了「需要对账」。
        // 脏 → 本轮不复用 checkpoint（不信任「上次扫过的子树没变」）。
        // 文件不存在 = 从来没脏过 = 行为与阶段 2 一模一样。
        DirtyFlagState? dirty = null;

        if (!string.IsNullOrEmpty(_options.MonitorStatePath))
        {
            dirty = await DirtyFlag
                .ReadAsync(_options.MonitorStatePath!, ct)
                .ConfigureAwait(false);
        }

        var reconcilePending = dirty is { Dirty: true };

        // 审计到期 → 与补偿对账**同一条通路**：本轮不复用 checkpoint（不信任「已完成子树」）。
        var context = new RoundContext(
            ForceFullScan: compensationPending || auditDue || reconcilePending,
            CompensationPending: compensationPending,
            AuditDue: auditDue,
            ReconcilePending: reconcilePending,
            ReconcileGeneration: dirty?.Generation ?? 0,
            ReconcileReason: dirty?.Reason);

        var retries = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // 每次尝试开头续租：退避等待可能已经吃掉大半个租约，
            // 拿着一个即将过期的租约去扫描等于把接管窗口白送给别人。
            if (lease is not null)
            {
                await lease.RenewAsync(ct).ConfigureAwait(false);
            }

            try
            {
                var result = await RunOnceAsync(task, journal, baseStore, context, lease, ct).ConfigureAwait(false);

                // 整轮真的跑完了（两侧都做过实际 IO）——这是唯一能宣告 Healthy 的证据。
                foreach (var tracker in availability.Values)
                {
                    tracker.OnIOSuccess();
                }

                // 补偿对账收口：删除权限按约定在**再下一轮**才恢复（这一轮仍然不删）。
                if (compensationPending)
                {
                    await CompensationMarker
                        .MarkRecoveredAsync(journal, task.TaskId, Now(), ct)
                        .ConfigureAwait(false);
                }

                // 审计状态落库（T2.6）：审计做过了就重新起算；没到期就只推进轮次计数。
                // 预览不算一轮：预览什么都没做，不该消耗「审计间隔」。
                if (auditDecision is not null && !_options.PreviewOnly)
                {
                    if (auditDue)
                    {
                        await AuditMarker
                            .MarkAuditPerformedAsync(
                                journal,
                                task.TaskId,
                                Now(),
                                auditState.RunsSinceLastAudit,
                                auditDecision!.Reason.ToString(),
                                ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await AuditMarker
                            .MarkDeferredAsync(
                                journal,
                                task.TaskId,
                                Now(),
                                auditState.RunsSinceLastAudit + 1,
                                ct)
                            .ConfigureAwait(false);
                    }
                }

                // 监控层置脏的收口（T3.4）：两侧都完整扫完 → 本轮的观察是权威的，
                // 「可能漏了变化」这件事已经消除，可以清掉标记。
                // 期间又来了新变化的话，比较并交换会失配 → 不清（宁可多一轮全量）。
                await TryClearDirtyAsync(context, result, ct).ConfigureAwait(false);

                return result with
                {
                    AvailabilityA = availability[SideA].Snapshot(),
                    AvailabilityB = availability[SideB].Snapshot(),
                    RetryAttempts = retries,
                    CompensationCleared = compensationPending,
                    AuditDue = auditDue,
                    AuditForced = result.AuditForced,
                    ReconcileRequired = context.ReconcilePending,
                    ReconcileForced = result.ReconcileForced,
                    StatePrune = pruneResult,
                };
            }
            catch (EndpointSideFailureException failure)
            {
                var plan = RecordFailure(availability, failure.Side, failure.Failure.Kind);

                if (plan is null || !plan.ShouldRetry)
                {
                    // 放弃这一轮之前，先把「断过线」这件事落进 journal：
                    // 下一轮读到它就不会因为「扫描恰好完整」而放行删除。
                    if (EndpointErrors.IsAvailabilityLoss(failure.Failure.Kind))
                    {
                        await CompensationMarker
                            .MarkLostAsync(journal, task.TaskId, failure.Side, failure.Failure.Kind, Now(), ct)
                            .ConfigureAwait(false);
                    }

                    // 预算用尽或永久失败：直接把端点错误抛给调用方（CLI 映射为退出码 6）。
                    //
                    // ★ 抛之前补上侧别：调用方（监控循环 / 自动同步）要靠它说清「是 A 还是 B 掉了」。
                    // 以前在里解包后侧别就丢了，于是 UI 只能说「等待端点恢复」而不敢指侧。
                    throw failure.Failure.WithSide(failure.Side);
                }

                retries++;
                await DelayAsync(plan.Delay, ct).ConfigureAwait(false);
            }
        }
    }

    private DateTimeOffset Now() => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>
    /// 状态目录瘦身（待办 #31）。
    ///
    /// 失败一律**不影响本轮同步**：它只是 housekeeping（ housekeeping 失败最多让状态目录
    /// 继续变大，不会让数据出错）。异常被吃掉，但会在返回的报告里留痕（Deleted / Failed）。
    /// </summary>
    private async Task<StatePruneResult?> PruneStateAsync(
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        if (_options.StatePrune is not { } options)
        {
            return null;
        }

        try
        {
            return await StateArtifactPruner
                .PruneAsync(options, journal, task.TaskId, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响正确性：旧产物还在，只是状态目录继续变大。
            return null;
        }
    }

    /// <summary>
    /// 清掉监控层的「需要对账」标记（T3.4）。
    ///
    /// 三个条件同时成立才清：
    /// <list type="number">
    /// <item>本轮开始时确实是脏的（没脏就没东西要清）；</item>
    /// <item>两侧扫描都**完整** —— 不完整的观察不能用来宣布「变化已经看过了」；</item>
    /// <item>比较并交换失配（期间又来了新变化）时**不清**。</item>
    /// </list>
    ///
    /// 清不掉（IO 失败）**不影响本轮结论**：标记还在 → 下一轮再全量一次而已。
    /// 把已经成功的同步变成失败才是真事故。
    /// </summary>
    private async Task<bool> TryClearDirtyAsync(
        RoundContext context,
        SyncRunResult result,
        CancellationToken ct)
    {
        if (!context.ReconcilePending || string.IsNullOrEmpty(_options.MonitorStatePath))
        {
            return false;
        }

        if (!result.ScanA.IsComplete || !result.ScanB.IsComplete)
        {
            return false;
        }

        try
        {
            return await DirtyFlag
                .ClearIfUnchangedAsync(_options.MonitorStatePath!, context.ReconcileGeneration, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>一轮编排的额外上下文（跨轮证据带来的限制）。</summary>
    /// <param name="ForceFullScan">是否强制全量扫描（不信任 checkpoint）。</param>
    /// <param name="CompensationPending">是否仍在补偿对账窗口内（禁止破坏性动作）。</param>
    /// <param name="AuditDue">本轮是否因周期对账到期而应该强制全量扫描（T2.6）。</param>
    /// <param name="ReconcilePending">本轮是否因监控层标记而必须强制全量扫描（T3.4）。</param>
    /// <param name="ReconcileGeneration">监控层标记的代数（清脏时做比较并交换）。</param>
    /// <param name="ReconcileReason">监控层置脏原因（可观测）。</param>
    private readonly record struct RoundContext(
        bool ForceFullScan,
        bool CompensationPending,
        bool AuditDue,
        bool ReconcilePending,
        long ReconcileGeneration,
        string? ReconcileReason);

    /// <summary>
    /// 记录一次端点失败并算出下一次重试计划。
    ///
    /// 返回 null 表示**不该重试**（路径局部错误：不让端点停摆，也不消耗退避预算）。
    /// </summary>
    private static RetryPlan? RecordFailure(
        IReadOnlyDictionary<string, EndpointAvailabilityTracker> trackers,
        string side,
        EndpointErrorKind kind)
    {
        var sides = side == UnknownSide ? new[] { SideA, SideB } : new[] { side };

        RetryPlan? plan = null;

        foreach (var name in sides)
        {
            var tracker = trackers[name];

            if (!tracker.OnIOFailure(kind))
            {
                continue;
            }

            plan = tracker.NextRetry();
        }

        return plan;
    }

    private EndpointAvailabilityTracker CreateTracker(string side) =>
        new(side, _options.Retry, _options.Clock, _options.JitterSample);

    private Task DelayAsync(TimeSpan delay, CancellationToken ct) =>
        _options.DelayStrategy is { } strategy
            ? strategy(delay, ct)
            : Task.Delay(delay, ct);

    /// <summary>
    /// 上报一次进度。
    ///
    /// **回调抛出的异常不许影响同步结论** —— 进度只是给人看的，
    /// 一个坏掉的 UI 回调不该把一次已经能成功的同步变成失败。
    /// </summary>
    private void Report(SyncProgressPhase phase, long completed, long total, string? detail)
    {
        if (_options.Progress is not { } progress)
        {
            return;
        }

        try
        {
            progress.Report(new SyncProgress
            {
                Phase = phase,
                Completed = completed,
                Total = total,
                Detail = detail,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // 回调坏了：忽略。进度丢一次不影响数据安全。
        }
    }

    /// <summary>
    /// 给计划器 / 执行器用的进度回调（自动带上阶段标记）。
    /// </summary>
    private IProgress<SyncProgress>? ProgressOf(SyncProgressPhase phase)
    {
        if (_options.Progress is not { } outer)
        {
            return null;
        }

        return new CallbackProgress(progress =>
        {
            try
            {
                outer.Report(progress with { Phase = phase });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // 同上：回调坏了不许影响同步。
            }
        });
    }

    /// <summary>
    /// 计算本轮观察指纹（仅在需要时算）。
    /// </summary>
    private async Task<string?> ComputeFingerprintAsync(ScanResult a, ScanResult b, CancellationToken ct)
    {
        if (!_options.ComputeObservationFingerprint && _options.ExpectedObservationFingerprint is null)
        {
            return null;
        }

        return await ObservationFingerprint.ComputeAsync(a, b, ct).ConfigureAwait(false);
    }

    /// <summary>把回调包成 <see cref="IProgress{T}"/>（避免用 <see cref="Progress{T}"/>：它会 post 到同步上下文）。</summary>
    private sealed class CallbackProgress(Action<SyncProgress> report) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => report(value);
    }

    private async Task<SyncRunResult> RunOnceAsync(
        SyncTask task,
        IStateStore journal,
        BaseStore? baseStore,
        RoundContext context,
        LeaseSession? lease,
        CancellationToken ct)
    {
        // 1. 启动序列：恢复 → 清理。恢复没收敛就整轮不启动。
        StartupSequenceReport? startup = null;
        if (_options.RunStartupSequence)
        {
            startup = await new StartupSequence(cleanupMarkerPath: _options.TempCleanupMarkerPath)
                .RunAsync(task, journal, baseStore, ct)
                .ConfigureAwait(false);

            if (!startup.CanStartMonitoring)
            {
                throw new RecoveryBlockedException(
                    "启动恢复未收敛（journal 损坏或存在需人工恢复的操作），本轮同步已停止。",
                    startup.Recovery);
            }
        }

        // 2. 两侧扫描。扫描器是同一个实例？不行：索引目录必须分离，
        //    否则两侧索引会互相覆盖（同名的 scan-<epoch>.idx 不冲突，但 checkpoint 是同一个 scan.ckpt）。
        //    因此每侧一个 Scanner，共享同一套有界参数。
        Report(SyncProgressPhase.Scanning, 0, 0, "扫描两侧");
        // 重命名识别（现场反馈）：用户只是把文件改了个名字，不应该在对端留下一个回收区副本。
        // 只在「两侧都支持稳定文件身份」时打开（其它端点退化成删除 + 新建，行为与以前一致）。
        var renameDetector = CreateRenameDetector(task);

        var (scanA, scanB) = await ScanBothAsync(task, context.ForceFullScan, renameDetector, ct).ConfigureAwait(false);

        // 2.5 观察指纹（T4.3 决策契约）：扫描之后、执行之前比对。
        //     这一步的位置是刻意的：**必须在任何写操作之前**，
        //     否则「预览已过期」就变成了「已经改了一半才说过期」。
        var fingerprint = await ComputeFingerprintAsync(scanA, scanB, ct).ConfigureAwait(false);

        if (_options.ExpectedObservationFingerprint is { Length: > 0 } expected
            && !string.Equals(expected, fingerprint ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            throw new PreviewExpiredException(
                "预览已过期：数据在预览之后发生了变化，请重新预览后再提交决策（本轮未做任何写操作）。",
                expected,
                fingerprint ?? string.Empty);
        }

        // 「一侧完整但空」保护（WORKLOG §34）：真实 NAS 上把 B 侧目标目录改名后，
        // 枚举「成功但为空」被当成「用户在 B 删了所有文件」，于是把 A 侧文件全删了。
        // 空侧可能是共享没挂上/子目录被移走/权限配错 —— 一律先停下来等人工确认。
        var emptySide = DetectEmptySide(scanA, scanB, task, _options.ConfirmEmptySide);
        var protectedSide = emptySide switch
        {
            "a" => "b",
            "b" => "a",
            _ => null,
        };

        // 3. 三方判定 → 计划。
        var comparison = _options.Scan.NameComparison;
        var baseIndexPath = baseStore is not null && File.Exists(baseStore.BasePath)
            ? baseStore.BasePath
            : null;

        Directory.CreateDirectory(_options.PlanDirectory);
        var planPath = Path.Combine(_options.PlanDirectory, $"plan-{Guid.NewGuid():N}.plan");
        var scanEpochId = scanA.Epoch.Id;

        // 不完整扫描：仍然生成计划（用户要看到「有哪些能做的」），但绝不产生删除。
        // 判定器本身已经保证「未知不产生删除」（CanDelete 要求两侧 Complete），
        // 这里不需要额外过滤，只需把可信度如实带进计划。
        // 判定器带上任务的排除规则（T4.5）：命中的路径在判定表里不存在。
        var reconciler = new Reconciler(_options.Reconcile with { Excludes = task.Excludes });

        // 连续永久失败已达阈值的路径：不再进计划（WORKLOG §21.3 遗留债）。
        var suppressed = LoadSuppressedKeys();
        // 补偿对账窗口内暂停一切删除：即使两侧扫描都完整，那份观察也建立在
        // 「刚恢复、数据可能还没全回来」的时刻上。被暂停的删除会进 AttentionPaths（可观测）。
        var planner = new Planner(_options.Planner with
        {
            SuppressedKeys = suppressed,
            SuppressDeletions = context.CompensationPending,
            SuppressDeletionsOnSide = protectedSide,
            Progress = ProgressOf(SyncProgressPhase.Planning),
        });

        Report(SyncProgressPhase.Planning, 0, 0, "生成计划");
        var plan = await planner.PlanAsync(
            RenameAdjusted(reconciler.ReconcileAsync(scanA, scanB, baseIndexPath, ct), renameDetector, ct),
            task,
            scanEpochId,
            planPath,
            ct).ConfigureAwait(false);

        // ★ 计划改写（改名就地搬移）：把「复制新路径 + 永久删旧路径」改成「目标端原地搬名」。
        //
        // 为什么在计划生成之后才做：判定流必须按路径前序序到达，而一对改名的
        // 「旧路径」与「新路径」哪个在前不确定 —— 在流里合成会破坏顺序。
        // 计划文件已经排好序，读两遍就能改写而不乱序。
        plan = await RewriteForMovesAsync(planPath, plan, ct).ConfigureAwait(false);

        if (_options.PreviewOnly)
        {
            return new SyncRunResult
            {
                ScanA = scanA,
                ScanB = scanB,
                PlanPath = planPath,
                Plan = plan,
                Execution = null,
                Startup = startup,
                AvailabilityA = Neutral(SideA),
                AvailabilityB = Neutral(SideB),
                DestructiveAllowed = IsDestructiveAllowed(scanA, scanB, context),
                ForcedFullScan = context.ForceFullScan,
                CompensationPending = context.CompensationPending,
                AuditDue = context.AuditDue,
                AuditForced = context.ForceFullScan && context.AuditDue,
                ReconcileRequired = context.ReconcilePending,
                ReconcileForced = context.ForceFullScan && context.ReconcilePending,
                ReconcileReason = context.ReconcileReason,
                ObservationFingerprint = fingerprint,
            };
        }

        // 4. 执行。基线只在「扫描完整」时才允许由执行器推进：
        //    不完整扫描下的执行即使成功，也不能把观察当成收敛证据写进 Base。
        var executor = new Executor(_options.Executor with
        {
            PermanentFailureLedgerPath =
                _options.PermanentFailureLedgerPath ?? _options.Executor.PermanentFailureLedgerPath,
            Progress = ProgressOf(SyncProgressPhase.Executing),
        });
        // 「一侧完整但空 / 对侧仍有内容」时必须停下来：本轮被拦下的删除就是证据。
        if (protectedSide is not null && plan.SuspendedDeleteCount > 0)
        {
            throw new EmptySideGuardException(
                $"{emptySide!.ToUpperInvariant()} 侧扫描完整但观察到 0 个条目，而本轮计划原本要删除 "
                + $"{plan.SuspendedDeleteCount} 项 —— 疑似共享未挂载、目标目录被移走或权限配错，"
                + "已拒绝执行（本轮不做任何删除）。若确认是远端被清空，请加 --confirm-empty-side 重跑。");
        }

        var destructiveAllowed = IsDestructiveAllowed(scanA, scanB, context);
        var baseStoreForRun = destructiveAllowed ? baseStore : null;

        // T2.4：**破坏性动作之前**复核租约仍属于本进程。
        // 复核点选在「计划已生成、即将执行」这一刻：扫描可能很久，期间租约可能过期并被
        // 别的客户端接管；那种情况下执行这份计划就是双写（F10）。
        // 复核失败直接抛，本轮一个文件都不动。
        if (lease is not null)
        {
            await lease.VerifyAsync(ct).ConfigureAwait(false);
        }

        ExecutionSummary execution;
        try
        {
            Report(SyncProgressPhase.Executing, 0, plan.ItemCount, "执行计划");
            execution = await executor
                .ExecuteAsync(task, planPath, journal, baseStoreForRun, ct)
                .ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            // 执行阶段抛出的端点级错误：归不到具体哪一侧（条目层失败是逐项收集，不会抛），
            // 因此两侧都记一笔（保守：宁可都当成可疑，也不漏判可用性）。
            throw new EndpointSideFailureException(UnknownSide, ex);
        }

        // ★ 轮次末尾：journal 收敛（内存优化 L1）。
        //
        // 为什么放在轮末而不是轮首：轮末 journal 本轮不再写入，压缩不与追加抢写锁；
        // 而且「一轮写完再收拾」正是 journal 增长的本源（一轮 +1.15 MB/万文件）。
        //
        // 失败处置：**只记诊断，不中断**（用户 2026-12-25 拍板）。
        // 收敛是维护动作，不是同步结果的一部分 —— 它坏了，这轮同步仍然是好的。
        var maintenance = await CompactJournalIfNeededAsync(task, journal, ct).ConfigureAwait(false);

        return new SyncRunResult
        {
            ScanA = scanA,
            ScanB = scanB,
            PlanPath = planPath,
            Plan = plan,
            Execution = execution,
            Startup = startup,
            AvailabilityA = Neutral(SideA),
            AvailabilityB = Neutral(SideB),
            DestructiveAllowed = destructiveAllowed,
            ForcedFullScan = context.ForceFullScan,
            CompensationPending = context.CompensationPending,
            AuditDue = context.AuditDue,
            AuditForced = context.ForceFullScan && context.AuditDue,
            ReconcileRequired = context.ReconcilePending,
            ReconcileForced = context.ForceFullScan && context.ReconcilePending,
            ReconcileReason = context.ReconcileReason,
            LeaseId = lease?.LeaseId,
            LeaseVerifiedBeforeExecution = lease is not null,
            ObservationFingerprint = fingerprint,
            JournalMaintenance = maintenance,
        };
    }

    /// <summary>
    /// 按阈值收敛 journal（内存优化 L1）。
    ///
    /// ### 失败处置：只记诊断，跳过
    ///
    /// 用户 2026-12-25 拍板：收敛失败**不得**中断同步。理由：
    /// 收敛只影响「journal 多大」，不影响「这轮同步对不对」；
    /// 把它变成硬失败，等于让一个维护动作把一次成功的同步打成失败。
    ///
    /// 因此这里捕获所有非致命异常（除 OOM / 栈溢出），
    /// 把原因写进 <see cref="JournalMaintenanceReport.Diagnostics"/>。
    /// </summary>
    private async Task<JournalMaintenanceReport> CompactJournalIfNeededAsync(
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var threshold = _options.JournalCompactThresholdBytes;
        if (threshold <= 0)
        {
            return new JournalMaintenanceReport { Supported = false };
        }

        try
        {
            var result = await journal.CompactIfNeededAsync(task.TaskId, threshold, ct).ConfigureAwait(false);

            return new JournalMaintenanceReport
            {
                Supported = result.Supported,
                Performed = result.Performed,
                BytesBefore = result.BytesBefore,
                BytesAfter = result.BytesAfter,
                RecordsBefore = result.RecordsBefore,
                RecordsAfter = result.RecordsAfter,
                UnresolvedOperations = result.UnresolvedOperations,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            return new JournalMaintenanceReport
            {
                Supported = true,
                Diagnostics = [$"journal 收敛失败（已跳过，不影响本轮同步结果）：{ex.Message}"],
            };
        }
    }

    /// <summary>
    /// 把计划里的「复制 + 删旧」改写成「原地搬名」，并把计数调回来。
    ///
    /// ### 计数为什么必须调
    ///
    /// 预览与审计报告里的数字是**用户看的承诺**：
    /// 「复制 N 项、删除 M 项」如果不改，就变成撒谎
    /// （实际搬了 1 项、少删了 1 项，报告却说复制了 1 项、删了 1 项）。
    /// 所以 CopyCount / DeleteCount / PermanentDeleteCount / ItemCount 都要扣掉被改写的数量。
    ///
    /// ### 改写失败怎么办
    ///
    /// 退回今天的「复制 + 永久删」——**不引入新的失败模式**（详案 §3）。
    /// 但必须把原因报出来：静默降级是不允许的。
    /// </summary>
    private static async Task<PlanSummary> RewriteForMovesAsync(
        string planPath,
        PlanSummary plan,
        CancellationToken ct)
    {
        RenameMoveRewriteResult rewrite;

        try
        {
            rewrite = await RenameMoveRewriter.RewriteAsync(planPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // 计划文件本身没被动过（改写是「先写临时文件、最后才替换」），
            // 所以直接用原计划执行 = 退回「复制 + 永久删」。
            return plan with
            {
                MoveCount = 0,
                DirectoryMoveCount = 0,
                MoveRewriteDiagnostic = $"改名就地搬移的计划改写失败，本轮退回「复制 + 永久删」：{ex.Message}",
            };
        }

        if (!rewrite.Changed)
        {
            return plan with { MoveCount = 0, DirectoryMoveCount = 0 };
        }

        return plan with
        {
            ItemCount = plan.ItemCount
                - rewrite.RemovedDeleteCount
                - rewrite.RemovedDirectoryDeleteCount
                - rewrite.RemovedCreateDirectoryCount
                - rewrite.CoalescedCopyCount
                + rewrite.DirectoryMoveCount,
            CopyCount = plan.CopyCount - rewrite.ConvertedCopyCount,
            DeleteCount = plan.DeleteCount - rewrite.RemovedDeleteCount,
            PermanentDeleteCount = plan.PermanentDeleteCount
                - rewrite.RemovedPermanentDeleteCount
                - rewrite.RemovedPermanentDirectoryDeleteCount,
            MoveCount = rewrite.MoveCount,
            DirectoryMoveCount = rewrite.DirectoryMoveCount,
            DirectoryDeleteCount = plan.DirectoryDeleteCount - rewrite.RemovedDirectoryDeleteCount,
        };
    }

    /// <summary>
    /// 本轮能否产生删除结论：两侧扫描完整 **且** 不在补偿对账窗口内。
    /// </summary>
    private static bool IsDestructiveAllowed(ScanResult a, ScanResult b, RoundContext context) =>
        !context.CompensationPending && a.IsComplete && b.IsComplete;

    private static EndpointAvailabilityReport Neutral(string side) =>
        new(
            side,
            EndpointAvailability.Healthy,
            ConsecutiveFailures: 0,
            LastFailure: null,
            SinceFirstFailure: TimeSpan.Zero,
            DestructiveAllowed: true,
            RequiresExplicitProbe: false,
            RejectedProbes: 0);

    /// <summary>端点标记：A 侧。</summary>
    private const string SideA = "a";

    /// <summary>端点标记：B 侧。</summary>
    private const string SideB = "b";

    /// <summary>归不到具体侧（例如执行阶段整体抛错）。</summary>
    private const string UnknownSide = "?";

    private static bool DestructiveAllowed(ScanResult a, ScanResult b) => a.IsComplete && b.IsComplete;

    /// <summary>
    /// 读连续永久失败台账，取出已达阈值的键集合。
    ///
    /// 台账读不出来时按“空台账”处理（多试几次总比把用户的路径判成需人工处理强）。
    /// </summary>
    private IReadOnlySet<string> LoadSuppressedKeys()
    {
        if (string.IsNullOrEmpty(_options.PermanentFailureLedgerPath))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var ledger = new PermanentFailureLedger(_options.PermanentFailureLedgerPath);
        return ledger.GetSuppressedKeys(_options.MaxConsecutivePermanentFailures);
    }

    /// <summary>
    /// 两侧扫描。每侧独立索引目录，避免 checkpoint 互相覆盖。
    /// </summary>
    /// <summary>
    /// 找出「完整但一个条目都没有」的远端侧；两侧都空、都不完整或都不远端时返回 null。
    ///
    /// 为什么只保护远端（SmbUnc）：
    /// <list type="bullet">
    /// <item>本地卷「枚举成功且为空」是可信的 —— 看不见数据时枚举会**失败**（会抛端点错误），
    /// 不会伪装成空目录；</item>
    /// <item>远端不是：共享没挂上、子目录被移走、权限配错、重定向器缓存，
    /// 都可能表现为「枚举成功但为空」（真实 NAS 实测，WORKLOG §34）。</item>
    /// </list>
    /// 只在一侧为空、另一侧有内容时才成立 —— 两侧都空是正常的「全删」，不需要保护。
    /// </summary>
    private static string? DetectEmptySide(ScanResult scanA, ScanResult scanB, SyncTask task, bool confirmEmptySide)
    {
        if (confirmEmptySide)
        {
            return null;
        }

        var aEmpty = IsRemote(task.EndpointA) && scanA.IsComplete && scanA.ObservedEntryCount == 0;
        var bEmpty = IsRemote(task.EndpointB) && scanB.IsComplete && scanB.ObservedEntryCount == 0;

        if (aEmpty && !bEmpty && scanB.ObservedEntryCount > 0)
        {
            return "a";
        }

        return bEmpty && !aEmpty && scanA.ObservedEntryCount > 0 ? "b" : null;
    }

    /// <summary>该端点是否是「看不见数据时可能伪装成空」的远端端点。</summary>
    private static bool IsRemote(IFileSystemEndpoint endpoint) =>
        endpoint.Descriptor.Kind == EndpointKind.SmbUnc;

    /// <summary>
    /// 要不要打开重命名 / 移动识别。
    ///
    /// ★ 2026-12-21 起不再要求「两侧都支持稳定文件身份」。
    ///
    /// 旧版的门槛是 <see cref="EndpointCapabilities.StableFileId"/> 两侧都满足，
    /// 理由是「只要有一侧认不出身份，它自己那一轮的改名就会变成删除 + 新建」。
    /// 那个理由在白名单式（必须取身份）的实现下成立，但现在 <see cref="RenameDetector"/>
    /// **有兩级判定**：身份优先，没有身份时用「长度 + 修改时间」的指纹兜底 ——
    /// 两个值本来就在扫描结果里，**零额外 I/O**，因此 NAS 端点也能用。
    ///
    /// 仍然无条件创建的原因：识别器自己会判断「有没有上一轮索引」、
    /// 「这一轮有没有候选」，没有候选时它就是一趟空跑。把门槛留在这里反而会让
    /// 「本地 + NAS」这种最常见的组合白失去优化。
    /// </summary>
    private static RenameDetector? CreateRenameDetector(SyncTask task) { _ = task; return new RenameDetector(); }

    /// <summary>
    /// 这一条判定里**哪一侧没看到这个路径**（= 可能是改名的起点）；不是「某侧缺少」就返回 null。
    ///
    /// 两侧都没看到（两侧都删了）不是改名：那就真的没人要这个文件了。
    /// </summary>
    private static string? RemovedSide(PathDecision decision)
    {
        // 目录删除（DeleteDirectoryOnA/B）也算：挪整个文件夹时判定层先给的是目录删除，
        // 而后才是目录里每个文件的删除。两个都要能看见，否则目录本身会走回收区。
        if (decision.Result.Decision is not (SyncDecision.DeleteOnA
            or SyncDecision.DeleteOnB
            or SyncDecision.DeleteDirectoryOnA
            or SyncDecision.DeleteDirectoryOnB))
        {
            return null;
        }

        var aMissing = decision.A is not { Exists: true };
        var bMissing = decision.B is not { Exists: true };

        if (aMissing == bMissing)
        {
            return null;
        }

        return aMissing ? SideA : SideB;
    }

    /// <summary>
    /// 把「改名 / 移动」从判定流里摘出来：旧路径不再丢弃副本，
    /// 只把对端那份旧副本**直接清理**（不进回收区）。
    ///
    /// ### 改动前后（2026-12-21 现场反馈）
    ///
    /// 旧版把旧路径改成 <c>DeleteBoth</c>（= 只清基线、**不动文件**）。
    /// 结果是：改名 / 挪目录后对端**同时留着新旧两份**，看起来像没清理干净。
    /// 新版保留原来的删除结论（<c>DeleteOnB</c> / <c>DeleteOnA</c>），
    /// 只打上 <see cref="MergeResult.IsRenameCleanup"/>，让计划层把它落到
    /// <c>DeletePermanent</c>：目标端那份直接删（不进回收区），
    /// 而 <c>ExecuteDeletePermanentAsync</c> 自带「审计先行」，因此不是无痕删除。
    ///
    /// ### 为什么仍是「只翻同一侧内部」
    ///
    /// 配对只发生在<b>单侧</b>（见 <see cref="RenameDetector"/>）：
    /// 旧路径消失的那一侧与旧索引同侧。
    ///
    /// ### 不处理的形状
    ///
    /// <list type="bullet">
    /// <item>真正的跨侧删除（用户在 A 删了文件）不受影响：那种情况没有「同一身份的新路径」；</item>
    /// <item>对端已经改过内容（<c>DeleteModifyConflict</c>）不进本流程：那要保留修改版让人判。</item>
    /// </list>
    /// </summary>
    private static async IAsyncEnumerable<PathDecision> RenameAdjusted(
        IAsyncEnumerable<PathDecision> decisions,
        RenameDetector? detector,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (detector is null)
        {
            await foreach (var decision in decisions.WithCancellation(ct).ConfigureAwait(false))
            {
                yield return decision;
            }

            yield break;
        }

        await foreach (var decision in decisions.WithCancellation(ct).ConfigureAwait(false))
        {
            var side = RemovedSide(decision);

            // 新路径的存在性不再单独校验：它来自**本轮**索引，
            // 而判定器给出的删除结论本身就要求该侧扫描完整（Reconciler 的 CanDelete 门）。
            if (side is null || !detector.TryGetRenamedTo(side, decision.Path, out var renamedTo))
            {
                // ★ 不是旧路径：那看看它是不是**某次改名的终点**（新路径）。
                //
                // 改名发生在**源侧**时，新路径在判定层是「CreateOnX」：
                //   CreateOnB → 改名发生在 A 侧（要把 A 的东西送到 B）；
                //   CreateOnA → 改名发生在 B 侧。
                // 补上 RenamedFrom 后，计划层才知道「这条新建其实是对端改名的终点」，
                // 可以把「复制 + 删旧副本」改成「原地搬名」（改名就地搬移）。
                //
                // 这里**只加线索、不改判定结论**：CreateOnB 仍然是 CreateOnB。
                if (decision.Result.Decision is SyncDecision.CreateOnB or SyncDecision.CreateOnA)
                {
                    var renameSide = decision.Result.Decision == SyncDecision.CreateOnB ? SideA : SideB;

                    if (detector.TryGetRenamedFrom(renameSide, decision.Path, out var renamedFrom, out var renamedFromKind))
                    {
                        yield return decision with
                        {
                            Result = decision.Result with
                            {
                                RenamedFrom = renamedFrom,
                                // 粒度线索（阶段 2 目录级搬移）：这一对是「文件改了个名字」
                                // 还是「整棵目录改了个名字」。计划层据此决定能不能合成一次目录改名。
                                RenamedFromKind = renamedFromKind,
                                Reason = $"本路径是「{renamedFrom.Value}」改名后的新位置（同一份文件换了名字）。",
                            },
                        };

                        continue;
                    }
                }

                yield return decision;
                continue;
            }

            // 这是改名 / 移动而不是删除：把标记打上，让计划层把「对端旧副本」
            // 落到 DeletePermanent（不进回收区）。
            //
            // 为什么不再改成 DeleteBoth：
            // DeleteBoth = 只清基段、**不动文件**。那样对端会永远留着旧名字
            // （实测：改名后 B 侧新旧两份同时在）。现场要的是「删掉、但别丢进回收区」，
            // 那正是 DeletePermanent + 审计先行。
            //
            // 注意：这里改的是 MergeResult（不是新建一个），因此 Decision / IsDestructive
            // 这些由判定器算出来的事实全部保留 —— 我们只追加「落到哪里」的意图。
            yield return decision with
            {
                Result = decision.Result with
                {
                    Reason = $"旧路径已改名为「{renamedTo.Value}」（同一份文件换了位置）：对端旧副本直接清理，不进回收区。",
                    IsRenameCleanup = true,
                },
            };
        }
    }

    private async Task<(ScanResult A, ScanResult B)> ScanBothAsync(
        SyncTask task,
        bool forceFullScan,
        RenameDetector? renameDetector,
        CancellationToken ct)
    {
        var options = _options.Scan;

        // ★ 排除规则在扫描层生效（T4.5）：扫描时就跳过被排除的路径（不算摘要、不枚举子树）。
        // 规则从**任务**取（与判定层同一份），两侧扫描用同一套规则。
        var effective = (forceFullScan ? options with { ResumeEnabled = false } : options) with
        {
            Excludes = task.Excludes,
        };

        // 重命名识别要对比「上一轮的扫描索引」。那个索引是在**扫描内部**（本轮开始写入之前）
        // 才被改名保留出来的 —— 所以这里**不能**提前去查它（那时它还不叫这个固定名字）。
        // 判断「有没有可比对象」放到扫完之后（见下面 previousA / previousB）。
        //
        // 代价：这一轮的续扫（checkpoint）必须在开重命名识别时关掉 —— 续扫会把旧索引合并/删除，
        // 保留出来的那份就不再是「上一轮的完整观察」。
        //
        // 取舍：断点续扫只省「同一轮里的重复工作」，用户感知不到；而回收区里凭空多出的那份旧版本
        // 是每改一次名字就多一个，必须消除。因此默认开重命名识别。
        if (renameDetector is not null)
        {
            effective = effective with { ResumeEnabled = false };
        }

        var scannerA = new Scanner(effective with
        {
            IndexDirectory = Path.Combine(options.IndexDirectory, SideA),
            SpillDirectory = Path.Combine(options.SpillDirectory, "a"),
        });

        var scannerB = new Scanner(effective with
        {
            IndexDirectory = Path.Combine(options.IndexDirectory, SideB),
            SpillDirectory = Path.Combine(options.SpillDirectory, SideB),
        });

        // ★ 「上一轮索引」必须在**扫描之前**取走。
        //
        // 扫描器跑完会把**本轮**索引复制成 previous/previous.idx（给下一轮用）。
        // 如果等扫描结束再去找，拿到的就是「刚被覆盖成本轮」的那一份 —— 它与 current 完全相同，
        // 配不出任何改名，于是每一轮都退化成删除 + 新建（实测就是这个坑：单跑绿、连跑红）。
        // 这里先把它复制成一份只属于本轮的快照，扫描结束再用快照对比。
        var previousA = renameDetector is null ? null : SnapshotPreviousIndex(options.IndexDirectory, SideA);
        var previousB = renameDetector is null ? null : SnapshotPreviousIndex(options.IndexDirectory, SideB);

        try
        {
            var a = await ScanSideAsync(SideA, scannerA, task.EndpointA, ct).ConfigureAwait(false);
            var b = await ScanSideAsync(SideB, scannerB, task.EndpointB, ct).ConfigureAwait(false);

            // 重命名识别：扫完立刻做，结论交给判定层。
            // 任何一侧失败都**不能**拖垮本轮同步：认不出重命名 = 退化成删除 + 新建（多一份回收区副本），
            // 方向安全；而因为认重命名失败让整轮同步失败，才是真正的事故。
            if (renameDetector is not null)
            {
                await DetectRenamesAsync(renameDetector, task.EndpointA, SideA, a, previousA, ct).ConfigureAwait(false);
                await DetectRenamesAsync(renameDetector, task.EndpointB, SideB, b, previousB, ct).ConfigureAwait(false);
            }

            return (a, b);
        }
        finally
        {
            if (previousA is not null)
            {
                Scanner.SafeDelete(previousA);
            }

            if (previousB is not null)
            {
                Scanner.SafeDelete(previousB);
            }
        }
    }

    /// <summary>
    /// 把「上一轮索引」复制成一份只属于本轮的快照，返回快照路径（没有上一轮时返回 null）。
    ///
    /// 为什么必须复制：扫描器跑完会用**本轮**索引覆盖 <c>previous/previous.idx</c>，
    /// 扫描之后再读就拿到「本轮自己」，配不出任何改名。
    /// </summary>
    private static string? SnapshotPreviousIndex(string indexDirectory, string side)
    {
        var source = Path.Combine(
            indexDirectory,
            side,
            Scanner.PreviousIndexDirectoryName,
            Scanner.PreviousIndexFileName);

        if (!File.Exists(source))
        {
            return null;
        }

        var snapshot = Path.Combine(Path.GetTempPath(), $"filesync-previous-{Guid.NewGuid():N}.idx");

        try
        {
            File.Copy(source, snapshot, overwrite: true);
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 复制不出来就等于没有可比对象：本轮不认重命名（退化成删除 + 新建，方向安全）。
            Scanner.SafeDelete(snapshot);
            return null;
        }
    }

    private async Task DetectRenamesAsync(
        RenameDetector detector,
        IFileSystemEndpoint endpoint,
        string side,
        ScanResult scan,
        string? previousIndex,
        CancellationToken ct)
    {


        if (previousIndex is null || scan.IndexPath is null)
        {
            return;
        }

        try
        {
            await detector
                .DetectAsync(endpoint, side, scan.IndexPath, previousIndex, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or InvalidDataException
                                      or NotSupportedException)
        {
            // 读不懂旧索引 / 端点取不到身份：本轮不认重命名（退化成删除 + 新建）。
        }
    }

    /// <summary>
    /// 扫一侧，并把端点级错误打上「哪一侧」的标记（外层重试需要知道该记谁的账）。
    /// </summary>
    private static async Task<ScanResult> ScanSideAsync(
        string side,
        Scanner scanner,
        IFileSystemEndpoint endpoint,
        CancellationToken ct)
    {
        try
        {
            return await scanner.ScanAsync(endpoint, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            throw new EndpointSideFailureException(side, ex);
        }
    }
}

/// <summary>
/// 带端点标记的端点级失败（引擎内部用）。
///
/// 存在的理由：重试预算要记在具体某一侧头上，而 <see cref="EndpointException"/> 不知道自己是哪一侧。
/// 这个包装只在引擎内部传播，向外抛时一律解包回原始的 <see cref="EndpointException"/>（调用方的语义不变）。
/// </summary>
internal sealed class EndpointSideFailureException : Exception
{
    public EndpointSideFailureException(string side, EndpointException failure)
        : base(failure.Message, failure)
    {
        Side = side;
    }

    /// <summary>哪一侧（"a" / "b"，或 "?" 表示归不到具体侧）。</summary>
    public string Side { get; }

    /// <summary>原始的端点异常。</summary>
    public EndpointException Failure => (EndpointException)InnerException!;
}

/// <summary>
/// 启动恢复未收敛（journal 损坏 / 需要人工恢复）时抛出的阻断异常。
///
/// 这不是「失败」，而是「明确拒绝继续」：继续跑会用半个状态去生成计划，
/// 从而把一次崩溃放大成数据损失。
/// </summary>
public sealed class RecoveryBlockedException : Exception
{
    public RecoveryBlockedException(string message, RecoveryReport report)
        : base(message)
    {
        Report = report;
    }

    /// <summary>恢复报告（供 CLI / UI 展示具体需要人工处理什么）。</summary>
    public RecoveryReport Report { get; }
}
