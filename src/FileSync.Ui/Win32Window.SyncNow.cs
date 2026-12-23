using System.Globalization;
using System.Text.Json;

using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 「立即同步」：把一次**真实同步**跑起来（WORKLOG §112、待办 #36）。
///
/// ### 为什么绕一圈：先预览，再执行
///
/// Host 的 <c>StartSync</c> 硬性要求两个东西：<see cref="StartSyncRequest.PreviewRunId"/> 与
/// <see cref="StartSyncRequest.Fingerprint"/> —— Host 执行前会**重新扫描并比对指纹**，
/// 不一致就拒绝（「预览已过期」）。所以 UI 不能「直接喊一句同步」，
/// 必须老老实实：**跑一次只读预览 → 拿到运行号与指纹 → 用它们发起同步**。
///
/// 这条链不是 UI 自己想出来的，是契约逼出来的；也正因为如此，
/// 用户看到的「立即同步」实际包含了两轮扫描（预览一次、执行前再验一次）。
///
/// ### 线程模型
///
/// 与文件双列的预览完全相同：**后台线程做 IPC，UI 线程只收结果**
/// （<see cref="PostToUi"/>）。UI 线程永远不等命名管道 —— 这是 WORKLOG §92 钉死的。
///
/// ### 不做的事
///
/// <list type="bullet">
/// <item>不自动重试：一次点了就是一次，失败如实报错（重试会让「点一下改了很多东西」）。</item>
/// <item>不自动重启监控：UI 不是调度者，常驻同步归 <c>monitor</c>。</item>
/// <item>不弹二次确认：同步是**非破坏性**的默认动作（KeepBoth + 删除进回收区），
/// 用户点「立即同步」就是明确意图；真要确认的是删除任务那种事。</item>
/// </list>
/// </summary>
internal sealed partial class Win32Window
{
    /// <summary>立即同步的后台任务取消源（切任务 / 关窗时取消）。</summary>
    private CancellationTokenSource? _syncNowCts;

    /// <summary>立即同步的版本号：丢弃过期回调。</summary>
    private int _syncNowVersion;

    /// <summary>UI 上的同步进行中提示（null = 没有在跑）。</summary>
    private string? _syncNowProgress;

    /// <summary>上次同步的结果（成功 / 失败一行话，显示在状态行）。</summary>
    private string? _syncNowResult;

    /// <summary>正在同步的任务 id（null = 没有在跑）。</summary>
    private string? _syncNowTaskId;

    /// <summary>文件双列里按 Ctrl+Enter 时用的任务 id（画面自己的 <c>_filesTaskId</c>）。</summary>
    private string? SyncNowTaskId => _screen == UiScreen.FilePair ? _filesTaskId : _syncNowTaskId;

    /// <summary>
    /// 对某任务发起「立即同步」（任务列表工具栏 / Ctrl+Enter 共用入口）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="taskName">任务名（提示文案用）。</param>
    private void StartSyncNow(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        if (_syncNowProgress is not null)
        {
            _syncNowResult = "已经有一次同步在跑，等它结束再点。";
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        CancelSyncNowWork();
        _readOnlyNotice.Close();

        var version = ++_syncNowVersion;
        var cts = new CancellationTokenSource();
        _syncNowCts = cts;
        var token = cts.Token;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;

        _syncNowTaskId = taskId;
        _syncNowResult = null;
        _syncNowProgress = $"正在分析差异（{taskName}）…";

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
        UpdateScrollBar();

        _ = Task.Run(() => RunSyncNowWorker(version, taskId, taskName, pipeName, hwnd, token));
    }

    /// <summary>取消正在跑的「立即同步」，并让它的回调失效。</summary>
    private void CancelSyncNowWork()
    {
        _syncNowVersion++;
        _syncNowCts?.Cancel();
        _syncNowCts?.Dispose();
        _syncNowCts = null;
        _syncNowProgress = null;
        _syncNowTaskId = null;
    }

    private void RunSyncNowWorker(
        int version,
        string taskId,
        string taskName,
        string? pipeName,
        IntPtr hwnd,
        CancellationToken token)
    {
        try
        {
            // ① 先跑只读预览：拿到 RunId + 指纹（同步请求必须带这两样）。
            var (previewRunId, previewError) = HostPreview.Start(taskId, pipeName);

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (previewRunId is null)
            {
                PostToUi(hwnd, () => ApplySyncNowFailure(version, previewError ?? "Host 拒绝了预览请求。"));
                return;
            }

            PreviewSummary? summary = null;

            while (!token.IsCancellationRequested)
            {
                var (progress, progressError) = HostPreview.GetProgress(previewRunId, pipeName);

                if (progressError is not null || progress is null)
                {
                    PostToUi(hwnd, () => ApplySyncNowFailure(version, progressError ?? "Host 没有返回预览进度。"));
                    return;
                }

                if (progress.Finished)
                {
                    if (progress.Phase == IpcRunPhase.Failed || progress.Error is not null)
                    {
                        PostToUi(hwnd, () => ApplySyncNowFailure(version, progress.Error ?? "预览失败。", progress));
                        return;
                    }

                    if (progress.Phase == IpcRunPhase.Cancelled)
                    {
                        PostToUi(hwnd, () => ApplySyncNowFailure(version, "预览已取消。", progress));
                        return;
                    }

                    summary = progress.Preview;
                    break;
                }

                var text = progress.Phase switch
                {
                    IpcRunPhase.Queued => "预览排队中…",
                    IpcRunPhase.Starting => "正在准备预览…",
                    IpcRunPhase.Scanning => "正在扫描两侧目录…",
                    IpcRunPhase.Planning => "正在生成差异列表…",
                    _ => "正在分析差异…",
                };

                PostToUi(hwnd, () => ApplySyncNowProgress(version, text));

                if (token.WaitHandle.WaitOne(250))
                {
                    return;
                }
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (summary is null)
            {
                PostToUi(hwnd, () => ApplySyncNowFailure(version, "预览没有给出观察指纹，同步无法提交。"));
                return;
            }

            PostToUi(hwnd, () => ApplySyncNowProgress(version, "正在执行同步…"));

            // ② 用「预览运行号 + 指纹」发起同步。策略用 KeepBoth —— 与引擎当前唯一可用的判定表一致
            //    （PreferA / PreferB / NewOnly 在引擎里还没有语义，Host 会明确拒绝）。
            var (syncRunId, accepted, syncError) = HostPreview.StartSync(
                taskId,
                previewRunId,
                summary.Fingerprint,
                IpcDecision.KeepBoth,
                pipeName);

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (syncError is not null)
            {
                PostToUi(hwnd, () => ApplySyncNowFailure(version, syncError));
                return;
            }

            if (!accepted || syncRunId is null)
            {
                PostToUi(hwnd, () => ApplySyncNowFailure(version, "Host 未受理这次同步（没有任何写操作）。"));
                return;
            }

            // ③ 轮询执行进度直到结束。
            while (!token.IsCancellationRequested)
            {
                var (progress, progressError) = HostPreview.GetProgress(syncRunId, pipeName);

                if (progressError is not null || progress is null)
                {
                    PostToUi(hwnd, () => ApplySyncNowFailure(version, progressError ?? "Host 没有返回同步进度。"));
                    return;
                }

                if (progress.Finished)
                {
                    if (progress.Phase == IpcRunPhase.Failed || progress.Error is not null)
                    {
                        PostToUi(hwnd, () => ApplySyncNowFailure(
                            version,
                            progress.Error ?? "同步失败。",
                            progress));
                        return;
                    }

                    if (progress.Phase == IpcRunPhase.Cancelled)
                    {
                        PostToUi(hwnd, () => ApplySyncNowFailure(version, "同步已取消。"));
                        return;
                    }

                    PostToUi(hwnd, () => ApplySyncNowSuccess(version, taskName, progress));
                    return;
                }

                var text = progress.Total > 0
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"正在执行同步… {progress.Completed} / {progress.Total}")
                    : $"正在执行同步… 已完成 {progress.Completed}";

                PostToUi(hwnd, () => ApplySyncNowProgress(version, text));

                if (token.WaitHandle.WaitOne(250))
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PostToUi(hwnd, () => ApplySyncNowFailure(version, $"同步失败：{ex.Message}"));
        }
    }

    private void ApplySyncNowProgress(int version, string text)
    {
        if (version != _syncNowVersion)
        {
            return;
        }

        _syncNowProgress = text;
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
        UpdateScrollBar();
    }

    private void ApplySyncNowSuccess(int version, string taskName, RunProgress progress)
    {
        if (version != _syncNowVersion)
        {
            return;
        }

        _syncNowProgress = null;
        _syncNowTaskId = null;

        var succeeded = progress.SucceededCount;
        var failed = progress.FailedCount;
        var skipped = progress.SkippedCount;

        _syncNowResult = failed == 0
            ? $"「{taskName}」同步完成：成功 {succeeded} 项、跳过 {skipped} 项。"
            : $"「{taskName}」同步完成：成功 {succeeded} 项、**失败 {failed} 项**、跳过 {skipped} 项。";

        // 部分项因权限不足失败（可读不可写）时，同样弹只读提示。
        ShowReadOnlyNoticeIfAny(progress);

        var readOnlySummary = UiReadOnlyNotice.Summarize(progress.ReadOnlyAccess);
        if (readOnlySummary is not null)
        {
            _syncNowResult = $"{_syncNowResult} {readOnlySummary}";
        }

        FinishSyncNow();
    }

    private void ApplySyncNowFailure(int version, string error, RunProgress? progress = null)
    {
        if (version != _syncNowVersion)
        {
            return;
        }

        _syncNowProgress = null;
        _syncNowTaskId = null;

        ShowReadOnlyNoticeIfAny(progress);

        _syncNowResult = progress is { SucceededCount: > 0 }
            ? $"{error}（本轮已执行成功 {progress.SucceededCount} 项，失败 {progress.FailedCount} 项）"
            : error;

        var readOnlySummary = UiReadOnlyNotice.Summarize(progress?.ReadOnlyAccess);
        if (readOnlySummary is not null)
        {
            _syncNowResult = $"{_syncNowResult} {readOnlySummary}";
        }

        FinishSyncNow();
    }

    /// <summary>同步结束后统一刷新：任务页要重取（状态 / 上次扫描时间变了），双列要重算差异。</summary>
    private void FinishSyncNow()
    {
        if (_screen == UiScreen.FilePair && _filesTaskId is not null)
        {
            // 同步会改文件，旧预览已经不代表现状 —— 直接重算一遍差异。
            RestartFilePreview("同步完成，正在重新分析差异…");
        }

        if (_screen == UiScreen.TaskList)
        {
            RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
        }

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
        UpdateScrollBar();
    }
}
