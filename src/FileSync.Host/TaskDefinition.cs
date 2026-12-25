using System.Text.Json.Serialization;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;

namespace FileSync.Host;

/// <summary>
/// 可序列化的任务定义 —— CLI 与磁盘之间唯一的形态。
///
/// 为什么不让 CLI 直接用 <c>FileSync.Engine.Model.SyncTask</c>：
/// 那个类型持有两个活的 <c>IFileSystemEndpoint</c> 实例，**不可序列化**，
/// 而且把「用户配置」和「运行时对象」混在一起会让任务仓库没法落盘。
/// 因此这里定义一份纯数据的定义，由 CLI 负责把它装配成运行时的 <c>SyncTask</c>。
/// </summary>
public sealed record TaskDefinition
{
    /// <summary>任务唯一标识（大小写不敏感比较）。</summary>
    public required string TaskId { get; init; }

    /// <summary>任务显示名。</summary>
    public required string Name { get; init; }

    /// <summary>A 端同步 root（绝对路径）。</summary>
    public required string RootA { get; init; }

    /// <summary>B 端同步 root（绝对路径）。</summary>
    public required string RootB { get; init; }

    /// <summary>同步方向；默认双向对等。</summary>
    public SyncDirection Direction { get; init; } = SyncDirection.TwoWay;

    /// <summary>冲突策略；默认 KeepBoth（已确认的产品决策，不得改默认值）。</summary>
    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.KeepBoth;

    /// <summary>A 侧删除落点策略；默认回收区（可恢复）。</summary>
    public DeleteMode DeleteModeA { get; init; } = DeleteMode.Recycle;

    /// <summary>B 侧删除落点策略；默认回收区（可恢复）。</summary>
    public DeleteMode DeleteModeB { get; init; } = DeleteMode.Recycle;

    /// <summary>
    /// 是否显式承认「不可恢复的删除」。
    ///
    /// 任一侧配置为 <see cref="DeleteMode.Permanent"/> 时，这个字段必须为 true，
    /// 否则配置校验失败（退出码 3）。理由：永久删除没有第二道防线可退，
    /// 只能靠用户在配置那一刻明确知道自己在做什么。
    /// </summary>
    public bool AcknowledgeUnrecoverableDeletes { get; init; }

    /// <summary>
    /// A 侧端点数据目录（回收区 / 隔离区所在）；为空时回落到任务数据目录。
    ///
    /// 为什么要逐侧配置：回收区的「移入」是 <c>File.Move</c>，
    /// **同卷才是原子改名**，跨卷会退化成复制 + 删除。NAS 一侧的回收区必须落在
    /// 该 NAS 的同一个共享里，否则删除就不是可恢复的事务动作（真实 NAS 实测，WORKLOG §34）。
    /// 同时它不得与同步 root 重叠（F15）。
    /// </summary>
    public string? StateRootA { get; init; }

    /// <summary>B 侧端点数据目录；语义同 <see cref="StateRootA"/>。</summary>
    public string? StateRootB { get; init; }

    /// <summary>
    /// A 侧回收区保留策略（字节上限 / 保留天数 / 单轮清理条数）。
    ///
    /// 为空时用默认值（2 GB / 120 天 / 1000 条）。**逐侧各一份**：
    /// 两个端点可能落在不同的卷（本地盘 vs NAS 共享），容量占用互不相干。
    /// </summary>
    public RecycleCleanupPolicy? RecycleCleanupA { get; init; }

    /// <summary>B 侧回收区保留策略；语义同 <see cref="RecycleCleanupA"/>。</summary>
    public RecycleCleanupPolicy? RecycleCleanupB { get; init; }

    /// <summary>
    /// 任务状态目录瘦身策略（总量上限 / 「不在用中」年龄门槛 / 单次清理文件数上限）。
    ///
    /// 为空时用默认值（4 GB / 10 分钟 / 200 个文件）。**任务级一份**（不逐侧）：
    /// 状态目录是每任务一个（<c>&lt;数据根&gt;/tasks/&lt;task-id&gt;</c>），
    /// 与两个端点各自的回收区不是一回事。
    ///
    /// ★ 这个字段**只决定「删多少」**，不决定「删什么」：
    /// 只删本工具自己生成的命名、只删不在用中的、删了写审计 —— 三条纪律不随配置放宽。
    /// </summary>
    public StateDirectoryPolicy? StateDirectory { get; init; }

    /// <summary>
    /// journal 自动收敛阈值（MB）；<c>null</c> = 未配置（引擎默认 8 MB），<c>0</c> = 显式关闭。
    /// 与 <c>bool? AutoSync</c> 同一模式：缺省值表达「老任务按默认走」，不升 schema、不写迁移器。
    /// </summary>
    public long? JournalCompactThresholdMb { get; init; }

    /// <summary>
    /// 审计报告保留策略（份数上限 / 保留天数）。
    ///
    /// 为空时用默认值（30 份 / 90 天）。**任务级一份**：审计报告落在
    /// <c>&lt;任务数据目录&gt;/reports/</c>，每个任务一个目录。
    ///
    /// ★ 这两个阈值只决定「删多少」，不决定「删什么」：
    /// 只删本工具自己产出的 <c>audit-*.md</c>、删前先落 journal 审计记录
    /// （<c>AuditReportPurged</c>）—— 两条纪律不随配置放宽。
    /// </summary>
    public AuditReportRetentionPolicy? AuditReportRetention { get; init; }

    /// <summary>
    /// 旧版字段（保留只为识别与拒绝）。
    ///
    /// 历史上 <c>--no-recycle</c> 会写 <c>false</c>，但引擎从未读过它 ——
    /// 也就是说它**从未生效**：配置成 false 的任务照样往回收区删。
    /// 现在改为逐侧显式策略（<see cref="DeleteModeA"/> / <see cref="DeleteModeB"/>）；
    /// 读到 true 视为等价默认值照常加载，读到 false 一律拒绝（退出码 3），
    /// 绝不允许「配置了但不生效」静默延续。
    /// </summary>
    public bool? UseRecycleBin { get; init; }

    /// <summary>单次运行的传输并发上限；默认 1。</summary>
    public int MaxTransferConcurrency { get; init; } = 1;

    /// <summary>
    /// 周期对账间隔（T2.6），以 <see cref="TimeSpan.Ticks"/> 保存；null = **不启用**。
    ///
    /// 为什么存 Ticks 而不是文本：文本要再解析一次，「<c>24h</c> 存下来、读出来解析失败」
    /// 会让配置静默失效 —— 正是这个项目最不能接受的那种错。
    /// 可读文本另存 <see cref="AuditIntervalText"/>，只用于展示。
    /// </summary>
    public long? AuditIntervalTicks { get; init; }

    /// <summary>周期对账间隔的原始文本（<c>24h</c> / <c>90m</c> / <c>7d</c>），只用于展示与回显。</summary>
    public string? AuditIntervalText { get; init; }

    /// <summary>
    /// 距上次审计最多允许跑多少轮（T2.6）；null = 用默认值（24）。
    ///
    /// 只有给了 <see cref="AuditIntervalTicks"/> 才可能非 null：
    /// 「只给轮数不给间隔」是用法错误（没有周期就没有审计）。
    /// </summary>
    public int? AuditMaxRuns { get; init; }

    /// <summary>
    /// A 侧的凭据目标名（**只有目标名，没有密钥**）。
    ///
    /// 形如 <c>FileSync:\\server\share</c>：它指向 Windows 凭据管理器里的一条记录，
    /// 密钥本身存在凭据管理器（按用户加密），**永远不进任务定义、不进日志、不进错误消息**。
    ///
    /// 为空 = 不指定凭据：访问远端时用当前登录用户的凭据（与之前行为一致）。
    /// </summary>
    public string? CredentialTargetA { get; init; }

    /// <summary>B 侧的凭据目标名（语义同 <see cref="CredentialTargetA"/>）。</summary>
    public string? CredentialTargetB { get; init; }

    /// <summary>
    /// 多客户端任务租约开关（T2.4 Host 侧开关）。
    ///
    /// true：这个任务允许被多个客户端（多台机器/多个进程）共用同一份任务数据 ——
    /// 每一轮同步前先抢 <c>&lt;任务数据目录&gt;/lease.json</c>，抢不到就**整轮不启动**
    /// （一个字节都不读写）；破坏性动作前还要复核持有者仍是自己。
    ///
    /// false（默认）：单客户端模式，行为与以前完全一样。
    ///
    /// 注意：只有两侧端点能力探测都报告了 <c>ReliableLease</c> 才允许开启；
    /// 能力不成立时运行时明确拒绝（退出码 3）并告知，**不得假装互斥**。
    /// </summary>
    public bool Lease { get; init; }

    /// <summary>
    /// 是否加入常驻自动同步。
    ///
    /// ★ <b>必须是 <c>bool?</c> 而不能是 <c>bool</c></b>：
    /// 字段缺失（升级前的老任务）必须能与「用户显式关掉」区分开。
    /// 用 <c>bool</c> 的话反序列化会把缺失当成 <c>false</c>，
    /// 结果就是「升级后老任务仍然不会自动同步」—— 直接违背产品决策
    /// （默认开，且老任务也要自动同步）。
    ///
    /// <c>null</c> = 老任务，按下开处理（见 <see cref="AutoSyncEffective"/>）。
    /// <c>true</c> / <c>false</c> = 用户显式选择。
    ///
    /// 为什么不升 <c>schemaVersion</c>：升版就得写迁移器，
    /// 而迁移器本身是新的故障面（写一半失败 = 任务清单全丢），
    /// 还会推翻 <c>docs/已知限制.md</c> 里「程序不会自动迁移」那句承诺。
    /// </summary>
    public bool? AutoSync { get; init; }

    /// <summary>
    /// 自动同步的**实际生效值**：显式配置优先，字段缺失（老任务）视为开启。
    ///
    /// 读代码时请用这个属性而不是直接读 <see cref="AutoSync"/>，
    /// 否则把 <c>null</c> 当 <c>false</c> 用，就等于把老任务的自动同步静默关掉了。
    ///
    /// <c>[JsonIgnore]</c>：它是**派生值**，不是配置。
    /// 不标的话 <c>tasks.json</c> 里会多出一个 <c>autoSyncEffective</c> 字段，
    /// 下次加载时还会被当配置读进来 —— 两个字段各说一套，迟早出歧义。
    /// </summary>
    [JsonIgnore]
    public bool AutoSyncEffective => AutoSync ?? true;

    /// <summary>
    /// 自动同步在「无变化时」的周期对账间隔，以 <see cref="TimeSpan.Ticks"/> 保存；
    /// null = 用默认值（15 分钟，<c>MonitorLoopOptions.Interval</c>）。
    ///
    /// 变化触发的实时轮次不受这个值影响（那是 1 秒轮询脏标记）。
    /// </summary>
    public long? AutoSyncIntervalTicks { get; init; }

    /// <summary>
    /// 预留字段：排除规则（过滤功能**尚未实现**，见任务计划 T4.5）。
    ///
    /// CLI **不接受写入**（<c>task add --exclude</c> 直接返回退出码 2），
    /// 这里保留字段只为让以后的 schema 版本能平滑扩展。
    ///
    /// 为什么不「先存着以后再说」：静默存下一条不生效的 exclude，
    /// 用户会以为 <c>node_modules</c> 已经被排掉、实际全量同步 ——
    /// 这是数据事故级的坑。项目硬约束是「任何无实测支撑的能力按最保守处理」。
    /// 读到这个字段非空的任务，一律按配置校验失败（退出码 3）拒绝运行。
    /// </summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];
}
