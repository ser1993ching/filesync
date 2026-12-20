using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// UI 侧唯一的数据通路：命名管道上的**行分隔 JSON**（<c>docs/UI方案-自绘低内存.md</c> §3、T4.1）。
///
/// ### 它绝不做什么
///
/// <list type="bullet">
/// <item>不读 <c>tasks.json</c>、不读 journal、不读扫描索引 —— 那些都属于 Host。
/// UI 看到的一切都是 Host 按页给它的（<see cref="ListTasksAsync"/> 一次最多 100 条）。</item>
/// <item>不写任何文件，不改基线。要「做事」只能发请求，由 Host 去做并自己落盘。</item>
/// <item>不缓存整份清单：<see cref="TaskPage"/> 只保留**当前页**，翻页就丢掉上一页。</item>
/// </list>
///
/// ### 为什么不用 <c>StreamReader</c>
///
/// <c>StreamReader</c> 会预读一整块并持有内部缓冲（几十 KB 级），UI 的内存预算只有 4–7 MB，
/// 而这次交互每次只读**一行**。所以这里自己按行尾扫字节：
/// 读进一个固定的 4 KB 栈缓冲，凑满一行就返回；行超长直接判定协议错误
/// （Host 侧同样有硬上限，两边一致）。
/// </remarks>
public static class HostBridge
{
    /// <summary>默认管道名前缀（与 <c>SessionHost.DefaultPipePrefix</c> 同值）。</summary>
    public const string PipePrefix = DesktopInstanceNames.PipePrefix;

    /// <summary>单行上限（字节）。超过它说明对端不是本协议，或者有人试图撑爆 UI。</summary>
    public const int MaxLineBytes = 256 * 1024;

    /// <summary>连不上时的默认超时（毫秒）。UI 不能卡在这里让窗口不响应。</summary>
    public const int DefaultConnectTimeoutMs = 3000;

    /// <summary>
    /// 连上后等待应答的默认超时（毫秒）。
    ///
    /// 命名管道没有可用的 <c>ReadTimeout</c>，Host 若接受连接后卡住不回复，
    /// 老实现会无限阻塞 UI 线程；这里用有界等待兜底。
    /// </summary>
    public const int DefaultReadTimeoutMs = 3000;

    /// <summary>
    /// 协议序列化选项：与 Host 的 <c>IpcProtocol.Options</c> 保持同一套习惯。
    ///
    /// 它就是 <see cref="IpcJsonContext.Relaxed"/> 的选项（源生成、无反射），
    /// 生产代码不走反射式重载，只用上下文里的 <c>JsonTypeInfo</c>；这个属性留给测试与 <c>JsonNode</c> 输出。
    /// </summary>
    public static JsonSerializerOptions Json => IpcJsonContext.Relaxed.Options!;

    /// <summary>
    /// 本机默认管道名：<c>FileSync.Host.&lt;用户 SID&gt;</c>。
    ///
    /// ★ 与 Host 侧算出来的一模一样：两边都取
    /// <see cref="DesktopInstanceNames.HostPipeName"/>（UI 只能依赖
    /// <c>FileSync.Abstractions</c>，所以名字约定放在那一层）。
    /// 以前这里是**复制一份**的，两份迟早漂移 —— 漂移的症状就是
    /// 「UI 连不上 Host」，而 Host 明明在跑（WORKLOG §82）。
    ///
    /// 两边都用 SID 而不是用户名：同一台机器上可能有同名不同 SID 的账号。
    /// </summary>
    public static string DefaultPipeName() => DesktopInstanceNames.HostPipeName();

    /// <summary>
    /// 连上管道并取一页任务。null / 空页表示「没连上 Host」，由调用方决定怎么显示。
    /// </summary>
    /// <param name="pipeName">管道名（null = 默认名）。</param>
    /// <param name="offset">起始行。</param>
    /// <param name="limit">本页最多多少条（Host 侧上限 100）。</param>
    /// <param name="timeoutMs">连接超时。</param>
    public static TaskPage LoadFirstPage(string? pipeName, int offset, int limit, int timeoutMs = DefaultConnectTimeoutMs)
    {
        var call = Call(new ListTasksRequest { Offset = offset, Limit = limit }, pipeName, timeoutMs);

        if (!call.Ok || call.Line is null)
        {
            return TaskPage.Unavailable(call.Error ?? "Host 没有应答（连接被关闭）。");
        }

        return ParsePage(call.Line, offset, limit);
    }

    /// <summary>
    /// 把「连不上」翻译成**能照着做**的话。
    ///
    /// ### 为什么不能只报原始异常
    ///
    /// 管道名对不上、Host 没起、Host 崩了 —— 三种情况底层都是
    /// <c>The operation has timed out</c>，**报错一字不差**。
    /// 而调试时最常见的恰恰是第一种（用了 <c>--pipe</c> 但只给了一边），
    /// 人的第一反应却是「Host 没起来」，于是去查一个根本没坏的东西。
    ///
    /// 所以这里把「UI 当前连的是哪个名」和「该怎么对齐」都写进去。
    /// </summary>
    /// <param name="name">实际尝试的管道名。</param>
    /// <param name="requested">调用方显式指定的管道名（null = 用的默认名）。</param>
    /// <param name="ex">连接异常。</param>
    /// <returns>给人看的失败说明。</returns>
    private static string DescribeConnectFailure(string name, string? requested, Exception ex)
    {
        // 连接超时底层是英文 "The operation has timed out."；翻译成能直接指导操作的一句话，
        // 同时压成单行（底栏 / 列表区都只有一行高度，三句长文案会被省略号截掉解决步骤）。
        var reason = ex is TimeoutException
            ? "连接超时（Host 未启动或管道名不一致）"
            : ex.Message;

        if (string.IsNullOrWhiteSpace(requested))
        {
            return $"连不上 Host（管道 {name}）：{reason}。先确认 Host 在跑：FileSync.Host.exe ipc serve；"
                + "若 Host 加了 --pipe，UI 也要加同一个名字。";
        }

        return $"连不上 Host（管道 {name}）：{reason}。Host 必须用同一管道："
            + $"FileSync.Host.exe ipc serve --pipe {requested}；不加 --pipe 时两边都用默认名（{DefaultPipeName()}）。";
    }

    /// <summary>
    /// 发一条请求并读回一行应答（**通用通道**，T4.3 的预览 / 进度 / 决策都走它）。
    ///
    /// 连接是短连接：一次调用一条连接、一条请求、一条应答，然后断开。
    /// 好处是 Host 侧不必维护会话状态，坏处是每次调用都要重新握手（本地命名管道，毫秒级）。
    /// </summary>
    /// <param name="request">请求（序列化后就是协议里的那行 JSON）。</param>
    /// <param name="pipeName">管道名（null = 默认名）。</param>
    /// <param name="timeoutMs">连接超时。</param>
    public static IpcCall Call(IpcRequest request, string? pipeName = null, int timeoutMs = DefaultConnectTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(request);

        var name = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName() : pipeName;

        using var pipe = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.None,
            TokenImpersonationLevel.Impersonation);

        try
        {
            pipe.Connect(timeoutMs);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return IpcCall.Failed(DescribeConnectFailure(name, pipeName, ex));
        }

        try
        {
            // ★ 按**运行时类型**取源生成元数据：请求是抽象基类，按声明类型序列化会丢掉派生类的字段。
            var line = JsonSerializer.Serialize(request, ResolveRequest(request.GetType()));

            WriteLine(pipe, line);

            // 读取放到后台任务上并做有界等待：Host 接受连接后卡住不回复时，
            // 不能让 UI 线程无限挂起（管道不支持 ReadTimeout）。
            var readTask = Task.Run(() => ReadLineForTimeout(pipe));

            if (!readTask.Wait(DefaultReadTimeoutMs))
            {
                return IpcCall.Failed("与 Host 通信失败：等待应答超时（Host 可能卡住了）。");
            }

            var response = readTask.Result;

            return response is null
                ? IpcCall.Failed("Host 没有应答（连接被关闭）。")
                : IpcCall.Success(response);
        }
        catch (AggregateException ex) when (ex.InnerException is JsonException jsonEx)
        {
            return IpcCall.Failed($"与 Host 通信失败：{jsonEx.Message}");
        }
        catch (AggregateException ex) when (ex.InnerException is IOException or UnauthorizedAccessException)
        {
            return IpcCall.Failed($"与 Host 通信失败：{ex.InnerException.Message}");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return IpcCall.Failed($"与 Host 通信失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 发一条请求并把应答解析成具体类型。
    /// </summary>
    /// <typeparam name="TResponse">应答类型。</typeparam>
    /// <param name="request">请求。</param>
    /// <param name="pipeName">管道名（null = 默认名）。</param>
    /// <param name="timeoutMs">连接超时。</param>
    /// <returns>应答（失败时为 null，错误在 <see cref="IpcCall.Error"/>）。</returns>
    public static (TResponse? Response, string? Error) Send<TResponse>(
        IpcRequest request,
        string? pipeName = null,
        int timeoutMs = DefaultConnectTimeoutMs)
        where TResponse : IpcResponse
    {
        var call = Call(request, pipeName, timeoutMs);

        if (!call.Ok || call.Line is null)
        {
            return (null, call.Error ?? "Host 没有应答。");
        }

        var typeInfo = IpcJsonContext.Default.GetTypeInfo(typeof(TResponse)) as JsonTypeInfo<TResponse>
            ?? throw new InvalidOperationException(
                $"应答类型没有登记到 IPC 的 JSON 源生成上下文：{typeof(TResponse).FullName}");

        TResponse? response;

        try
        {
            response = JsonSerializer.Deserialize(call.Line, typeInfo);
        }
        catch (JsonException ex)
        {
            return (null, $"Host 应答不是合法的 JSON：{ex.Message}");
        }

        if (response is null)
        {
            return (null, "Host 应答为空。");
        }

        if (!response.Ok)
        {
            return (null, response.Error ?? "Host 拒绝了请求。");
        }

        return (response, null);
    }

    /// <summary>把一行应答翻译成一页（纯函数，便于单测：不碰管道）。</summary>
    public static TaskPage ParsePage(string line, int offset, int limit)
    {
        ArgumentNullException.ThrowIfNull(line);

        var response = JsonSerializer.Deserialize(line, IpcJsonContext.Default.ListTasksResponse);

        if (response is null)
        {
            return TaskPage.Unavailable("Host 应答为空。");
        }

        if (!response.Ok)
        {
            return TaskPage.Unavailable($"Host 拒绝了列表请求：{response.Error ?? "未给出原因"}");
        }

        return new TaskPage
        {
            Available = true,
            Items = response.Page.Items,
            TotalCount = response.Page.TotalCount,
            Offset = response.Page.Offset,
            Limit = response.Page.Limit == 0 ? limit : response.Page.Limit,
        };
    }

    /// <summary>
    /// 按运行时类型取请求的源生成元数据（<see cref="IpcJsonContext"/> 已登记全部具体请求类型）。
    /// </summary>
    private static JsonTypeInfo ResolveRequest(Type type) =>
        IpcJsonContext.Relaxed.GetTypeInfo(type)
        ?? throw new InvalidOperationException($"请求类型没有登记到 IPC 的 JSON 源生成上下文：{type.FullName}");

    private static string? ReadLineForTimeout(Stream stream)
    {
        try
        {
            return ReadLine(stream);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
            return null;
        }
    }

    /// <summary>写一行（补换行 + 立即冲刷，Host 按行读）。</summary>
    private static void WriteLine(Stream stream, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    /// <summary>
    /// 读一行（不含换行符）。对端关闭返回 null；超长抛 <see cref="JsonException"/>。
    ///
    /// 刻意不用 <c>StreamReader</c>：它会预读一大块并常驻缓冲，
    /// 而这里每次只要一行、每次交互都在 256 KB 以内。
    /// </summary>
    private static string? ReadLine(Stream stream)
    {
        var buffer = new byte[4096];
        var chunk = new List<byte>(256);

        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);

            if (read <= 0)
            {
                return chunk.Count == 0 ? null : Encoding.UTF8.GetString([.. chunk]);
            }

            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == (byte)'\n')
                {
                    return Encoding.UTF8.GetString([.. chunk]);
                }

                chunk.Add(buffer[i]);

                if (chunk.Count > MaxLineBytes)
                {
                    throw new JsonException(
                        $"Host 应答单行超过 {MaxLineBytes} 字节上限，协议不匹配。");
                }
            }
        }
    }
}

/// <summary>
/// 一次 IPC 调用的结果。
///
/// 只有两种状态：**拿到一行应答** 或 **没拿到**（并带一句人话）。
/// 没有「半成功」——这正是 UI 需要的：要么显示数据，要么显示为什么没有。
/// </summary>
public sealed record IpcCall
{
    /// <summary>是否拿到了应答行。</summary>
    public required bool Ok { get; init; }

    /// <summary>应答行（原始 JSON）。</summary>
    public string? Line { get; init; }

    /// <summary>失败原因（人话）。</summary>
    public string? Error { get; init; }

    /// <summary>成功。</summary>
    public static IpcCall Success(string line) => new() { Ok = true, Line = line };

    /// <summary>失败。</summary>
    public static IpcCall Failed(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// 主界面双列所需的「预览 + 分页」桥（WORKLOG §85）。
///
/// ### 为什么必须分两步
///
/// IPC 的分页接口是 <c>GetPreviewPage(RunId, Offset, Limit)</c> ——
/// **必须先有一次运行**才有 <c>RunId</c>。Host 侧没有任何「查某任务最近一次预览」的接口
/// （核查过 `IpcRunContracts` / `SessionHost`），所以 UI 想显示文件，只能自己发起一次预览。
///
/// 这不是能靠改 UI 绕开的：真的去 Host 里加「记住上次预览」是另一件事（涉及状态持久化
/// 与清理策略），不在布局这一刀的范围里。
///
/// ### 预览是只读的
///
/// <c>StartPreview</c> 只读不写（`IpcRunKind.Preview`），所以按 F5 重复发起不会改动任何文件。
/// </summary>
public static class HostPreview
{
    /// <summary>
    /// 为任务发起一次只读预览，返回运行号；失败返回 null 并给出原因。
    ///
    /// 注意这是**异步开始**的：返回成功只代表「已受理」，差异要等
    /// <see cref="LoadPage"/> 能取到数据时才有。
    /// </summary>
    public static (string? RunId, string? Error) Start(
        string taskId,
        string? pipeName = null,
        int timeoutMs = HostBridge.DefaultConnectTimeoutMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var call = HostBridge.Call(new StartPreviewRequest { TaskId = taskId }, pipeName, timeoutMs);

        if (!call.Ok || call.Line is null)
        {
            return (null, call.Error ?? "Host 没有应答（连接被关闭）。");
        }

        StartPreviewResponse? response;

        try
        {
            response = JsonSerializer.Deserialize(call.Line, IpcJsonContext.Default.StartPreviewResponse);
        }
        catch (JsonException ex)
        {
            return (null, $"Host 应答不是合法的 JSON：{ex.Message}");
        }

        if (response is null || !response.Ok)
        {
            return (null, response?.Error ?? "Host 拒绝了预览请求。");
        }

        return (response.RunId, null);
    }

    /// <summary>
    /// 按一组预览得到的「运行号 + 观察指纹」发起真实同步（**写操作**）。
    ///
    /// ### 为什么必须带这两样东西
    ///
    /// Host 侧 <c>StartSync</c> 会**重新扫描并比对指纹**：
    /// 不一致就拒绝（预览已过期）。这是防「按旧清单执行破坏性操作」的硬约束，
    /// 所以 UI 不能自己另跑一轮扫描，只能把刚看到的预览原样递回去。
    ///
    /// ### 返回值的含义
    ///
    /// <c>RunId</c> 非空 = **已受理**（不是已完成）。进度要用
    /// <see cref="GetProgress"/> 轮询；<c>Accepted = false</c> 表示「不同步」，没有任何写操作。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="previewRunId">预览运行号。</param>
    /// <param name="fingerprint">预览给出的观察指纹。</param>
    /// <param name="decision">冲突策略。</param>
    /// <param name="pipeName">管道名（null = 默认）。</param>
    /// <param name="timeoutMs">连接超时。</param>
    /// <returns>运行号（未受理时为 null）与错误。
    public static (string? RunId, bool Accepted, string? Error) StartSync(
        string taskId,
        string previewRunId,
        string fingerprint,
        IpcDecision decision,
        string? pipeName = null,
        int timeoutMs = HostBridge.DefaultConnectTimeoutMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(previewRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        var call = HostBridge.Call(
            new StartSyncRequest
            {
                TaskId = taskId,
                PreviewRunId = previewRunId,
                Fingerprint = fingerprint,
                Decision = decision,
            },
            pipeName,
            timeoutMs);

        if (!call.Ok || call.Line is null)
        {
            return (null, false, call.Error ?? "Host 没有应答（连接被关闭）。");
        }

        StartSyncResponse? response;

        try
        {
            response = JsonSerializer.Deserialize(call.Line, IpcJsonContext.Default.StartSyncResponse);
        }
        catch (JsonException ex)
        {
            return (null, false, $"Host 应答不是合法的 JSON：{ex.Message}");
        }

        if (response is null || !response.Ok)
        {
            return (null, false, response?.Error ?? "Host 拒绡了同步请求。");
        }

        return (response.RunId, response.Accepted, null);
    }

    /// <summary>取一次运行的进度（预览与同步共用同一套进度契约）。</summary>
    /// <param name="runId">运行号。</param>
    /// <param name="pipeName">管道名（null = 默认）。</param>
    /// <param name="timeoutMs">连接超时。</param>
    /// <returns>进度快照与错误。
    public static (RunProgress? Progress, string? Error) GetProgress(
        string runId,
        string? pipeName = null,
        int timeoutMs = HostBridge.DefaultConnectTimeoutMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var call = HostBridge.Call(
            new GetRunProgressRequest { RunId = runId },
            pipeName,
            timeoutMs);

        if (!call.Ok || call.Line is null)
        {
            return (null, call.Error ?? "Host 没有应答（连接被关闭）。");
        }

        GetRunProgressResponse? response;

        try
        {
            response = JsonSerializer.Deserialize(call.Line, IpcJsonContext.Default.GetRunProgressResponse);
        }
        catch (JsonException ex)
        {
            return (null, $"Host 应答不是合法的 JSON：{ex.Message}");
        }

        return response?.Ok == true
            ? (response.Progress, null)
            : (null, response?.Error ?? "Host 没有返回进度。");
    }

    /// <summary>取预览差异的一页。运行不存在 / 还没算完时返回不可用的页。</summary>
    public static FilePage LoadPage(
        string? runId,
        string? pipeName,
        int offset,
        int limit,
        int timeoutMs = HostBridge.DefaultConnectTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return FilePage.Unavailable("还没有预览结果。");
        }

        var call = HostBridge.Call(
            new GetPreviewPageRequest { RunId = runId, Offset = offset, Limit = limit },
            pipeName,
            timeoutMs);

        if (!call.Ok || call.Line is null)
        {
            return FilePage.Unavailable(call.Error ?? "Host 没有应答（连接被关闭）。");
        }

        GetPreviewPageResponse? response;

        try
        {
            response = JsonSerializer.Deserialize(call.Line, IpcJsonContext.Default.GetPreviewPageResponse);
        }
        catch (JsonException ex)
        {
            return FilePage.Unavailable($"Host 应答不是合法的 JSON：{ex.Message}");
        }

        if (response is null || !response.Ok)
        {
            // 「还没算完」在这里是很正常的状态（预览是异步的），所以文案不要写成故障。
            return FilePage.Unavailable(response?.Error ?? "预览结果还取不到。");
        }

        return new FilePage
        {
            Available = true,
            Items = response.Page.Items,
            TotalCount = response.Page.TotalCount,
            Offset = response.Page.Offset,
            Limit = response.Page.Limit,
            Summary = response.Summary,
        };
    }
}

/// <summary>
/// 一页任务（**当前页**，不是全量清单）。
///
/// 这个类型就是「UI 永不持有全量清单」这条约束的落点：
/// 它只有 <see cref="Offset"/> 起的 <c>Items</c>，翻页就换一页，
/// <see cref="TotalCount"/> 只是个数字（给「第 x–y 项 / 共 n 项」用），不是清单。
/// </summary>
public sealed record TaskPage
{
    /// <summary>是否真的拿到了数据（false = 连不上 Host / Host 报错）。</summary>
    public required bool Available { get; init; }

    /// <summary>本页条目。</summary>
    public IReadOnlyList<TaskSummary> Items { get; init; } = [];

    /// <summary>Host 侧的任务总数（数字，不是清单）。</summary>
    public int TotalCount { get; init; }

    /// <summary>本页起始行。</summary>
    public int Offset { get; init; }

    /// <summary>本页容量。</summary>
    public int Limit { get; init; }

    /// <summary>不可用时的原因（人话）。</summary>
    public string? Problem { get; init; }

    /// <summary>空页（连不上 Host）。</summary>
    public static TaskPage Unavailable(string problem) => new()
    {
        Available = false,
        Problem = problem,
    };

    /// <summary>「第 1–3 项 / 共 3 项」这种范围描述。</summary>
    public string RangeText
    {
        get
        {
            if (TotalCount == 0 || Items.Count == 0)
            {
                return "共 0 项";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"第 {Offset + 1}–{Offset + Items.Count} 项 / 共 {TotalCount} 项");
        }
    }
}

/// <summary>
/// 一页**文件差异**（主界面双列的数据源，WORKLOG §85）。
///
/// 与 <see cref="TaskPage"/> 同一个道理：只有当前页，不持有全量。
/// 10 万条差异不可能都拿回来（`docs/UI方案-自绘低内存.md` §3）。
/// </summary>
public sealed record FilePage
{
    /// <summary>是否真的拿到了数据（false = 连不上 Host / 还没预览 / Host 报错）。</summary>
    public required bool Available { get; init; }

    /// <summary>本页条目（两侧路径、大小、时间、分类）。</summary>
    public IReadOnlyList<PreviewEntry> Items { get; init; } = [];

    /// <summary>Host 侧的差异总数（数字，不是清单）。</summary>
    public int TotalCount { get; init; }

    /// <summary>本页起始行。</summary>
    public int Offset { get; init; }

    /// <summary>本页容量。</summary>
    public int Limit { get; init; }

    /// <summary>不可用时的原因（人话）。</summary>
    public string? Problem { get; init; }

    /// <summary>预览摘要（统计数字）。</summary>
    public PreviewSummary? Summary { get; init; }

    /// <summary>空页（连不上 / 还没预览）。</summary>
    public static FilePage Unavailable(string problem) => new()
    {
        Available = false,
        Problem = problem,
    };

    /// <summary>「第 1–3 项 / 共 3 项」这种范围描述。</summary>
    public string RangeText
    {
        get
        {
            if (Items.Count == 0)
            {
                return TotalCount == 0 ? "没有差异" : "本页为空";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"第 {Offset + 1}–{Offset + Items.Count} 项 / 共 {TotalCount} 项");
        }
    }
}
