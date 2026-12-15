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

/// <summary>请求启动一次同步。</summary>
public sealed record StartSyncRequest : IpcRequest
{
    public override string Kind => "StartSync";

    public required string TaskId { get; init; }

    /// <summary>首次同步只做只读清点预览时为 true。</summary>
    public bool PreviewOnly { get; init; }
}

/// <summary>启动同步响应。</summary>
public sealed record StartSyncResponse : IpcResponse
{
    public override string Kind => "StartSync";

    public bool Accepted { get; init; }
}

/// <summary>请求任务状态快照。</summary>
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
