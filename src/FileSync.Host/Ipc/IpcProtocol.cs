using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    public const int SchemaVersion = 1;

    /// <summary>序列化选项（单行、不缩进）。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>把应答序列化成一行（不含换行符；由写方补）。</summary>
    public static string Serialize(IpcResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.Serialize(response, response.GetType(), Options);
    }

    /// <summary>把任意对象序列化成一行（测试与事件推送用）。</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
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

            default:
                // 不认识的 kind 是**可读的应答**而不是断连接 / 抛异常：
                // 断连接会让 UI 无法区分「Host 死了」和「这个版本不认识这条命令」，
                // 两者处置完全不同（前者重启 Host，后者升级 UI / 降级功能）。
                error = $"不认识请求类型 '{Kind}'。支持：ListTasks / GetTaskStatus / Shutdown。";
                return null;
        }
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

