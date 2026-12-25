using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Reconcile;
using FileSync.Engine.Scan;
using FileSync.Engine.State;
using FileSync.Storage.Cleanup;
using FileSync.Storage.Journal;
using FileSync.Storage.Layout;
using FileSync.Storage.Snapshots;

namespace FileSync.Engine.Sync;

/// <summary>
/// 一个同步任务的运行时装配（T1.9 / T1.13 共用）。
///
/// 作用：把「任务数据目录」一次性翻译成扫描目录、计划目录、journal、基线与回收区，
/// 并在装配时执行**数据目录不与同步 root 重叠**的硬校验（F15）。
///
/// 为什么必须集中在这里：数据目录一旦落在同步 root 内，扫描器会把自己的索引与 checkpoint
/// 当成用户文件同步出去（v3 低内存存储与扫描架构 §2.1）。这条校验散落在各处调用点必然会被漏掉，
/// 因此装配是唯一入口，校验就在装配里。
/// </summary>
public sealed class TaskWorkspace : IDisposable
{
    private readonly SnapshotStore _snapshots;
    private readonly JournalStateStore _journal;

    private TaskWorkspace(
        StateLayout layout,
        BaseStore baseStore,
        JournalStateStore journal,
        SnapshotStore snapshots,
        RecycleCleanupPolicy recycleCleanupA,
        RecycleCleanupPolicy recycleCleanupB,
        StateDirectoryPolicy stateDirectory,
        long? journalCompactThresholdMb)
    {
        Layout = layout;
        BaseStore = baseStore;
        _journal = journal;
        _snapshots = snapshots;
        RecycleCleanupA = recycleCleanupA;
        RecycleCleanupB = recycleCleanupB;
        StateDirectory = stateDirectory;
        JournalCompactThresholdMb = journalCompactThresholdMb;
    }

    /// <summary>A 侧回收区保留策略（来自任务定义，逐侧各一份）。</summary>
    public RecycleCleanupPolicy RecycleCleanupA { get; }

    /// <summary>B 侧回收区保留策略（来自任务定义，逐侧各一份）。</summary>
    public RecycleCleanupPolicy RecycleCleanupB { get; }

    /// <summary>
    /// 任务状态目录瘦身策略（来自任务定义）。
    ///
    /// 任务级一份：状态目录是每任务一个（<c>&lt;数据根&gt;/tasks/&lt;task-id&gt;</c>），
    /// 不逐侧。
    /// </summary>
    public StateDirectoryPolicy StateDirectory { get; }

    /// <summary>
    /// journal 自动收敛阈值（MB；<c>null</c> = 未配置，用引擎默认 8 MB；0 = 显式关闭）。
    /// 来自任务定义（Q2 定稿，WORKLOG §151.9）。
    /// </summary>
    public long? JournalCompactThresholdMb { get; }

    /// <summary>任务数据布局（数据根、扫描目录、计划目录等）。</summary>
    public StateLayout Layout { get; }

    /// <summary>基线存储。</summary>
    public BaseStore BaseStore { get; }

    /// <summary>状态 journal（恢复判定与操作审计都要用）。</summary>
    public JournalStateStore Journal => _journal;

    /// <summary>计划文件目录。</summary>
    public string PlanDirectory => Path.Combine(Layout.DataRoot, "plans");

    /// <summary>取舍日志目录。</summary>
    public string LogsDirectory => Layout.LogsDirectory;

    /// <summary>
    /// 装配一个任务的运行时。
    /// </summary>
    /// <param name="dataRoot">任务数据目录（必须在所有同步 root 之外）。</param>
    /// <param name="task">同步任务。</param>
    /// <exception cref="InvalidOperationException">数据目录与任一同步 root 重叠（F15）。</exception>
    public static TaskWorkspace Create(string dataRoot, SyncTask task)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        ArgumentNullException.ThrowIfNull(task);

        // F15：数据目录误放在同步 root 内必须拒绝运行。
        // 两个方向都查：数据在 root 内 → 扫描会把状态当用户文件；
        // root 在数据内 → 清理/回收会误伤用户目录。
        foreach (var endpoint in new[] { task.EndpointA, task.EndpointB })
        {
            var root = endpoint.Descriptor.CanonicalRootPath;
            if (!string.IsNullOrEmpty(root) && StateRootGuard.IsOverlapping(dataRoot, root))
            {
                throw new InvalidOperationException(
                    $"任务数据目录「{Path.GetFullPath(dataRoot)}」与同步 root「{Path.GetFullPath(root)}」重叠，拒绝运行（F15）。");
            }
        }

        var layout = new StateLayout { DataRoot = Path.GetFullPath(dataRoot) };

        Directory.CreateDirectory(layout.DataRoot);
        Directory.CreateDirectory(layout.ScanDirectory);
        Directory.CreateDirectory(layout.ScanSpillDirectory);
        Directory.CreateDirectory(layout.JournalDirectory);
        Directory.CreateDirectory(layout.OperationsDirectory);
        Directory.CreateDirectory(layout.LogsDirectory);
        Directory.CreateDirectory(layout.MonitorDirectory);
        Directory.CreateDirectory(Path.Combine(layout.DataRoot, "plans"));

        var comparison = ComparisonOf(task);
        var snapshots = new SnapshotStore(layout);
        var journal = new JournalStateStore(Path.Combine(layout.JournalDirectory, "state.log"), snapshots);
        var baseStore = new BaseStore(Path.Combine(layout.SnapshotDirectory, "base.idx"), comparison);

        return new TaskWorkspace(layout, baseStore, journal, snapshots, task.RecycleCleanupA, task.RecycleCleanupB, task.StateDirectory, task.JournalCompactThresholdMb)
        {
            Comparison = comparison,
        };
    }

    /// <summary>
    /// 生成本任务的同步引擎配置。
    ///
    /// 名称比较规则取「任一端区分大小写 → 区分；否则不区分」：两侧索引必须同一规则，
    /// 否则 merge-walk 会把 compare-key 相同的两个路径当成两条（WORKLOG 坑 #17）。
    /// </summary>
    public SyncEngineOptions BuildEngineOptions(
        bool previewOnly = false,
        bool runStartupSequence = true,
        ExecutionOptions? executor = null,
        RetryBackoffOptions? retry = null,
        bool confirmEmptySide = false,
        FileSync.Engine.Audit.AuditScheduleOptions? audit = null,
        LeaseWiring? lease = null)
    {
        var comparison = Comparison;

        return new SyncEngineOptions
        {
            ConfirmEmptySide = confirmEmptySide,

            // 周期对账（T2.6）：null = 不启用（默认）。判定逻辑在引擎，何时开启由 Host 决定。
            Audit = audit,
            Scan = new ScanOptions
            {
                IndexDirectory = Layout.ScanDirectory,
                SpillDirectory = Layout.ScanSpillDirectory,

                // 同步必须算完整指纹：计划器要求「源端带完整指纹」才允许复制，
                // 缺少指纹就只能在两端都改过时判 Unknown（v3 同步引擎 §4：
                // 「已变」必须由完整指纹证明，Metadata/Quick 不足以判定）。
                // 计算是流式分块的，不会把文件读进内存（实验七：内存与文件数无关）。
                ComputeDigests = true,

                // SyncEngine 会再给两侧各套一层 "a"/"b" 子目录：
                // 否则两侧共用一个 scan.ckpt，续扫会拿着 A 的断点去接 B。
                NameComparison = comparison,
            },
            Reconcile = new ReconcileOptions { NameComparison = comparison },
            Planner = new PlannerOptions(),

            // 回收区策略**来自任务**（逐侧）：调用方注入的 ExecutorOptions 不覆盖它，
            // 否则「UI 显示的策略」与「引擎实际执行的策略」会分家。
            Executor = (executor ?? new ExecutionOptions()) with
            {
                RecycleCleanupA = RecycleCleanupA,
                RecycleCleanupB = RecycleCleanupB,
            },
            RunStartupSequence = runStartupSequence,
            PreviewOnly = previewOnly,
            PlanDirectory = PlanDirectory,

            // 连续永久失败台账：同一键连续永久失败 3 次后，该路径不再进计划
            // （WORKLOG §21.3 遗留债）。
            PermanentFailureLedgerPath = Layout.FailureLedgerPath,

            // 阶段 3 T3.4：监控层置脏的标记文件。引擎每轮开头读它：
            // 脏 → 本轮强制全量扫描（不复用 checkpoint）。
            // 文件不存在 = 从来没脏过 = 行为与以前完全一样（默认不变）。
            MonitorStatePath = Layout.MonitorStatePath,

            // 临时文件清理完成标记（L0 收尾 §156）：稳态跳过全树清理的依据。
            TempCleanupMarkerPath = Layout.TempCleanupMarkerPath,

            // 端点不可达的退避重试（T2.3）。测试需要注入「不真的等待」的策略时，从这里传。
            Retry = retry ?? RetryBackoffOptions.Default,

            // 多客户端任务租约（T2.4 Host 侧开关）：null = 不接管（默认，单客户端）。
            Lease = lease,

            // 任务状态目录瘦身（待办 #31）：每轮开头删掉上一轮遗留的扫描索引，
            // 并在总量超上限（默认 4 GB）时按最旧继续清理自己生成的产物。
            // 数据根就是本任务的数据目录 —— 清理只认本工具自己的命名，不碰别的。
            //
            // 三个阀（总量上限 / 年龄门槛 / 单轮文件数）**来自任务定义**（待办 #32）：
            // 调用方注入的选项不覆盖它们，否则「status 显示的阈值」与
            // 「引擎实际用的阈值」会分家。
            StatePrune = StatePruneOptions.FromPolicy(Layout.DataRoot, StateDirectory),

            // journal 自动收敛阈值（Q2 定稿 8 MB）：任务级可配（task add --journal-compact-mb），
            // 0 = 显式关闭。来自任务定义，调用方注入不覆盖 —— 与 StatePrune 同一条纪律。
            JournalCompactThresholdBytes = JournalCompactThresholdMb is { } compactMb
                ? checked(compactMb * 1024L * 1024L)
                : SyncEngineOptions.DefaultJournalCompactThresholdBytes,
        };
    }

    /// <summary>任务级的名称比较规则（与基线、扫描、判定三者必须一致）。</summary>
    public StringComparison Comparison { get; private init; } = StringComparison.OrdinalIgnoreCase;

    /// <summary>任务级的名称比较规则：任一端区分大小写 → 区分。</summary>
    public static StringComparison ComparisonOf(SyncTask task)
    {
        ArgumentNullException.ThrowIfNull(task);

        var a = task.EndpointA.Descriptor.Comparison.IsCaseSensitive;
        var b = task.EndpointB.Descriptor.Comparison.IsCaseSensitive;

        return a || b ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    /// <summary>打开 journal（幂等）。</summary>
    public Task InitializeAsync(CancellationToken ct) => _journal.InitializeAsync(ct).AsTask();

    public void Dispose() => _journal.Dispose();
}
