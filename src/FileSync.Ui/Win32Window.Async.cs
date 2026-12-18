using System.Collections.Concurrent;
using System.Text.Json;

using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 窗口的异步数据加载：**UI 线程永远不等命名管道**。
///
/// 真机审计（WORKLOG §92）发现 Host 未启动时：
/// <list type="bullet">
/// <item>启动阶段在 <c>ShowWindow</c> 前同步取页，窗口 6 秒才出现、12 秒才响应；</item>
/// <item>每次 <c>WM_SIZE</c> / <c>WM_SETFOCUS</c> / F5 都同步重试，各卡 3 秒连接超时。</item>
/// </list>
///
/// 做法：后台线程做 IPC，结果放进并发队列，再用 <c>PostMessage(WM_APP_UI)</c>
/// 唤回 UI 线程应用。**不使用定时器**（规范 §4）；空闲时 CPU 仍为 0。
/// </summary>
internal sealed partial class Win32Window
{
    /// <summary>自定义消息：后台线程通知 UI 线程消费结果队列。</summary>
    private const uint WM_APP_UI = 0x8000 + 1;

    private readonly ConcurrentQueue<Action> _uiQueue = new();

    // 任务列表页：版本号丢弃过期结果；同一时刻只跑一个后台请求，期间到来的请求只保留最后一个。
    private int _taskPageVersion;
    private bool _taskPageLoading;
    private PendingTaskPage? _activeTaskPageRequest;
    private PendingTaskPage? _pendingTaskPage;

    private sealed record PendingTaskPage(int Offset, int KeepAbsolute, int FollowDirection, int Limit, int Version);

    // 配置 / 日志的读取版本号：切画面或重新请求后，旧结果直接丢弃。
    private int _configLoadVersion;
    private int _logsLoadVersion;
    private int _completedLoadVersion;
    private int _logTailVersion;

    private sealed record LogsFetch(
        ListLogsResponse? List,
        string? ListError,
        string? TailFile,
        GetLogTailResponse? Tail,
        string? TailError);

    private void PostToUi(IntPtr hwnd, Action action)
    {
        _uiQueue.Enqueue(action);

        if (hwnd != IntPtr.Zero)
        {
            PostMessage(hwnd, WM_APP_UI, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void DrainUiQueue()
    {
        while (_uiQueue.TryDequeue(out var action))
        {
            action();
        }
    }

    // ------------------------------------------------------------------ 任务列表

    /// <summary>
    /// 请求重新取任务列表当前页（异步）。可随时调用：连续调用会合并成最后一次。
    /// </summary>
    /// <param name="offset">起始下标。</param>
    /// <param name="keepAbsolute">换页后要保持选中的绝对下标（-1 = 按方向或页首）。</param>
    /// <param name="followDirection">越界换页方向（-1 上翻 / +1 下翻 / 0 无）。</param>
    private void RequestTaskPageReload(int offset, int keepAbsolute = -1, int followDirection = 0)
    {
        var safeOffset = Math.Max(0, offset);
        var limit = Math.Max(1, _layout.PageSize);

        // 同一个请求已经在飞（例如启动取页期间窗口拿到焦点触发重连）：
        // 不要作废它再发一轮 —— 那会把 3 秒连接超时又从头等一遍。
        if (_taskPageLoading
            && _activeTaskPageRequest is { } active
            && active.Offset == safeOffset
            && active.KeepAbsolute == keepAbsolute
            && active.FollowDirection == followDirection
            && active.Limit == limit)
        {
            return;
        }

        _taskPageVersion++;

        var request = new PendingTaskPage(
            safeOffset,
            keepAbsolute,
            followDirection,
            limit,
            _taskPageVersion);

        if (_taskPageLoading)
        {
            _pendingTaskPage = request;
            return;
        }

        StartTaskPageLoad(request);
    }

    private void StartTaskPageLoad(PendingTaskPage request)
    {
        _taskPageLoading = true;
        _activeTaskPageRequest = request;

        if (!_page.Available)
        {
            // 启动/断线时给一个中性提示，窗口先出现再等结果。
            _page = TaskPage.Unavailable("正在连接 Host…");

            if (_windowHandle != IntPtr.Zero)
            {
                InvalidateRect(_windowHandle, IntPtr.Zero, false);
            }
        }

        var pipeName = _pipeName;
        var hwnd = _windowHandle;

        _ = Task.Run(() =>
        {
            var page = SafeLoadTaskPage(pipeName, request.Offset, request.Limit);
            PostToUi(hwnd, () => CompleteTaskPageLoad(request, page));
        });
    }

    private void CompleteTaskPageLoad(PendingTaskPage request, TaskPage page)
    {
        _taskPageLoading = false;
        _activeTaskPageRequest = null;

        if (request.Version == _taskPageVersion)
        {
            _page = page;

            if (!_page.Available)
            {
                _selection = new UiSelection();
                _taskScrollTop = 0;
            }
            else
            {
                _selection.Load(_page.Offset, _page.Items.Count, _page.TotalCount, request.KeepAbsolute);

                if (request.KeepAbsolute < 0 && request.FollowDirection != 0)
                {
                    _selection.LoadFollowing();
                }

                EnsureTaskSelectionVisible();
            }

            UpdateScrollBar();
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
        }

        if (_pendingTaskPage is { } pending)
        {
            _pendingTaskPage = null;

            if (pending.Version == _taskPageVersion)
            {
                StartTaskPageLoad(pending);
            }
        }
    }

    private static TaskPage SafeLoadTaskPage(string? pipeName, int offset, int limit)
    {
        try
        {
            return HostBridge.LoadFirstPage(pipeName, offset, limit);
        }
        catch (JsonException ex)
        {
            return TaskPage.Unavailable($"读取任务列表失败：{ex.Message}");
        }
    }

    private static FilePage SafeLoadFilePage(string? runId, string? pipeName, int offset, int limit)
    {
        try
        {
            return HostPreview.LoadPage(runId, pipeName, offset, limit);
        }
        catch (JsonException ex)
        {
            return FilePage.Unavailable($"读取预览差异失败：{ex.Message}");
        }
    }

    private static (TResponse? Response, string? Error) SafeSend<TResponse>(
        IpcRequest request,
        string? pipeName)
        where TResponse : IpcResponse
    {
        try
        {
            return HostBridge.Send<TResponse>(request, pipeName);
        }
        catch (JsonException ex)
        {
            return (null, $"Host 应答不是合法的 JSON：{ex.Message}");
        }
    }

    // ------------------------------------------------------------------ 配置页

    /// <summary>异步重新读取配置（F5 / 焦点重连）。草稿保护与同步版一致。</summary>
    private void RequestConfigReload()
    {
        if (_config.IsNew || string.IsNullOrEmpty(_config.TaskId))
        {
            _config.SetStatus("新建配置尚未保存，没有可刷新的内容。");
            return;
        }

        if (_config.Dirty)
        {
            _config.SetStatus("有未保存的修改：先保存或放弃，再刷新。");
            return;
        }

        var taskId = _config.TaskId;
        var version = ++_configLoadVersion;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;

        _ = Task.Run(() =>
        {
            var result = SafeSend<GetTaskConfigResponse>(
                new GetTaskConfigRequest { TaskId = taskId },
                pipeName);

            PostToUi(hwnd, () =>
            {
                if (version != _configLoadVersion
                    || _screen != UiScreen.ConfigDetail
                    || !string.Equals(_config.TaskId, taskId, StringComparison.Ordinal))
                {
                    return;
                }

                if (result.Error is not null || result.Response?.Config is null)
                {
                    _config.SetProblem(result.Error ?? "Host 没有返回任务配置。");
                }
                else
                {
                    _config.OpenExisting(result.Response.Config);
                    _config.SetStatus("已从 Host 重新读取配置。");
                    _configScrollTop = 0;
                    EnsureConfigSelectionVisible();
                }

                UpdateScrollBar();
                InvalidateRect(_windowHandle, IntPtr.Zero, false);
            });
        });
    }

    // ------------------------------------------------------------------ 日志 / 完成项

    /// <summary>异步读取日志文件列表 + 首个日志尾部（打开日志 / F5 / 焦点重连）。</summary>
    private void RequestLogsReload()
    {
        if (_logs.TaskId is not { } taskId)
        {
            return;
        }

        var version = ++_logsLoadVersion;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;

        _ = Task.Run(() =>
        {
            var list = SafeSend<ListLogsResponse>(
                new ListLogsRequest { TaskId = taskId },
                pipeName);

            LogsFetch fetch;

            if (list.Error is not null || list.Response is null)
            {
                fetch = new LogsFetch(
                    null,
                    list.Error ?? "Host 没有返回日志文件列表。",
                    null,
                    null,
                    null);
            }
            else if (list.Response.Files.Count == 0)
            {
                fetch = new LogsFetch(list.Response, null, null, null, null);
            }
            else
            {
                var fileName = list.Response.Files[0].Name;
                var tail = SafeSend<GetLogTailResponse>(
                    new GetLogTailRequest { TaskId = taskId, FileName = fileName, Lines = 200 },
                    pipeName);

                fetch = new LogsFetch(list.Response, null, fileName, tail.Response, tail.Error);
            }

            PostToUi(hwnd, () => CompleteLogsReload(version, taskId, fetch));
        });
    }

    private void CompleteLogsReload(int version, string taskId, LogsFetch fetch)
    {
        if (version != _logsLoadVersion
            || _screen != UiScreen.LogView
            || _logs.Mode != UiLogMode.Logs
            || !string.Equals(_logs.TaskId, taskId, StringComparison.Ordinal))
        {
            return;
        }

        if (fetch.ListError is not null || fetch.List is null)
        {
            _logs.SetProblem(fetch.ListError ?? "Host 没有返回日志文件列表。");
        }
        else
        {
            _logs.ApplyLogFiles(fetch.List.Files);
            _logFileScrollTop = 0;
            EnsureLogFileVisible();

            if (fetch.TailFile is not null)
            {
                if (fetch.TailError is not null || fetch.Tail is null)
                {
                    _logs.SetProblem(fetch.TailError ?? "Host 没有返回日志内容。");
                }
                else
                {
                    _logs.ApplyLogTail(
                        fetch.TailFile,
                        fetch.Tail.Lines,
                        fetch.Tail.Truncated,
                        fetch.Tail.TotalLines);
                }
            }
        }

        UpdateScrollBar();
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>异步读取选中日志文件的尾部（切换文件）。</summary>
    private void RequestLogTail(string fileName)
    {
        if (_logs.TaskId is not { } taskId)
        {
            return;
        }

        var version = ++_logTailVersion;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;

        _ = Task.Run(() =>
        {
            var tail = SafeSend<GetLogTailResponse>(
                new GetLogTailRequest { TaskId = taskId, FileName = fileName, Lines = 200 },
                pipeName);

            PostToUi(hwnd, () =>
            {
                if (version != _logTailVersion
                    || _screen != UiScreen.LogView
                    || _logs.Mode != UiLogMode.Logs
                    || !string.Equals(_logs.TaskId, taskId, StringComparison.Ordinal))
                {
                    return;
                }

                if (tail.Error is not null || tail.Response is null)
                {
                    _logs.SetProblem(tail.Error ?? "Host 没有返回日志内容。");
                }
                else
                {
                    _logs.ApplyLogTail(
                        fileName,
                        tail.Response.Lines,
                        tail.Response.Truncated,
                        tail.Response.TotalLines);
                }

                UpdateScrollBar();
                InvalidateRect(_windowHandle, IntPtr.Zero, false);
            });
        });
    }

    /// <summary>异步读取最近完成项。</summary>
    private void RequestCompletedReload()
    {
        if (_logs.TaskId is not { } taskId)
        {
            return;
        }

        var version = ++_completedLoadVersion;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;

        _ = Task.Run(() =>
        {
            var result = SafeSend<ListCompletedItemsResponse>(
                new ListCompletedItemsRequest { TaskId = taskId, Limit = 200 },
                pipeName);

            PostToUi(hwnd, () =>
            {
                if (version != _completedLoadVersion
                    || _screen != UiScreen.LogView
                    || _logs.Mode != UiLogMode.Completed
                    || !string.Equals(_logs.TaskId, taskId, StringComparison.Ordinal))
                {
                    return;
                }

                if (result.Error is not null || result.Response is null)
                {
                    _logs.SetProblem(result.Error ?? "Host 没有返回完成项。");
                }
                else
                {
                    _logs.ApplyCompleted(
                        result.Response.Items,
                        result.Response.TotalCount,
                        result.Response.Truncated,
                        result.Response.Note);
                }

                UpdateScrollBar();
                InvalidateRect(_windowHandle, IntPtr.Zero, false);
            });
        });
    }
}
