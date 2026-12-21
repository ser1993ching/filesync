using FileSync.Abstractions.Tasks;

namespace FileSync.Abstractions.Ipc;

/// <summary>
/// UI → Host 命令基类。UI 只能经 Host/IPC 发命令，不得直接改基线或文件。
/// </summary>
public abstract record IpcRequest
{
    public abstract string Kind { get; }
}

/// <summary>Host → UI 响应基类。</summary>
public abstract record IpcResponse
{
    public abstract string Kind { get; }

    public bool Ok { get; init; } = true;

    public string? Error { get; init; }
}

/// <summary>Host → UI 事件基类（如任务状态变化）。</summary>
public abstract record IpcEvent
{
    public abstract string Kind { get; }
}

/// <summary>任务摘要（列表页使用，分页返回）。</summary>
public sealed record TaskSummary
{
    public required string TaskId { get; init; }

    public required string Name { get; init; }

    public required string RootA { get; init; }

    public required string RootB { get; init; }

    public required SyncDirection Direction { get; init; }

    public required ConflictPolicy ConflictPolicy { get; init; }

    public required TaskRunState State { get; init; }

    /// <summary>最近一次完整扫描时间；从未完成过完整扫描为 null。</summary>
    public DateTimeOffset? LastCompleteScanAtUtc { get; init; }

    /// <summary>最近一次扫描完整性。</summary>
    public ObservationConfidence LastScanIntegrity { get; init; } = ObservationConfidence.Unknown;

    public int PendingConflicts { get; init; }

    public int PendingRecoveryItems { get; init; }

    /// <summary>当前租约持有者与到期时间（不含凭据）。</summary>
    public string? LeaseOwner { get; init; }

    public DateTimeOffset? LeaseExpiresAtUtc { get; init; }

    /// <summary>
    /// 任务配置里自动同步是否开着（<c>AutoSync ?? true</c>，老任务缺省为开）。
    /// </summary>
    public bool AutoSyncEnabled { get; init; }

    /// <summary>
    /// 自动同步循环的运行状态：<c>running</c> / <c>stopped</c> / <c>over-limit</c>；
    /// 未启用或本 Host 没装配循环管理器为 null。
    ///
    /// 跟 <see cref="AutoSyncEnabled"/> 分开的理由：配置说「应该跑」，
    /// 状态说「真的在跑 / 为什么没跑」。两者不一致时用户最需要看到原因。
    /// </summary>
    public string? AutoSyncState { get; init; }

    /// <summary>自动同步没在跑的原因（状态为 stopped / over-limit 时）。</summary>
    public string? AutoSyncReason { get; init; }

    /// <summary>
    /// 端点不可达的开始时间（null = 端点正常）。
    ///
    /// 有它才能说「等待端点恢复（已等 2 小时）」——
    /// 退避后的模式很安静，安静到用户可能忘了这个任务已经几小时没同步。
    /// </summary>
    public DateTimeOffset? AutoSyncWaitingSinceUtc { get; init; }

    /// <summary>
    /// 正在等的**是哪一侧**（<c>"a"</c> / <c>"b"</c>）；端点正常或不知道时为 null。
    ///
    /// ★ 用户真正想知道的是「我的 NAS 断了还是本地盘掉了」——
    /// 只说「等待端点恢复」等于没说。而 <c>null</c> 表示**不知道**，
    /// 界面必须显示成「端点」而不是猜一个侧（猜错比不说更糟）。
    /// </summary>
    public string? AutoSyncWaitingSide { get; init; }

    /// <summary>
    /// 等待期间的错误原文（含 Win32 码，例如「找不到网络路径」(53)）。
    /// 端点正常时为 null。
    /// </summary>
    public string? AutoSyncWaitingError { get; init; }

    /// <summary>
    /// 本任务当前生效的变化提示源类别（如 <c>fsw</c> / <c>smb-cn</c>）；无源为 null。
    ///
    /// 这是**能力上报**，不是保证：源存在只意味着「能早一点知道变了」，
    /// 更不意味着「没收到提示就等于没变」。UI 只能把它当信息展示，不得据此推断同步已完成。
    /// </summary>
    public string? ChangeNotificationSource { get; init; }

    /// <summary>
    /// 该变化提示源是否可信。**当前实现下恒为 false**（FSW 与 SMB CN 都会丢事件），
    /// 保留该字段是为了让 UI 能如实呈现「本任务只是有提示，不是有保证」。
    /// </summary>
    public bool ChangeNotificationReliable { get; init; }
}

/// <summary>分页结果。</summary>
public sealed record PagedResult<T>
{
    public required IReadOnlyList<T> Items { get; init; }

    public required int TotalCount { get; init; }

    public required int Offset { get; init; }

    public required int Limit { get; init; }
}

/// <summary>请求分页列出任务。</summary>
public sealed record ListTasksRequest : IpcRequest
{
    public override string Kind => "ListTasks";

    public int Offset { get; init; }

    public int Limit { get; init; } = 50;
}

/// <summary>任务列表响应。</summary>
public sealed record ListTasksResponse : IpcResponse
{
    public override string Kind => "ListTasks";

    public PagedResult<TaskSummary> Page { get; init; } = new() { Items = [], TotalCount = 0, Offset = 0, Limit = 0 };
}

/// <summary>请求关闭 Host。</summary>
public sealed record GetTaskStatusRequest : IpcRequest
{
    public override string Kind => "GetTaskStatus";

    public required string TaskId { get; init; }
}

/// <summary>任务状态响应。</summary>
public sealed record GetTaskStatusResponse : IpcResponse
{
    public override string Kind => "GetTaskStatus";

    public TaskSummary? Task { get; init; }
}

/// <summary>请求关闭 Host。</summary>
public sealed record ShutdownRequest : IpcRequest
{
    public override string Kind => "Shutdown";
}

/// <summary>关闭响应。</summary>
public sealed record ShutdownResponse : IpcResponse
{
    public override string Kind => "Shutdown";
}

/// <summary>任务状态变化事件。</summary>
public sealed record TaskStateChangedEvent : IpcEvent
{
    public override string Kind => "TaskStateChanged";

    public required TaskSummary Task { get; init; }
}

/// <summary>
/// UI 与 Host 之间的桥接契约。实现可基于命名管道或其他本地 IPC 传输。
/// </summary>
public interface IHostBridge
{
    ValueTask<IpcResponse> SendAsync(IpcRequest request, CancellationToken ct);

    /// <summary>流式事件。UI 只读展示，不得据此直接写文件。</summary>
    IAsyncEnumerable<IpcEvent> Events(CancellationToken ct);
}
