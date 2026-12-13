using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Engine.Availability;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Reconcile;
using FileSync.Engine.Recovery;
using FileSync.Engine.Scan;
using FileSync.Engine.State;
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

    /// <summary>本轮是否因为上一轮断线而强制全量扫描（不信任任何 checkpoint / 已完成子树）。</summary>
    public bool ForcedFullScan { get; init; }

    /// <summary>本轮是否因上一轮断线而继续禁止破坏性动作（补偿对账尚未收口）。</summary>
    public bool CompensationPending { get; init; }

    /// <summary>本轮是否收口了上一轮留下的可用性丢失（健康扫描完成；删除权限在再下一轮恢复）。</summary>
    public bool CompensationCleared { get; init; }

    /// <summary>
    /// 本轮是否真的推进了基线。
    ///
    /// 只有「扫描完整 + 计划非空 + 执行成功且没有失败项」才推进；
    /// 不完整扫描**绝不**推进基线（测试策略 §1.2 性质 3、架构 §6 验收重点 6）。
    /// </summary>
    public bool BaseAdvanced => Execution?.BaseAdvanced == true;

    /// <summary>预览模式。</summary>
    public bool IsPreview => Execution is null;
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

        var context = new RoundContext(ForceFullScan: compensationPending, CompensationPending: compensationPending);

        var retries = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var result = await RunOnceAsync(task, journal, baseStore, context, ct).ConfigureAwait(false);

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

                return result with
                {
                    AvailabilityA = availability[SideA].Snapshot(),
                    AvailabilityB = availability[SideB].Snapshot(),
                    RetryAttempts = retries,
                    CompensationCleared = compensationPending,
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
                    throw failure.Failure;
                }

                retries++;
                await DelayAsync(plan.Delay, ct).ConfigureAwait(false);
            }
        }
    }

    private DateTimeOffset Now() => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>一轮编排的额外上下文（跨轮证据带来的限制）。</summary>
    /// <param name="ForceFullScan">是否强制全量扫描（不信任 checkpoint）。</param>
    /// <param name="CompensationPending">是否仍在补偿对账窗口内（禁止破坏性动作）。</param>
    private readonly record struct RoundContext(bool ForceFullScan, bool CompensationPending);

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

    private async Task<SyncRunResult> RunOnceAsync(
        SyncTask task,
        IStateStore journal,
        BaseStore? baseStore,
        RoundContext context,
        CancellationToken ct)
    {
        // 1. 启动序列：恢复 → 清理。恢复没收敛就整轮不启动。
        StartupSequenceReport? startup = null;
        if (_options.RunStartupSequence)
        {
            startup = await new StartupSequence()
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
        var (scanA, scanB) = await ScanBothAsync(task, context.ForceFullScan, ct).ConfigureAwait(false);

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
        var reconciler = new Reconciler(_options.Reconcile);

        // 连续永久失败已达阈值的路径：不再进计划（WORKLOG §21.3 遗留债）。
        var suppressed = LoadSuppressedKeys();
        // 补偿对账窗口内暂停一切删除：即使两侧扫描都完整，那份观察也建立在
        // 「刚恢复、数据可能还没全回来」的时刻上。被暂停的删除会进 AttentionPaths（可观测）。
        var planner = new Planner(_options.Planner with
        {
            SuppressedKeys = suppressed,
            SuppressDeletions = context.CompensationPending,
        });

        var plan = await planner.PlanAsync(
            reconciler.ReconcileAsync(scanA, scanB, baseIndexPath, ct),
            task,
            scanEpochId,
            planPath,
            ct).ConfigureAwait(false);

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
            };
        }

        // 4. 执行。基线只在「扫描完整」时才允许由执行器推进：
        //    不完整扫描下的执行即使成功，也不能把观察当成收敛证据写进 Base。
        var executor = new Executor(_options.Executor with
        {
            PermanentFailureLedgerPath =
                _options.PermanentFailureLedgerPath ?? _options.Executor.PermanentFailureLedgerPath,
        });
        var destructiveAllowed = IsDestructiveAllowed(scanA, scanB, context);
        var baseStoreForRun = destructiveAllowed ? baseStore : null;

        ExecutionSummary execution;
        try
        {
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
    private async Task<(ScanResult A, ScanResult B)> ScanBothAsync(
        SyncTask task,
        bool forceFullScan,
        CancellationToken ct)
    {
        var options = _options.Scan;

        // 补偿对账窗口内强制全量扫描：上一轮断过线，checkpoint 里的「已完成子树」
        // 来自一个不可信的时刻，不能拿它当「这些子树没变」的证据。
        var effective = forceFullScan ? options with { ResumeEnabled = false } : options;

        var scannerA = new Scanner(effective with
        {
            IndexDirectory = Path.Combine(options.IndexDirectory, "a"),
            SpillDirectory = Path.Combine(options.SpillDirectory, "a"),
        });

        var scannerB = new Scanner(effective with
        {
            IndexDirectory = Path.Combine(options.IndexDirectory, "b"),
            SpillDirectory = Path.Combine(options.SpillDirectory, "b"),
        });

        var a = await ScanSideAsync(SideA, scannerA, task.EndpointA, ct).ConfigureAwait(false);
        var b = await ScanSideAsync(SideB, scannerB, task.EndpointB, ct).ConfigureAwait(false);

        return (a, b);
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
