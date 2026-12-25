using System.Text.Json.Serialization;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;

namespace FileSync.Abstractions.Ipc;

/// <summary>
/// 一条同步任务的**完整配置**（精简 UI 的配置读写契约）。
///
/// 与 <see cref="TaskSettings"/> 的区别：设置页只碰排除规则，这里把任务配置的
/// 全部字段摆出来 —— 精简后的 UI 只做两件事：配置同步任务、看配置的日志与完成项。
///
/// 写入仍然一律走 Host 校验（<c>TaskValidation</c>）与任务仓库的原子写：
/// UI 只负责收集字段，**不自己判断配置合不合法**，也不直接碰 <c>tasks.json</c>。
/// </summary>
public sealed record TaskConfig
{
    /// <summary>任务 id；为空表示新建（Host 会按名称生成）。</summary>
    public string TaskId { get; init; } = string.Empty;

    /// <summary>任务显示名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>A 端同步 root。</summary>
    public string RootA { get; init; } = string.Empty;

    /// <summary>B 端同步 root。</summary>
    public string RootB { get; init; } = string.Empty;

    /// <summary>同步方向；默认双向对等。</summary>
    public SyncDirection Direction { get; init; } = SyncDirection.TwoWay;

    /// <summary>冲突策略；默认 KeepBoth。</summary>
    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.KeepBoth;

    /// <summary>A 侧删除落点策略。</summary>
    public DeleteMode DeleteModeA { get; init; } = DeleteMode.Recycle;

    /// <summary>B 侧删除落点策略。</summary>
    public DeleteMode DeleteModeB { get; init; } = DeleteMode.Recycle;

    /// <summary>是否显式承认不可恢复删除。</summary>
    public bool AcknowledgeUnrecoverableDeletes { get; init; }

    /// <summary>A 侧端点数据目录（回收区 / 隔离区所在）；空 = 回落到任务数据目录。</summary>
    public string? StateRootA { get; init; }

    /// <summary>B 侧端点数据目录。</summary>
    public string? StateRootB { get; init; }

    /// <summary>
    /// A 侧回收区保留策略（字节上限 / 保留天数 / 单轮清理条数）。
    ///
    /// 空 = 用默认值（2 GB / 120 天 / 1000 条）。**逐侧各一份**。
    /// </summary>
    public RecycleCleanupPolicy? RecycleCleanupA { get; init; }

    /// <summary>B 侧回收区保留策略；语义同 <see cref="RecycleCleanupA"/>。</summary>
    public RecycleCleanupPolicy? RecycleCleanupB { get; init; }

    /// <summary>
    /// 任务状态目录瘦身策略（总量上限 / 年龄门槛 / 单轮文件数）。
    ///
    /// 空 = 用默认值（4 GB / 10 分钟 / 200 个文件）。任务级一份（不逐侧）。
    /// </summary>
    public StateDirectoryPolicy? StateDirectory { get; init; }

    /// <summary>
    /// journal 自动收敛阈值（MB）；<c>null</c> = 未配置（引擎默认 8 MB），<c>0</c> = 显式关闭。
    /// 往返这一字段的理由：UI 侧没有这个输入项，但 <c>task add</c> 配的值不能在
    /// 「UI 改一次配置」时被悄悄抹回默认（同 <c>AutoSync</c> 的往返纪律）。
    /// </summary>
    public long? JournalCompactThresholdMb { get; init; }

    /// <summary>
    /// 审计报告保留策略（份数上限 / 保留天数）。
    ///
    /// 空 = 用默认值（30 份 / 90 天）。任务级一份（报告落在任务数据目录的 <c>reports/</c>，不逐侧）。
    /// </summary>
    public AuditReportRetentionPolicy? AuditReportRetention { get; init; }

    /// <summary>传输并发上限。</summary>
    public int MaxTransferConcurrency { get; init; } = 1;

    /// <summary>周期对账间隔文本（<c>24h</c> / <c>90m</c> / <c>7d</c>）；空 = 不启用。</summary>
    public string? AuditIntervalText { get; init; }

    /// <summary>距上次审计最多允许跑多少轮；null = 默认 24。</summary>
    public int? AuditMaxRuns { get; init; }

    /// <summary>A 侧凭据目标名（只有目标名，没有密钥）。</summary>
    public string? CredentialTargetA { get; init; }

    /// <summary>B 侧凭据目标名。</summary>
    public string? CredentialTargetB { get; init; }

    /// <summary>多客户端任务租约开关。</summary>
    public bool Lease { get; init; }

    /// <summary>
    /// 是否加入常驻自动同步（#40）。
    ///
    /// ★ <c>bool?</c> 三态：<c>null</c> = 老任务（按开启处理），
    /// <c>true</c>/<c>false</c> = 用户显式选择。与 <c>TaskDefinition.AutoSync</c> 语义完全一致。
    /// </summary>
    public bool? AutoSync { get; init; }

    /// <summary>
    /// 自动同步的**生效值**（<c>AutoSync ?? true</c>）。
    /// 配置页的勾选框读这个，而不是读可能为 <c>null</c> 的原始字段。
    /// </summary>
    [JsonIgnore]
    public bool AutoSyncEffective => AutoSync ?? true;

    /// <summary>排除规则（原始写法，按写入顺序）。</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];
}

/// <summary>请求读取一条任务的完整配置。</summary>
public sealed record GetTaskConfigRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetTaskConfig";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
}

/// <summary>任务配置应答。</summary>
public sealed record GetTaskConfigResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetTaskConfig";

    /// <summary>配置。</summary>
    public TaskConfig? Config { get; init; }
}

/// <summary>请求新增或更新一条任务配置。</summary>
public sealed record SaveTaskConfigRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "SaveTaskConfig";

    /// <summary>要保存的配置（<see cref="TaskConfig.TaskId"/> 为空 = 新建）。</summary>
    public required TaskConfig Config { get; init; }
}

/// <summary>保存任务配置的应答。</summary>
public sealed record SaveTaskConfigResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "SaveTaskConfig";

    /// <summary>Host 认可并落盘后的完整配置（UI 显示的永远是这一份）。</summary>
    public TaskConfig? Config { get; init; }

    /// <summary>这次是新建（true）还是更新（false）。</summary>
    public bool Created { get; init; }
}

/// <summary>请求删除一条任务配置（**只删配置，不删同步目录与状态数据**）。</summary>
public sealed record DeleteTaskRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "DeleteTask";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
}

/// <summary>删除任务配置的应答。</summary>
public sealed record DeleteTaskResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "DeleteTask";

    /// <summary>被删除的任务 id。</summary>
    public string? TaskId { get; init; }

    /// <summary>人话说明（写清只删了配置）。</summary>
    public string? Message { get; init; }
}
