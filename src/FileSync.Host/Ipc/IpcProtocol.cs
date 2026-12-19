using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FileSync.Abstractions.Ipc;

namespace FileSync.Host.Ipc;

/// <summary>
/// IPC 的线上格式：**一行一个 JSON 对象**（换行分隔，不带长度前缀）。
///
/// ### 为什么是行分隔 JSON 而不是二进制帧
///
/// ① UI 侧是个自绘小 exe，用 <c>ReadFile</c> + 手写拼接就能读懂一行；
/// ② 排障时直接 <c>type</c> 管道输出 / 抓包就能看，不需要解码器；
/// ③ 规范已经定了这个形状（<c>docs/UI方案-自绘低内存.md</c> §3），改它要先改规范。
///
/// 代价是「一行可能很长」，所以读入侧必须有硬上限（见 <see cref="SessionHost"/>）。
///
/// ### 字段名 camelCase、枚举写字符串、中文不转义
///
/// 与 CLI 的 <see cref="FileSync.Host.JsonEnvelope"/> 保持同一套习惯：两边都是「人也要能读」的 JSON。
/// </remarks>
public static class IpcProtocol
{
    /// <summary>线上格式版本；语义变化时 +1。</summary>
    /// <remarks>
    /// v2：新增首次同步三段式的命令（<c>StartPreview</c> / <c>GetRunProgress</c> /
    /// <c>GetPreviewPage</c> / <c>StartSync</c>）。v1 的命令与字段一个没动，
    /// 所以旧 UI 连新 Host 仍然能用（只是用不了新功能）。
    /// v3：新增回收区命令（<c>ListRecycle</c> / <c>GetRecycleEntry</c> / <c>RestoreRecycleEntry</c>）。
    /// 同样是**只加不改**：v1/v2 的命令与字段一个没动。
    /// v4：新增精简 UI 的配置读写与完成项命令（<c>GetTaskConfig</c> / <c>SaveTaskConfig</c> /
    /// <c>DeleteTask</c> / <c>ListCompletedItems</c>）。同样是只加不改。
    /// </remarks>
    public const int SchemaVersion = 4;

    /// <summary>
    /// 序列化选项（单行、不缩进）。
    ///
    /// 生产代码不走这里，而是直接用源生成上下文的 <c>JsonTypeInfo</c>（见 <see cref="Serialize(IpcResponse)"/>）；
    /// 这个实例主要给测试与 <c>JsonNode.ToJsonString</c> 用，其解析器只包含源生成上下文（无反射）。
    /// </summary>
    public static readonly JsonSerializerOptions Options = new(IpcJsonContext.Relaxed.Options!)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(HostIpcJsonContext.Relaxed, IpcJsonContext.Relaxed),
    };

    /// <summary>把应答序列化成一行（不含换行符；由写方补）。</summary>
    public static string Serialize(IpcResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.Serialize(response, Resolve(response.GetType()));
    }

    /// <summary>把请求序列化成一行（不含换行符；测试与事件推送用）。</summary>
    public static string Serialize(IpcRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.Serialize(request, Resolve(request.GetType()));
    }

    /// <summary>
    /// 按运行时类型取源生成的元数据。
    ///
    /// IPC 契约是抽象基类 + 具体记录（按声明类型序列化会丢派生字段），
    /// 所以先按运行时类型查到已登记的 <c>JsonTypeInfo</c> 再序列化 —— 全程不靠反射。
    /// </summary>
    private static JsonTypeInfo Resolve(Type type) =>
        HostIpcJsonContext.Relaxed.GetTypeInfo(type)
        ?? IpcJsonContext.Relaxed.GetTypeInfo(type)
        ?? throw new InvalidOperationException($"类型没有登记到 IPC 的 JSON 源生成上下文：{type.FullName}");
}

/// <summary>
/// 线上请求的信封。
///
/// 为什么不直接反序列化成 <see cref="IpcRequest"/>：它是抽象 record，<c>System.Text.Json</c>
/// 不会自己按 <c>kind</c> 分派到具体类型（要写多态转换器，而且把「有哪些命令」的知识
/// 塞进契约层）。这里用一个小小的 DTO 只取信封字段，再在 <see cref="ToRequest"/> 里
/// 显式分派 —— 「不认识 kind」成为一个**显式分支**，而不是反序列化异常。
/// </summary>
public sealed record IpcRequestEnvelope
{
    /// <summary>命令名（<c>ListTasks</c> / <c>GetTaskStatus</c> / <c>Shutdown</c>）。</summary>
    public string? Kind { get; init; }

    /// <summary>分页起点。</summary>
    public int? Offset { get; init; }

    /// <summary>分页大小。</summary>
    public int? Limit { get; init; }

    /// <summary>任务 id（<c>GetTaskStatus</c> 用）。</summary>
    public string? TaskId { get; init; }

    /// <summary>运行号（<c>GetRunProgress</c> / <c>GetPreviewPage</c> 用）。</summary>
    public string? RunId { get; init; }

    /// <summary>预览运行号（<c>StartSync</c> 用：决策必须基于某次预览）。</summary>
    public string? PreviewRunId { get; init; }

    /// <summary>观察指纹（<c>StartSync</c> 用；Host 执行前会重新扫描并比对）。</summary>
    public string? Fingerprint { get; init; }

    /// <summary>策略名（<c>StartSync</c> 用；字符串，避免枚举名变更影响线上协议）。</summary>
    public string? Decision { get; init; }

    /// <summary>日志文件名（<c>GetLogTail</c> 用；**纯文件名**，含目录一律拒绝）。</summary>
    public string? FileName { get; init; }

    /// <summary>行数（<c>GetLogTail</c> 用）。</summary>
    public int? Lines { get; init; }

    /// <summary>排除规则写法（<c>AddExcludeRule</c> / <c>RemoveExcludeRule</c> 用）。</summary>
    public string? Pattern { get; init; }
    /// <summary>所属侧（回收区命令用：<c>a</c> / <c>b</c>）。</summary>
    public string? Side { get; init; }

    /// <summary>回收区路径（回收区命令用；相对回收根，形如 <c>20260102/op-1/x.txt</c>）。</summary>
    public string? RecyclePath { get; init; }

    /// <summary>还原目标（回收区还原用；相对该侧同步 root）。</summary>
    public string? TargetPath { get; init; }

    /// <summary>完整任务配置（<c>SaveTaskConfig</c> 用）。</summary>
    public TaskConfig? Config { get; init; }

    /// <summary>
    /// 转成具体请求。
    /// </summary>
    /// <returns>成功返回请求对象；<paramref name="error"/> 非空时返回 null 且错误可读。</returns>
    public IpcRequest? ToRequest(out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(Kind))
        {
            error = "请求缺少 kind 字段。";
            return null;
        }

        switch (Kind)
        {
            case "ListTasks":
                if (Offset is { } offset && offset < 0)
                {
                    error = $"offset 不能为负（收到 {offset}）。";
                    return null;
                }

                if (Limit is { } limit && limit <= 0)
                {
                    error = $"limit 必须为正整数（收到 {limit}）。";
                    return null;
                }

                if (Limit is { } tooLarge && tooLarge > PagedTaskQuery.MaxLimit)
                {
                    // 提前在协议层挡一次：让错误在「参数」这一层就说得清楚，
                    // 而不是让查询层抛出后由通用错误分支兜住（那样消息里只有一个数字）。
                    error = $"limit 超过上限 {PagedTaskQuery.MaxLimit}（收到 {tooLarge}）。";
                    return null;
                }

                return new ListTasksRequest
                {
                    Offset = Offset ?? 0,
                    Limit = Limit ?? PagedTaskQuery.DefaultLimit,
                };

            case "GetTaskStatus":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "GetTaskStatus 需要 taskId。";
                    return null;
                }

                return new GetTaskStatusRequest { TaskId = TaskId };

            case "Shutdown":
                return new ShutdownRequest();

            case "StartPreview":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "StartPreview 需要 taskId。";
                    return null;
                }

                return new StartPreviewRequest { TaskId = TaskId };

            case "GetRunProgress":
                if (string.IsNullOrWhiteSpace(RunId))
                {
                    error = "GetRunProgress 需要 runId。";
                    return null;
                }

                return new GetRunProgressRequest { RunId = RunId };

            case "GetPreviewPage":
                if (string.IsNullOrWhiteSpace(RunId))
                {
                    error = "GetPreviewPage 需要 runId。";
                    return null;
                }

                if (Offset is { } pageOffset && pageOffset < 0)
                {
                    error = $"offset 不能为负（收到 {pageOffset}）。";
                    return null;
                }

                if (Limit is { } pageLimit && pageLimit <= 0)
                {
                    error = $"limit 必须为正整数（收到 {pageLimit}）。";
                    return null;
                }

                if (Limit is { } tooBig && tooBig > PagedTaskQuery.MaxLimit)
                {
                    error = $"limit 超过上限 {PagedTaskQuery.MaxLimit}（收到 {tooBig}）。";
                    return null;
                }

                return new GetPreviewPageRequest
                {
                    RunId = RunId,
                    Offset = Offset ?? 0,
                    Limit = Limit ?? PagedTaskQuery.DefaultLimit,
                };

            case "StartSync":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "StartSync 需要 taskId。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(PreviewRunId))
                {
                    error = "StartSync 需要 previewRunId（决策必须基于某次预览）。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(Fingerprint))
                {
                    error = "StartSync 需要 fingerprint（预览给出的观察指纹）。";
                    return null;
                }

                if (!TryParseDecision(Decision, out var decision))
                {
                    error = $"StartSync 的 decision 无法识别（收到 '{Decision}'）。"
                        + "支持：KeepBoth / PreferA / PreferB / NewOnly / Skip。";
                    return null;
                }

                return new StartSyncRequest
                {
                    TaskId = TaskId,
                    PreviewRunId = PreviewRunId,
                    Fingerprint = Fingerprint,
                    Decision = decision,
                };

            case "ListConflicts":
                if (string.IsNullOrWhiteSpace(RunId))
                {
                    error = "ListConflicts 需要 runId。";
                    return null;
                }

                if (Offset is { } conflictOffset && conflictOffset < 0)
                {
                    error = $"offset 不能为负（收到 {conflictOffset}）。";
                    return null;
                }

                if (Limit is { } conflictLimit && conflictLimit <= 0)
                {
                    error = $"limit 必须为正整数（收到 {conflictLimit}）。";
                    return null;
                }

                if (Limit is { } conflictTooLarge && conflictTooLarge > PagedTaskQuery.MaxLimit)
                {
                    error = $"limit 超过上限 {PagedTaskQuery.MaxLimit}（收到 {conflictTooLarge}）。";
                    return null;
                }

                return new ListConflictsRequest
                {
                    RunId = RunId,
                    Offset = Offset ?? 0,
                    Limit = Limit ?? PagedTaskQuery.DefaultLimit,
                };

            case "GetRecovery":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "GetRecovery 需要 taskId。";
                    return null;
                }

                if (Offset is { } recoveryOffset && recoveryOffset < 0)
                {
                    error = $"offset 不能为负（收到 {recoveryOffset}）。";
                    return null;
                }

                if (Limit is { } recoveryLimit && recoveryLimit <= 0)
                {
                    error = $"limit 必须为正整数（收到 {recoveryLimit}）。";
                    return null;
                }

                if (Limit is { } recoveryTooLarge && recoveryTooLarge > PagedTaskQuery.MaxLimit)
                {
                    error = $"limit 超过上限 {PagedTaskQuery.MaxLimit}（收到 {recoveryTooLarge}）。";
                    return null;
                }

                return new GetRecoveryRequest
                {
                    TaskId = TaskId,
                    Offset = Offset ?? 0,
                    Limit = Limit ?? PagedTaskQuery.DefaultLimit,
                };

            case "RunRecovery":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "RunRecovery 需要 taskId。";
                    return null;
                }

                return new RunRecoveryRequest { TaskId = TaskId };

            case "ListLogs":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "ListLogs 需要 taskId。";
                    return null;
                }

                return new ListLogsRequest { TaskId = TaskId };

            case "GetLogTail":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "GetLogTail 需要 taskId。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(FileName))
                {
                    error = "GetLogTail 需要 fileName。";
                    return null;
                }

                if (Lines is { } tailLines && tailLines <= 0)
                {
                    error = $"lines 必须为正整数（收到 {tailLines}）。";
                    return null;
                }

                return new GetLogTailRequest
                {
                    TaskId = TaskId,
                    FileName = FileName,
                    Lines = Lines ?? 200,
                };

            case "GetTaskSettings":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "GetTaskSettings 需要 taskId。";
                    return null;
                }

                return new GetTaskSettingsRequest { TaskId = TaskId };

            case "AddExcludeRule":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "AddExcludeRule 需要 taskId。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(Pattern))
                {
                    error = "AddExcludeRule 需要 pattern。";
                    return null;
                }

                return new AddExcludeRuleRequest { TaskId = TaskId, Pattern = Pattern };

            case "RemoveExcludeRule":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "RemoveExcludeRule 需要 taskId。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(Pattern))
                {
                    error = "RemoveExcludeRule 需要 pattern。";
                    return null;
                }

                return new RemoveExcludeRuleRequest { TaskId = TaskId, Pattern = Pattern };
            case "ListRecycle":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "ListRecycle 需要 taskId。";
                    return null;
                }

                if (Side is not null && !IsValidSide(Side))
                {
                    error = $"ListRecycle 的 side 只能是 a 或 b（收到 '{Side}'）。";
                    return null;
                }

                if (Offset is { } recycleOffset && recycleOffset < 0)
                {
                    error = $"offset 不能为负（收到 {recycleOffset}）。";
                    return null;
                }

                if (Limit is { } recycleLimit && recycleLimit <= 0)
                {
                    error = $"limit 必须为正整数（收到 {recycleLimit}）。";
                    return null;
                }

                if (Limit is { } recycleTooLarge && recycleTooLarge > PagedTaskQuery.MaxLimit)
                {
                    error = $"limit 超过上限 {PagedTaskQuery.MaxLimit}（收到 {recycleTooLarge}）。";
                    return null;
                }

                return new ListRecycleRequest
                {
                    TaskId = TaskId,
                    Side = Side,
                    Offset = Offset ?? 0,
                    Limit = Limit ?? PagedTaskQuery.DefaultLimit,
                };

            case "GetRecycleEntry":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "GetRecycleEntry 需要 taskId。";
                    return null;
                }

                if (!IsValidSide(Side))
                {
                    error = $"GetRecycleEntry 需要 side（a 或 b，收到 '{Side}'）。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(RecyclePath))
                {
                    error = "GetRecycleEntry 需要 recyclePath。";
                    return null;
                }

                return new GetRecycleEntryRequest
                {
                    TaskId = TaskId,
                    Side = Side!,
                    RecyclePath = RecyclePath,
                };

            case "RestoreRecycleEntry":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "RestoreRecycleEntry 需要 taskId。";
                    return null;
                }

                if (!IsValidSide(Side))
                {
                    error = $"RestoreRecycleEntry 需要 side（a 或 b，收到 '{Side}'）。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(RecyclePath))
                {
                    error = "RestoreRecycleEntry 需要 recyclePath。";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(TargetPath))
                {
                    // ★ 没有默认目标：宁可拒绕回「恢复到根目录」，也不在这里悄悄兜底。
                    error = "RestoreRecycleEntry 需要 targetPath（界面默认给的是**推定目标**，用户可改）。";
                    return null;
                }

                return new RestoreRecycleEntryRequest
                {
                    TaskId = TaskId,
                    Side = Side!,
                    RecyclePath = RecyclePath,
                    TargetPath = TargetPath,
                };

            case "GetTaskConfig":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "GetTaskConfig 需要 taskId。";
                    return null;
                }

                return new GetTaskConfigRequest { TaskId = TaskId };

            case "SaveTaskConfig":
                if (Config is null)
                {
                    error = "SaveTaskConfig 需要 config。";
                    return null;
                }

                return new SaveTaskConfigRequest { Config = Config };

            case "DeleteTask":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "DeleteTask 需要 taskId。";
                    return null;
                }

                return new DeleteTaskRequest { TaskId = TaskId };

            case "ListCompletedItems":
                if (string.IsNullOrWhiteSpace(TaskId))
                {
                    error = "ListCompletedItems 需要 taskId。";
                    return null;
                }

                if (Limit is { } completedLimit && completedLimit <= 0)
                {
                    error = $"limit 必须为正整数（收到 {completedLimit}）。";
                    return null;
                }

                return new ListCompletedItemsRequest
                {
                    TaskId = TaskId,
                    Limit = Limit ?? 100,
                };

            default:
                // 不认识的 kind 是**可读的应答**而不是断连接 / 抛异常：
                // 断连接会让 UI 无法区分「Host 死了」和「这个版本不认识这条命令」，
                // 两者处置完全不同（前者重启 Host，后者升级 UI / 降级功能）。
                error = $"不认识请求类型 '{Kind}'。"
                    + "支持：ListTasks / GetTaskStatus / StartPreview / GetRunProgress / GetPreviewPage / StartSync / "
                    + "ListConflicts / GetRecovery / RunRecovery / ListLogs / GetLogTail / "
                    + "GetTaskConfig / SaveTaskConfig / DeleteTask / ListCompletedItems / "
                    + "GetTaskSettings / AddExcludeRule / RemoveExcludeRule / "
                    + "ListRecycle / GetRecycleEntry / RestoreRecycleEntry / Shutdown。";
                return null;
        }
    }

    /// <summary>回收区的 side 参数只接受 <c>a</c> / <c>b</c>（大小写不敏感）。</summary>
    private static bool IsValidSide(string? side) =>
        side is not null
        && (string.Equals(side, "a", StringComparison.OrdinalIgnoreCase)
            || string.Equals(side, "b", StringComparison.OrdinalIgnoreCase));

    /// <summary>解析策略名（未知值一律拒绝，不猜）。</summary>
    private static bool TryParseDecision(string? text, out IpcDecision decision)
    {
        decision = IpcDecision.KeepBoth;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return Enum.TryParse(text, ignoreCase: true, out decision) && Enum.IsDefined(decision);
    }

    /// <summary>把请求对象包成信封（测试与客户端用）。</summary>
    public static IpcRequestEnvelope From(IpcRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request switch
        {
            ListTasksRequest list => new IpcRequestEnvelope
            {
                Kind = list.Kind,
                Offset = list.Offset,
                Limit = list.Limit,
            },
            GetTaskStatusRequest status => new IpcRequestEnvelope
            {
                Kind = status.Kind,
                TaskId = status.TaskId,
            },
            StartPreviewRequest preview => new IpcRequestEnvelope
            {
                Kind = preview.Kind,
                TaskId = preview.TaskId,
            },
            GetRunProgressRequest progress => new IpcRequestEnvelope
            {
                Kind = progress.Kind,
                RunId = progress.RunId,
            },
            GetPreviewPageRequest page => new IpcRequestEnvelope
            {
                Kind = page.Kind,
                RunId = page.RunId,
                Offset = page.Offset,
                Limit = page.Limit,
            },
            StartSyncRequest sync => new IpcRequestEnvelope
            {
                Kind = sync.Kind,
                TaskId = sync.TaskId,
                PreviewRunId = sync.PreviewRunId,
                Fingerprint = sync.Fingerprint,
                Decision = sync.Decision.ToString(),
            },
            ListConflictsRequest conflicts => new IpcRequestEnvelope
            {
                Kind = conflicts.Kind,
                RunId = conflicts.RunId,
                Offset = conflicts.Offset,
                Limit = conflicts.Limit,
            },
            GetRecoveryRequest recovery => new IpcRequestEnvelope
            {
                Kind = recovery.Kind,
                TaskId = recovery.TaskId,
                Offset = recovery.Offset,
                Limit = recovery.Limit,
            },
            RunRecoveryRequest runRecovery => new IpcRequestEnvelope
            {
                Kind = runRecovery.Kind,
                TaskId = runRecovery.TaskId,
            },
            ListLogsRequest logs => new IpcRequestEnvelope
            {
                Kind = logs.Kind,
                TaskId = logs.TaskId,
            },
            GetLogTailRequest tail => new IpcRequestEnvelope
            {
                Kind = tail.Kind,
                TaskId = tail.TaskId,
                FileName = tail.FileName,
                Lines = tail.Lines,
            },
            GetTaskSettingsRequest settings => new IpcRequestEnvelope
            {
                Kind = settings.Kind,
                TaskId = settings.TaskId,
            },
            AddExcludeRuleRequest add => new IpcRequestEnvelope
            {
                Kind = add.Kind,
                TaskId = add.TaskId,
                Pattern = add.Pattern,
            },
            RemoveExcludeRuleRequest remove => new IpcRequestEnvelope
            {
                Kind = remove.Kind,
                TaskId = remove.TaskId,
                Pattern = remove.Pattern,
            },
            ListRecycleRequest recycle => new IpcRequestEnvelope
            {
                Kind = recycle.Kind,
                TaskId = recycle.TaskId,
                Side = recycle.Side,
                Offset = recycle.Offset,
                Limit = recycle.Limit,
            },
            GetRecycleEntryRequest recycleEntry => new IpcRequestEnvelope
            {
                Kind = recycleEntry.Kind,
                TaskId = recycleEntry.TaskId,
                Side = recycleEntry.Side,
                RecyclePath = recycleEntry.RecyclePath,
            },
            RestoreRecycleEntryRequest restore => new IpcRequestEnvelope
            {
                Kind = restore.Kind,
                TaskId = restore.TaskId,
                Side = restore.Side,
                RecyclePath = restore.RecyclePath,
                TargetPath = restore.TargetPath,
            },
            GetTaskConfigRequest getConfig => new IpcRequestEnvelope
            {
                Kind = getConfig.Kind,
                TaskId = getConfig.TaskId,
            },
            SaveTaskConfigRequest saveConfig => new IpcRequestEnvelope
            {
                Kind = saveConfig.Kind,
                Config = saveConfig.Config,
            },
            DeleteTaskRequest deleteTask => new IpcRequestEnvelope
            {
                Kind = deleteTask.Kind,
                TaskId = deleteTask.TaskId,
            },
            ListCompletedItemsRequest completed => new IpcRequestEnvelope
            {
                Kind = completed.Kind,
                TaskId = completed.TaskId,
                Limit = completed.Limit,
            },
            _ => new IpcRequestEnvelope { Kind = request.Kind },
        };
    }
}

/// <summary>
/// 通用错误应答：用于「不认识 kind」「参数不合法」「请求不是合法 JSON」这类
/// **没有专属应答类型**的失败。
///
/// 为什么不给每一种注册一个专门的 <c>XxxErrorResponse</c>：应答的第一要务是
/// <c>ok=false</c> + 可读 <see cref="Error"/>，UI 不需要按失败类型分支（失败就是失败）。
/// <see cref="Kind"/> 回显请求里的 kind（认不出来时给 <see cref="UnknownKind"/>），
/// 让对方能把它和自己发出的那条请求对上号。
/// </summary>
public sealed record ErrorResponse : IpcResponse
{
    /// <summary>请求里没有可用的 kind 时回显这个值。</summary>
    public const string UnknownKind = "Error";

    /// <inheritdoc />
    public override string Kind => EchoedKind;

    /// <summary>回显的请求 kind。</summary>
    public string EchoedKind { get; init; } = UnknownKind;

    /// <summary>构造一个失败应答。</summary>
    public static ErrorResponse From(string? echoedKind, string error) => new()
    {
        EchoedKind = string.IsNullOrWhiteSpace(echoedKind) ? UnknownKind : echoedKind,
        Ok = false,
        Error = error,
    };
}

