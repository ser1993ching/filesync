using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Host.Monitoring;

namespace FileSync.Host.Ipc;

/// <summary>
/// 命名管道上的 IPC 服务端（T4.1）。
///
/// ### 管道名为什么必须带用户标识
///
/// 命名管道在 Windows 上是**全局命名空间**（<c>\\.\pipe\&lt;name&gt;</c>）：
/// 一个固定的名字意味着同一台机器上的多个用户、多个登录会话共用同一个名字。
/// 后果不是「连不上」，而是更糟的几种：
/// <list type="bullet">
/// <item>第二个用户启动 Host 时报「管道已存在」或**把第一个用户的 Host 挤掉**；</item>
/// <item>更危险的方向：一个冒充者先建同名管道，等 UI 连上来 —— UI 会把自己的
/// 请求（任务路径、任务 id）送给它。名字带当前用户 SID 后，两件事都不会发生。</item>
/// </list>
/// 因此默认名是 <c>FileSync.Host.&lt;用户 SID&gt;</c>，并且**只用**
/// <see cref="PipeOptions.CurrentUserOnly"/> 建管道（在名字之外再加一道内核层的门）：
/// 名字是给人看的，权限位才是真正拦人的。
///
/// ### 协议
///
/// 请求一行 JSON，应答一行 JSON（见 <see cref="IpcProtocol"/>）。连接是**短连接**：
/// 一条连接上可以连发多条请求，每条都立刻得到一条应答；应答对象用完即弃，
/// 服务端不缓存任何请求/应答（UI 侧同样只存当前页）。
///
/// ### 输入长度上限
///
/// 一行超过 <see cref="MaxRequestBytes"/> 就直接回 <c>ok=false</c> 并丢弃这条连接。
/// 没有上限的话，一个恶意或有 bug 的客户端只要不停写、不写换行，就能让 Host
/// （一个常驻服务进程）把整条数据无限缓冲进内存 —— 那是「用 3 个字节的服务费打挂服务端」。
/// 上限取 64 KiB：正常请求是 200 字节级，留三个数量级的余量给将来的字段，
/// 又远小于任何真实列表数据（列表在应答里，不在请求里）。
///
/// ### 取消
///
/// 每条连接与整个接受循环都吃同一个 <see cref="CancellationToken"/>。取消时：
/// 连接处理返回、<see cref="NamedPipeServerStream"/> 在 <c>finally</c> 里被 Dispose
/// （内核会撤掉管道名），<see cref="RunAsync"/> 正常返回而不是抛异常。
/// </summary>
public sealed class SessionHost
{
    /// <summary>默认管道名前缀；完整名字是「前缀 + 当前用户 SID」。</summary>
    public const string DefaultPipePrefix = DesktopInstanceNames.PipePrefix;

    /// <summary>单行请求的字节上限（64 KiB，不含换行）。</summary>
    public const int MaxRequestBytes = 64 * 1024;

    /// <summary>管道名里不允许出现的字符（Windows 管道名就是文件名的一部分）。</summary>
    private static readonly char[] InvalidPipeNameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    private readonly PagedTaskQuery _query;

    private readonly SyncRunManager? _runs;

    private readonly TaskCenterService? _centers;

    private readonly TaskSettingsService? _settings;
    private readonly RecycleCenterService? _recycle;
    private readonly TaskConfigService? _configs;

    private readonly Action? _onShutdownRequested;

    private readonly Monitoring.TaskSyncLoopManager? _autoSync;

    /// <summary>
    /// 构造服务端。
    /// </summary>
    /// <param name="query">分页查询（ListTasks 用）。</param>
    /// <param name="onShutdownRequested">
    /// 收到 <c>Shutdown</c> 后的回调（<c>ipc serve</c> 用它停掉接受循环）。
    /// 为 null 时只应答、不停止 —— 单元测试可以直接驱动单条连接而不停服务。
    /// </param>
    /// <param name="runs">
    /// 运行管理（首次同步三段式用）。为 null 时相关命令一律回「不支持」，
    /// 而不是假装成功 —— 单测只需要列表功能时不必装配整套运行能力。
    /// </param>
    /// <param name="centers">
    /// 中心服务（恢复中心 / 日志用）。为 null 时相关命令一律回「不支持」。
    /// </param>
    /// <param name="settings">
    /// 设置服务（排除规则增删用）。为 null 时相关命令一律回「不支持」。
    /// <param name="recycle">
    /// 回收区服务（查看 / 定位 / 还原用）。为 null 时相关命令一律回「不支持」，
    /// 而不是假装成功 —— 单测只需要列表功能时不必装配整套回收区能力。
    /// </param>
    /// <param name="configs">
    /// 任务配置服务（精简 UI 的配置读写用）。为 null 时相关命令一律回「不支持」。
    /// </param>
    /// <param name="autoSync">
    /// 常驻自动同步循环管理器（#40）。为 null 时配置改了不会实时生效、
    /// 删除任务也不会停循环 —— 单测不需要它时可以不给。
    /// </param>
    public SessionHost(
        PagedTaskQuery query,
        Action? onShutdownRequested = null,
        SyncRunManager? runs = null,
        TaskCenterService? centers = null,
        TaskSettingsService? settings = null,
        RecycleCenterService? recycle = null,
        TaskConfigService? configs = null,
        Monitoring.TaskSyncLoopManager? autoSync = null)
    {
        ArgumentNullException.ThrowIfNull(query);

        _query = query;
        _onShutdownRequested = onShutdownRequested;
        _runs = runs;
        _centers = centers;
        _settings = settings;
        _recycle = recycle;
        _configs = configs;
        _autoSync = autoSync;
    }

    /// <summary>
    /// 本机默认管道名：<c>FileSync.Host.&lt;用户 SID&gt;</c>。
    /// 取不到 SID（理论上只有非 Windows 才会发生）时回落到用户名，再加一段进程级说明，
    /// 而不是回落到一个全局固定名。
    ///
    /// ★ 实现已移到 <see cref="FileSync.Abstractions.Ipc.DesktopInstanceNames"/>：
    /// UI 侧也要用同一个名字，而 UI 只能依赖 Abstractions —— 放在这里就得**复制两份**，
    /// 两份迟早漂移（漂移的症状就是「UI 连不上 Host」，见 WORKLOG §82）。
    /// </summary>
    public static string DefaultPipeName() => DesktopInstanceNames.HostPipeName();

    /// <summary>
    /// 校验管道名能否直接用作 <c>\\.\pipe\</c> 下的名字。
    /// </summary>
    /// <returns>合法返回 null，否则返回可读原因。</returns>
    public static string? ValidatePipeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "管道名不能为空。";
        }

        if (name.Length > 200)
        {
            return $"管道名过长（{name.Length} 个字符，上限 200）。";
        }

        var bad = name.FirstOrDefault(ch => InvalidPipeNameChars.Contains(ch));
        if (bad != default)
        {
            return $"管道名里不能包含 '{bad}'。";
        }

        return null;
    }

    /// <summary>
    /// 先真正把管道建起来，再返回 —— 让调用方能在**确认可以服务**之后才宣布「已就绪」。
    ///
    /// ### 为什么需要这个
    ///
    /// 修之前 <c>ipc serve</c> 是这么干的：先打印「IPC 服务已就绪」，
    /// 然后才进 <see cref="RunAsync"/> 去 <c>new NamedPipeServerStream</c>。
    /// 如果名字已被另一个 Host 占用，人看到的就是：
    /// <code>
    /// IPC 服务已就绪：管道 X（Ctrl+C 退出）
    /// Unhandled exception. System.IO.IOException: 所有的管道范例都在使用中。
    /// </code>
    /// —— 「已就绪」是假的，而 UI 那边只会说「连不上」，两边的话都对不上。
    ///
    /// 所以把「建第一条管道」提到宣布就绪之前：能建成功才算就绪。
    /// 返回的流由调用方接管（`RunAsync` 会把它当成第一条待 accept 的管道）。
    /// </summary>
    /// <param name="pipeName">管道名。</param>
    /// <returns>已绑定、尚未 accept 的服务端流。</returns>
    /// <exception cref="InvalidOperationException">名字已被占用或无权创建。</exception>
    public static NamedPipeServerStream CreateServer(string pipeName)
    {
        var invalid = ValidatePipeName(pipeName);
        if (invalid is not null)
        {
            throw new ArgumentException(invalid, nameof(pipeName));
        }

        try
        {
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(
                $"无法创建命名管道 '{pipeName}'：{ex.Message}（可能已有同名管道由别的进程持有）。",
                ex);
        }
        catch (IOException ex) when (IsPipeNameInUse(ex))
        {
            throw new InvalidOperationException(
                $"命名管道 '{pipeName}' 已被另一个 FileSync.Host 占用。"
                + "先结束那个进程（tasklist | findstr FileSync.Host），"
                + "或给两边都加 --pipe <不同的名>。",
                ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"无法创建命名管道 '{pipeName}'：{ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// 接受连接直到取消或收到 <c>Shutdown</c>。
    ///
    /// 串行处理连接：UI 是单进程单窗口、请求都是小查询；并发写同一份状态的收益抵不上
    /// 「两个请求交错改同一件事」的复杂度。真需要并发时再按需加，而不是现在猜。
    /// </summary>
    /// <param name="pipeName">管道名（见 <see cref="DefaultPipeName"/>）。</param>
    /// <param name="ct">取消令牌。</param>
    public Task RunAsync(string pipeName, CancellationToken ct) => RunAsync(pipeName, ct, first: null);

    /// <summary>
    /// 从一条**已绑定**的管道开始接受连接（由 <see cref="CreateServer"/> 预先建好）。
    /// 这样调用方可以先确认管道真的能建起来，再对外宣布服务就绪。
    /// </summary>
    /// <param name="pipeName">管道名。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="first">已绑定的第一条服务端流（null = 自己建）。</param>
    public async Task RunAsync(string pipeName, CancellationToken ct, NamedPipeServerStream? first)
    {
        var invalid = ValidatePipeName(pipeName);
        if (invalid is not null)
        {
            throw new ArgumentException(invalid, nameof(pipeName));
        }

        var stopping = new CancellationTokenSource();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping.Token);

        var pending = first;

        try
        {
            while (!linked.IsCancellationRequested)
            {
                // 第一条可能已由 CreateServer 建好了（那样「已就绪」才是真的）。
                var server = pending ?? CreateServer(pipeName);
                pending = null;

                try
                {
                    await server.WaitForConnectionAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    server.Dispose();
                    break;
                }
                catch (IOException)
                {
                    // accept 失败（客户端在连上的一瞬间放弃）不是故障：下一条连接照常接受。
                    server.Dispose();
                    continue;
                }

                try
                {
                    await HandleConnectionAsync(server, stopping, linked.Token).ConfigureAwait(false);
                }
                finally
                {
                    server.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // 取消是正常退出路径，不往上抛。
        }
        finally
        {
            // 预先建好但没来得及 accept 的那条也要释放（取消发生在第一轮时就是这个情形）。
            if (pending is not null)
            {
                pending.Dispose();
            }

            stopping.Dispose();
        }
    }

    /// <summary>
    /// 处理一条已连接的管道：逐行读请求、逐行写应答。
    ///
    /// 断开时静默结束（客户端关了连接是正常事件），只有「行太长 / JSON 坏了」才主动断开。
    ///
    /// ★ **客户端突然断开不得把服务端带崩**（T4.3 实测出来的坑）：
    /// UI 的连接是「短连接」—— 读完应答就关。服务端这边
    /// <see cref="StreamWriter"/> 在 <c>Dispose</c> 时会再刷一次缓冲，
    /// 而此时管道已经被对端关闭 → 抛 <see cref="IOException"/>（"Pipe is broken"）。
    /// 这个异常原本从 <c>HandleConnectionAsync</c> 一路抛到 <see cref="RunAsync"/>，
    /// **整个 IPC 服务就此死掉**（UI 第一次关连接就能触发）。
    /// 所以：读循环与释放都包在「连接级」的异常边界里。
    /// </summary>
    public async Task HandleConnectionAsync(
        Stream stream,
        CancellationTokenSource? stopping,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);

        var writer = new StreamWriter(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 4096,
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        try
        {
            await ServeConnectionAsync(reader, writer, stopping, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // 对端断开（正常事件）与管道写失败：这条连接到此为止，服务继续。
        }
        catch (ObjectDisposedException)
        {
            // 取消时管道已被 Dispose：同样是正常结束。
        }
        finally
        {
            DisposeQuietly(writer);
            DisposeQuietly(reader);
        }
    }

    /// <summary>
    /// 判断创建管道失败是不是因为「名字已被另一个进程占用」。
    ///
    /// ### 为什么要单独判
    ///
    /// 同一管道名起第二个 Host 时，.NET 抛的是 <see cref="IOException"/>，
    /// 消息是「所有的管道范例都在使用中」（含错误码 <c>ERROR_PIPE_BUSY</c> 231）。
    /// 而 <see cref="UnauthorizedAccessException"/> 是另一种错（名字已存在但权限不够）。
    /// 两种都不是「配置写错」，但只有前者会被当成崩溃 —— 所以这里把它挑出来，
    /// 让调用方能给出一句人话（「先结束那个进程」）而不是原始堆栈。
    /// </summary>
    /// <param name="ex">创建管道抛出的异常。</param>
    /// <returns>是「已被占用」则 true。</returns>
    private static bool IsPipeNameInUse(IOException ex)
    {
        // ERROR_PIPE_BUSY (231)：所有实例都在使用中 = 名字已被另一个服务端持有。
        // 也可能包在 Win32Exception 里（.NET 不同版本包装方式不完全一致），两种都认。
        return ex.HResult switch
        {
            unchecked((int)0x800700E7) => true, // ERROR_PIPE_BUSY
            _ => ex.Message.Contains("管道范例", StringComparison.Ordinal)
                || ex.Message.Contains("all pipe instances", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>释放时吞掉「管道已断」类异常（对端可能已经走了）。</summary>
    private static void DisposeQuietly(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>一条连接内的读-写循环。</summary>
    private async Task ServeConnectionAsync(
        StreamReader reader,
        StreamWriter writer,
        CancellationTokenSource? stopping,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await ReadLineLimitedAsync(reader, MaxRequestBytes, ct).ConfigureAwait(false);

            if (line is not { } request)
            {
                // 对端正常关闭。
                return;
            }

            if (request.Overflowed)
            {
                // 超长：先回一条可读的失败应答再断连接。不断连接的话，剩下的半行会被当成下一条请求，
                // 于是「一个坏客户端」会持续污染后续所有请求。
                await WriteAsync(
                    writer,
                    ErrorResponse.From(
                        null,
                        $"请求行超过 {MaxRequestBytes} 字节上限，已丢弃并断开该连接。"),
                    ct).ConfigureAwait(false);

                return;
            }

            if (request.Text.Length == 0)
            {
                // 空行：keep-alive 探活或写方手抖，跳过不报错（否则探活会被当成协议错）。
                continue;
            }

            var (response, shutdown) = await DispatchAsync(request.Text, ct).ConfigureAwait(false);

            await WriteAsync(writer, response, ct).ConfigureAwait(false);

            if (shutdown)
            {
                // Shutdown：应答先送出去，再停服务。
                //
                // 顺序不能反：先停会把客户端要的那条应答吞掉，客户端只看到「连接被重置」，
                // 分不清是「服务端有序退出」还是「服务端崩了」。
                //
                // 回调与 stopping 都要走：回调是构造方给的外声（<c>ipc serve</c> 用它停掉接受循环），
                // stopping 停的是本次连接的读循环。但是如果在收到 shutdown 后要 return，
                // 这里只做「通知」，返回由外层处理。
                stopping?.Cancel();

                _onShutdownRequested?.Invoke();

                return;
            }
        }
    }

    /// <summary>
    /// 处理一行请求，返回应答与「是否要求服务端退出」。
    ///
    /// **任何失败都变成应答，不抛给调用方**：IPC 的可靠性靠「每条请求必有一条应答」，
    /// 一个 500 的异常把连接打掉，UI 就没法解释发生了什么。
    /// </summary>
    public async ValueTask<(IpcResponse Response, bool Shutdown)> DispatchAsync(string line, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(line);

        IpcRequestEnvelope? envelope;

        try
        {
            envelope = JsonSerializer.Deserialize(line, HostIpcJsonContext.Default.IpcRequestEnvelope);
        }
        catch (JsonException ex)
        {
            return (ErrorResponse.From(null, $"请求不是合法 JSON：{ex.Message}"), false);
        }

        if (envelope is null)
        {
            return (ErrorResponse.From(null, "请求是空 JSON（null）。"), false);
        }

        var request = envelope.ToRequest(out var envelopeError);

        if (request is null)
        {
            return (ErrorResponse.From(envelope.Kind, envelopeError ?? "请求无法识别。"), false);
        }

        switch (request)
        {
            case ListTasksRequest list:
                return (await ListTasksAsync(list, ct).ConfigureAwait(false), false);

            case GetTaskStatusRequest status:
                return (await GetTaskStatusAsync(status, ct).ConfigureAwait(false), false);

            case StartPreviewRequest preview:
                return (StartPreview(preview), false);

            case GetRunProgressRequest progress:
                return (GetRunProgress(progress), false);

            case GetPreviewPageRequest page:
                return (await GetPreviewPageAsync(page, ct).ConfigureAwait(false), false);

            case StartSyncRequest sync:
                return (StartSync(sync), false);

            case ListConflictsRequest conflicts:
                return (await ListConflictsAsync(conflicts, ct).ConfigureAwait(false), false);

            case GetRecoveryRequest recovery:
                return (await GetRecoveryAsync(recovery, ct).ConfigureAwait(false), false);

            case RunRecoveryRequest runRecovery:
                return (await RunRecoveryAsync(runRecovery, ct).ConfigureAwait(false), false);

            case ListLogsRequest logs:
                return (ListLogs(logs), false);

            case GetLogTailRequest tail:
                return (GetLogTail(tail), false);

            case GetTaskSettingsRequest settings:
                return (GetTaskSettings(settings), false);

            case AddExcludeRuleRequest add:
                return (AddExcludeRule(add), false);

            case RemoveExcludeRuleRequest remove:
                return (RemoveExcludeRule(remove), false);
            case ListRecycleRequest recycle:
                return (await ListRecycleAsync(recycle, ct).ConfigureAwait(false), false);

            case GetRecycleEntryRequest recycleEntry:
                return (await GetRecycleEntryAsync(recycleEntry, ct).ConfigureAwait(false), false);

            case RestoreRecycleEntryRequest restore:
                return (await RestoreRecycleAsync(restore, ct).ConfigureAwait(false), false);

            case GetTaskConfigRequest getConfig:
                return (GetTaskConfig(getConfig), false);

            case SaveTaskConfigRequest saveConfig:
                return (SaveTaskConfig(saveConfig), false);

            case DeleteTaskRequest deleteTask:
                return (DeleteTask(deleteTask), false);

            case ListCompletedItemsRequest completed:
                return (await ListCompletedItemsAsync(completed, ct).ConfigureAwait(false), false);

            case ShutdownRequest:
                return (new ShutdownResponse(), true);

            default:
                // 理论上不可达（ToRequest 已经穷举），但留一条可读的兜底而不是 throw。
                return (ErrorResponse.From(request.Kind, $"Host 不支持请求类型 '{request.Kind}'。"), false);
        }
    }

    private async ValueTask<IpcResponse> ListTasksAsync(ListTasksRequest request, CancellationToken ct)
    {
        try
        {
            var page = await _query.QueryAsync(request.Offset, request.Limit, ct).ConfigureAwait(false);

            return new ListTasksResponse { Page = OverlayAutoSync(page) };
        }
        catch (TaskQueryException ex)
        {
            // 用法错误与「任务清单坏了」都回 ok=false：UI 的处理都是「显示这句话」，不分支。
            return new ListTasksResponse { Ok = false, Error = ex.Message };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 兜底：IPC 端口上绝不能因为一次读盘失败就断连接。
            return new ListTasksResponse { Ok = false, Error = $"查询任务列表失败：{ex.Message}" };
        }
    }

    /// <summary>
    /// 把常驻循环的运行状态叠到任务摘要上（#40 第 9 步）。
    ///
    /// 配置说「应该跑」（<c>AutoSyncEnabled</c>），状态说「真的在跑 / 为什么没跑」。
    /// 两者不一致时用户最需要看到原因 —— 所以停止/超上限必须带 <c>AutoSyncReason</c>。
    /// </summary>
    private PagedResult<TaskSummary> OverlayAutoSync(PagedResult<TaskSummary> page)
    {
        if (_autoSync is null || page.Items.Count == 0)
        {
            return page;
        }

        var states = _autoSync.Snapshot().ToDictionary(
            status => status.TaskId,
            StringComparer.OrdinalIgnoreCase);

        return page with
        {
            Items = [.. page.Items.Select(item => OverlayAutoSync(item, states))],
        };
    }

    private TaskSummary OverlayAutoSync(TaskSummary summary)
    {
        if (_autoSync is null)
        {
            return summary;
        }

        var states = _autoSync.Snapshot().ToDictionary(
            status => status.TaskId,
            StringComparer.OrdinalIgnoreCase);

        return OverlayAutoSync(summary, states);
    }

    private static TaskSummary OverlayAutoSync(
        TaskSummary summary,
        Dictionary<string, AutoSyncLoopStatus> states)
    {
        if (!states.TryGetValue(summary.TaskId, out var status))
        {
            return summary;
        }

        return summary with
        {
            AutoSyncState = status.State,
            AutoSyncReason = status.Reason,
            AutoSyncWaitingSinceUtc = status.WaitingSinceUtc,
            AutoSyncWaitingSide = status.WaitingSide,
            AutoSyncWaitingError = status.WaitingError,
        };
    }

    private async ValueTask<IpcResponse> GetTaskStatusAsync(GetTaskStatusRequest request, CancellationToken ct)
    {
        try
        {
            // 单条查询复用同一份分页管道：首页拿不到就按页往后找（每页 MaxLimit 条），
            // 不在 Host 里另写一套「全量 Load + FirstOrDefault」—— 那正是要被消掉的形状。
            var page = await _query.QueryAsync(0, PagedTaskQuery.MaxLimit, ct).ConfigureAwait(false);

            var found = page.Items.FirstOrDefault(item =>
                string.Equals(item.TaskId, request.TaskId, StringComparison.OrdinalIgnoreCase));

            if (found is null && page.TotalCount > page.Items.Count)
            {
                found = await FindLaterPageAsync(request.TaskId, page.TotalCount, ct).ConfigureAwait(false);
            }

            return found is null
                ? new GetTaskStatusResponse { Ok = false, Error = $"任务不存在：{request.TaskId}" }
                : new GetTaskStatusResponse { Task = OverlayAutoSync(found) };
        }
        catch (TaskQueryException ex)
        {
            return new GetTaskStatusResponse { Ok = false, Error = ex.Message };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new GetTaskStatusResponse { Ok = false, Error = $"查询任务状态失败：{ex.Message}" };
        }
    }

    /// <summary>按页往后找（每页 <see cref="PagedTaskQuery.MaxLimit"/> 条）。</summary>
    private async ValueTask<TaskSummary?> FindLaterPageAsync(string taskId, int totalCount, CancellationToken ct)
    {
        for (var offset = PagedTaskQuery.MaxLimit; offset < totalCount; offset += PagedTaskQuery.MaxLimit)
        {
            ct.ThrowIfCancellationRequested();

            var page = await _query.QueryAsync(offset, PagedTaskQuery.MaxLimit, ct).ConfigureAwait(false);

            var found = page.Items.FirstOrDefault(item =>
                string.Equals(item.TaskId, taskId, StringComparison.OrdinalIgnoreCase));

            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>启动一次只读预览（首次同步三段式的第一段）。</summary>
    private IpcResponse StartPreview(StartPreviewRequest request)
    {
        if (_runs is null)
        {
            return new StartPreviewResponse { Ok = false, Error = "Host 未装配运行管理，无法启动预览。" };
        }

        return _runs.StartPreview(request.TaskId);
    }

    /// <summary>取运行进度。</summary>
    private IpcResponse GetRunProgress(GetRunProgressRequest request)
    {
        if (_runs is null)
        {
            return new GetRunProgressResponse { Ok = false, Error = "Host 未装配运行管理，无法查询进度。" };
        }

        var progress = _runs.GetProgress(request.RunId);

        return progress is null
            ? new GetRunProgressResponse { Ok = false, Error = $"运行不存在：{request.RunId}" }
            : new GetRunProgressResponse { Progress = progress };
    }

    /// <summary>取预览差异的一页。</summary>
    private async ValueTask<IpcResponse> GetPreviewPageAsync(GetPreviewPageRequest request, CancellationToken ct)
    {
        if (_runs is null)
        {
            return new GetPreviewPageResponse { Ok = false, Error = "Host 未装配运行管理，无法取预览差异。" };
        }

        try
        {
            var result = await _runs
                .GetPreviewPageAsync(request.RunId, request.Offset, request.Limit, ct)
                .ConfigureAwait(false);

            return result is null
                ? new GetPreviewPageResponse { Ok = false, Error = $"预览运行不存在或尚未完成：{request.RunId}" }
                : new GetPreviewPageResponse { Page = result.Value.Page, Summary = result.Value.Summary };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new GetPreviewPageResponse { Ok = false, Error = $"读取预览差异失败：{ex.Message}" };
        }
    }

    /// <summary>按决策启动执行（第三段）。</summary>
    private IpcResponse StartSync(StartSyncRequest request)
    {
        if (_runs is null)
        {
            return new StartSyncResponse { Ok = false, Error = "Host 未装配运行管理，无法启动同步。" };
        }

        return _runs.StartSync(
            request.TaskId,
            request.PreviewRunId,
            request.Fingerprint,
            request.Decision);
    }

    /// <summary>列冲突中心的一页。</summary>
    private async ValueTask<IpcResponse> ListConflictsAsync(ListConflictsRequest request, CancellationToken ct)
    {
        if (_runs is null)
        {
            return new ListConflictsResponse { Ok = false, Error = "Host 未装配运行管理，无法列出冲突。" };
        }

        try
        {
            var result = await _runs
                .GetConflictsAsync(request.RunId, request.Offset, request.Limit, ct)
                .ConfigureAwait(false);

            return result is null
                ? new ListConflictsResponse { Ok = false, Error = $"预览运行不存在或尚未完成：{request.RunId}" }
                : new ListConflictsResponse { Page = result.Value.Page, Policy = result.Value.Policy };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new ListConflictsResponse { Ok = false, Error = $"读取冲突列表失败：{ex.Message}" };
        }
    }

    /// <summary>恢复中心（只读）。</summary>
    private async ValueTask<IpcResponse> GetRecoveryAsync(GetRecoveryRequest request, CancellationToken ct)
    {
        if (_centers is null)
        {
            return new GetRecoveryResponse { Ok = false, Error = "Host 未装配中心服务，无法查看恢复中心。" };
        }

        try
        {
            var result = await _centers
                .GetRecoveryAsync(request.TaskId, request.Offset, request.Limit, ct)
                .ConfigureAwait(false);

            return new GetRecoveryResponse { Page = result.Page, Summary = result.Summary };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new GetRecoveryResponse { Ok = false, Error = $"读取恢复中心失败：{ex.Message}" };
        }
    }

    /// <summary>立即执行一次恢复（**写操作**：用户已确认过）。</summary>
    private async ValueTask<IpcResponse> RunRecoveryAsync(RunRecoveryRequest request, CancellationToken ct)
    {
        if (_centers is null)
        {
            return new RunRecoveryResponse { Ok = false, Error = "Host 未装配中心服务，无法执行恢复。" };
        }

        try
        {
            var report = await _centers.RunRecoveryAsync(request.TaskId, ct).ConfigureAwait(false);

            return new RunRecoveryResponse { Report = report };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or InvalidDataException
                                      or TaskConfigurationException
                                      or TaskStoreException
                                      or FileSync.Abstractions.Endpoints.EndpointException)
        {
            return new RunRecoveryResponse { Ok = false, Error = $"恢复失败：{ex.Message}" };
        }
    }

    /// <summary>回收区列表（**只读**）。</summary>
    private async ValueTask<IpcResponse> ListRecycleAsync(ListRecycleRequest request, CancellationToken ct)
    {
        if (_recycle is null)
        {
            return new ListRecycleResponse { Ok = false, Error = "Host 未装配回收区服务，无法查看回收区。" };
        }

        try
        {
            var result = await _recycle
                .ListAsync(request.TaskId, request.Side, request.Offset, request.Limit, ct)
                .ConfigureAwait(false);

            return new ListRecycleResponse { Page = result.Page, Summary = result.Summary };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or InvalidDataException
                                      or TaskConfigurationException
                                      or TaskStoreException
                                      or FileSync.Abstractions.Endpoints.EndpointException)
        {
            return new ListRecycleResponse { Ok = false, Error = $"读取回收区失败：{ex.Message}" };
        }
    }

    /// <summary>查一个回收区条目（**只读**）。</summary>
    private async ValueTask<IpcResponse> GetRecycleEntryAsync(
        GetRecycleEntryRequest request,
        CancellationToken ct)
    {
        if (_recycle is null)
        {
            return new GetRecycleEntryResponse
            {
                Ok = false,
                Error = "Host 未装配回收区服务，无法查看回收区条目。",
                ActualKind = "Missing",
                Note = "Host 未装配回收区服务。",
            };
        }

        try
        {
            return await _recycle
                .InspectAsync(request.TaskId, request.Side, request.RecyclePath, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or InvalidDataException
                                      or TaskConfigurationException
                                      or TaskStoreException
                                      or FileSync.Abstractions.Endpoints.EndpointException)
        {
            return new GetRecycleEntryResponse
            {
                Ok = false,
                Error = $"读取回收区条目失败：{ex.Message}",
                ActualKind = "Missing",
                Note = $"读取回收区条目失败：{ex.Message}",
            };
        }
    }

    /// <summary>还原一条回收区条目（**写操作**：用户已二次确认）。</summary>
    private async ValueTask<IpcResponse> RestoreRecycleAsync(
        RestoreRecycleEntryRequest request,
        CancellationToken ct)
    {
        if (_recycle is null)
        {
            return new RestoreRecycleEntryResponse
            {
                Ok = false,
                Succeeded = false,
                Error = "Host 未装配回收区服务，无法还原。",
                Message = "Host 未装配回收区服务，无法还原。",
            };
        }

        try
        {
            return await _recycle
                .RestoreAsync(request.TaskId, request.Side, request.RecyclePath, request.TargetPath, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or InvalidDataException
                                      or TaskConfigurationException
                                      or TaskStoreException
                                      or FileSync.Abstractions.Endpoints.EndpointException)
        {
            // ★ 失败时的措辞必须写清「源文件还在回收区」：用户最怕的是「搬一半没了」。
            return new RestoreRecycleEntryResponse
            {
                Ok = false,
                Succeeded = false,
                Error = $"还原失败：{ex.Message}",
                Message = $"还原失败：{ex.Message}。源文件仍在回收区原处，没有被移动。",
            };
        }
    }

    /// <summary>列日志文件。</summary>
    private IpcResponse ListLogs(ListLogsRequest request)
    {
        if (_centers is null)
        {
            return new ListLogsResponse { Ok = false, Error = "Host 未装配中心服务，无法列出日志。" };
        }

        var (files, error) = _centers.ListLogs(request.TaskId);

        return error is null
            ? new ListLogsResponse { Files = files }
            : new ListLogsResponse { Ok = false, Error = error };
    }

    /// <summary>读日志尾部。</summary>
    private IpcResponse GetLogTail(GetLogTailRequest request)
    {
        if (_centers is null)
        {
            return new GetLogTailResponse { Ok = false, Error = "Host 未装配中心服务，无法读取日志。" };
        }

        var (lines, truncated, error) = _centers.GetLogTail(request.TaskId, request.FileName, request.Lines, CancellationToken.None);

        return error is null
            ? new GetLogTailResponse
            {
                FileName = request.FileName,
                Lines = lines,
                TotalLines = lines.Count,
                Truncated = truncated,
            }
            : new GetLogTailResponse { Ok = false, Error = error };
    }

    /// <summary>读任务设置（只读）。</summary>
    private IpcResponse GetTaskSettings(GetTaskSettingsRequest request)
    {
        if (_settings is null)
        {
            return new GetTaskSettingsResponse { Ok = false, Error = "Host 未装配设置服务，无法读取设置。" };
        }

        try
        {
            return new GetTaskSettingsResponse { Settings = _settings.GetSettings(request.TaskId) };
        }
        catch (Exception ex) when (ex is TaskConfigurationException or TaskStoreException or IOException)
        {
            return new GetTaskSettingsResponse { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>新增一条排除规则（写入任务清单）。</summary>
    private IpcResponse AddExcludeRule(AddExcludeRuleRequest request)
    {
        if (_settings is null)
        {
            return new AddExcludeRuleResponse { Ok = false, Error = "Host 未装配设置服务，无法新增排除规则。" };
        }

        try
        {
            var (settings, error) = _settings.AddExcludeRule(request.TaskId, request.Pattern);

            return error is null
                ? new AddExcludeRuleResponse { Settings = settings }
                : new AddExcludeRuleResponse { Ok = false, Error = error };
        }
        catch (Exception ex) when (ex is TaskConfigurationException or TaskStoreException or IOException)
        {
            return new AddExcludeRuleResponse { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>删除一条排除规则（写入任务清单）。</summary>
    private IpcResponse RemoveExcludeRule(RemoveExcludeRuleRequest request)
    {
        if (_settings is null)
        {
            return new RemoveExcludeRuleResponse { Ok = false, Error = "Host 未装配设置服务，无法删除排除规则。" };
        }

        try
        {
            var (settings, error) = _settings.RemoveExcludeRule(request.TaskId, request.Pattern);

            return error is null
                ? new RemoveExcludeRuleResponse { Settings = settings }
                : new RemoveExcludeRuleResponse { Ok = false, Error = error };
        }
        catch (Exception ex) when (ex is TaskConfigurationException or TaskStoreException or IOException)
        {
            return new RemoveExcludeRuleResponse { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>读取一条任务的完整配置。</summary>
    private IpcResponse GetTaskConfig(GetTaskConfigRequest request)
    {
        if (_configs is null)
        {
            return new GetTaskConfigResponse { Ok = false, Error = "Host 未装配任务配置服务，无法读取配置。" };
        }

        try
        {
            return new GetTaskConfigResponse { Config = _configs.Get(request.TaskId) };
        }
        catch (Exception ex) when (ex is TaskConfigurationException or TaskStoreException or IOException or UnauthorizedAccessException)
        {
            return new GetTaskConfigResponse { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>新增或更新一条任务配置（写入前校验、写后回读）。</summary>
    private IpcResponse SaveTaskConfig(SaveTaskConfigRequest request)
    {
        if (_configs is null)
        {
            return new SaveTaskConfigResponse { Ok = false, Error = "Host 未装配任务配置服务，无法保存配置。" };
        }

        try
        {
            var saved = _configs.Save(request.Config, out var created);

            // ★ 实时生效（#40 产品决策第 3 条）：不重启 Host，改了勾就该管用。
            // fire-and-forget：ApplyAsync 要等旧循环停干净（可能等到当前轮跑完），
            // 不能把 IPC 应答阻塞在那里。
            if (saved.TaskId is { Length: > 0 } changedTaskId)
            {
                _autoSync?.RequestApply(changedTaskId);
            }

            return new SaveTaskConfigResponse { Config = saved, Created = created };
        }
        catch (Exception ex) when (ex is TaskConfigurationException or TaskStoreException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return new SaveTaskConfigResponse { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>删除一条任务配置（只删配置，不删同步目录与状态数据）。</summary>
    private IpcResponse DeleteTask(DeleteTaskRequest request)
    {
        if (_configs is null)
        {
            return new DeleteTaskResponse { Ok = false, Error = "Host 未装配任务配置服务，无法删除配置。" };
        }

        try
        {
            var message = _configs.Delete(request.TaskId);

            // 删了任务就要把它的自动同步循环停掉 —— 否则会对着一个不存在的任务跑循环。
            if (request.TaskId is { Length: > 0 } deletedTaskId)
            {
                _autoSync?.RequestStop(deletedTaskId);
            }

            return new DeleteTaskResponse { TaskId = request.TaskId, Message = message };
        }
        catch (Exception ex) when (ex is TaskConfigurationException or TaskStoreException or IOException or UnauthorizedAccessException)
        {
            return new DeleteTaskResponse { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>列出最近完成的操作（只读 journal）。</summary>
    private async ValueTask<IpcResponse> ListCompletedItemsAsync(ListCompletedItemsRequest request, CancellationToken ct)
    {
        if (_centers is null)
        {
            return new ListCompletedItemsResponse { Ok = false, Error = "Host 未装配中心服务，无法读取完成项。" };
        }

        try
        {
            var (items, total, truncated, note) = await _centers
                .ListCompletedItemsAsync(request.TaskId, request.Limit, ct)
                .ConfigureAwait(false);

            return new ListCompletedItemsResponse
            {
                Items = items,
                TotalCount = total,
                Truncated = truncated,
                Note = note,
            };
        }
        catch (TaskConfigurationException ex)
        {
            return new ListCompletedItemsResponse { Ok = false, Error = ex.Message };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is TaskStoreException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new ListCompletedItemsResponse { Ok = false, Error = $"读取完成项失败：{ex.Message}" };
        }
    }

    private static async ValueTask WriteAsync(StreamWriter writer, IpcResponse response, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 应答即用即抛：序列化成字符串后立刻写掉，不在服务端保留任何应答对象。
        await writer.WriteLineAsync(IpcProtocol.Serialize(response).AsMemory(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 读一行，**带硬上限**。
    /// </summary>
    /// <returns>
    /// null = 对端已关闭；否则给出文本与「是否超限」（超限时文本是被丢弃后的残余，调用方不应使用）。
    /// </returns>
    private static async ValueTask<LineResult?> ReadLineLimitedAsync(
        StreamReader reader,
        int maxBytes,
        CancellationToken ct)
    {
        var builder = new StringBuilder();
        var buffer = new char[1024];
        var bytes = 0;

        while (true)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // 客户端在写一半时断开：当作正常结束，不是服务端故障。
                return null;
            }

            if (read == 0)
            {
                return builder.Length == 0 ? null : new LineResult(builder.ToString(), false);
            }

            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];

                if (ch == '\n')
                {
                    // 去掉 \r（允许 CRLF），返回这一行。
                    var text = builder.ToString();
                    return new LineResult(text.EndsWith('\r') ? text[..^1] : text, false);
                }

                // 用 UTF-8 的最坏情况（3 字节/char 足够覆盖 BMP；中文 3 字节）估算字节数，
                // 不必真的编码一遍：这里要的是「有没有明显超限」，不是精确计数。
                bytes += ch <= 0x7F ? 1 : ch <= 0x7FF ? 2 : 3;

                if (bytes > maxBytes)
                {
                    return new LineResult(string.Empty, true);
                }

                builder.Append(ch);
            }
        }
    }

    private readonly record struct LineResult(string Text, bool Overflowed);
}
