using System.Globalization;
using System.Text.Json;

using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 主界面「A / B 双列」画面（WORKLOG §85）。
///
/// ### 这个画面解决什么
///
/// 用户要的是：**同一文件左右对齐**，一眼看出哪个文件被同步了、哪些被排除了。
/// 之前的任务列表只有「任务」层面的数字，看不到文件。
///
/// ### 数据从哪来
///
/// 走 Host 的预览通道（<see cref="HostPreview"/>）：
/// 先 <c>StartPreview</c> 拿 <c>RunId</c>，再 <c>GetPreviewPage</c> 逐页取。
/// UI 不读文件系统、不自己算差异 —— 这是分层门禁钉死的（`ArchitectureTests`）。
///
/// ### 为什么预览是「异步 + 要自己发起」
///
/// Host 侧没有「查某任务最近一次预览」的接口，所以 UI 想显示文件必须主动发一次预览。
/// 预览只读（<c>IpcRunKind.Preview</c>），按 F5 重复发起不会改动任何文件。
/// </summary>
internal sealed partial class Win32Window
{
    /// <summary>当前预览运行号（null = 还没发起 / 已失效）。</summary>
    private string? _previewRunId;

    /// <summary>当前页文件差异。</summary>
    private FilePage _files = FilePage.Unavailable("还没有预览结果。");

    /// <summary>文件列表进入哪个任务（TaskId）。</summary>
    private string? _filesTaskId;

    /// <summary>文件列表的筛选条件（下拉框 / 搜索框的真身）。</summary>
    private readonly UiFileFilter _fileFilter = new();

    /// <summary>文件列表滚动到的第一行（页内下标）。</summary>
    private int _fileScrollTop;

    /// <summary>选中的文件行（页内下标；-1 = 无）。</summary>
    private int _fileSelected = -1;

    /// <summary>双列布局（与旧 <c>_layout</c> 并存）。</summary>
    private UIFilePairLayout _pairLayout = UIFilePairLayout.Compute(1100, 720);

    /// <summary>
    /// 按当前窗口尺寸 / DPI 重算双列布局：顶部先让出全局工具条的高度
    /// （工具条是这次 UI 优化从底栏搬到顶部的，双列内容从它下面开始）。
    /// </summary>
    private void RefreshPairLayout()
    {
        _pairLayout = UIFilePairLayout.Compute(
            _layout.ClientWidth,
            _layout.ClientHeight,
            _dpi,
            _layout.ToolbarTop + _layout.ToolbarHeight);
    }

    /// <summary>详细配置抽屉是否展开。</summary>
    private bool _drawerOpen;

    /// <summary>抽屉里的配置编辑状态（待办清单 #4：改动立即经 Host 校验落盘）。</summary>
    private readonly UiDrawerSettings _drawer = new();

    /// <summary>抽屉行区的滚动值（首行下标）。</summary>
    private int _drawerScrollTop;

    /// <summary>抽屉键盘焦点落在第几行（-1 = 没有）。</summary>
    private int _drawerFocus = -1;

    /// <summary>读抽屉配置的版本号（切任务 / 重新读之后丢弃过期应答）。</summary>
    private int _drawerLoadVersion;

    /// <summary>保存抽屉配置的版本号（丢弃过期应答）。</summary>
    private int _drawerSaveVersion;

    // 预览异步加载：版本号丢弃过期回调；后台任务由 CTS 取消（离开画面 / F5 / 关窗）。
    private int _filePairVersion;
    private CancellationTokenSource? _filePairCts;
    private int _filePageVersion;
    private bool _filePageLoading;
    private bool _filePreviewFailed;
    private string? _filePreviewError;
    private string? _fileProgressText;

    private enum FilePageSelect
    {
        Keep = 0,
        First,
        Last,
    }

    /// <summary>
    /// 打开某任务的文件双列画面（从任务列表按 Enter）。
    ///
    /// ★ 这里**不**阻塞等预览算完：切换画面立即完成，预览在后台发起并轮询进度，
    /// 算完后用 <c>PostMessage</c> 回到 UI 线程刷新（不用定时器）。
    /// </summary>
    private void OpenFilePair(TaskSummary task)
    {
        ArgumentNullException.ThrowIfNull(task);

        _filesTaskId = task.TaskId;
        _filesTaskName = task.Name;
        _filesLastScan = task.LastCompleteScanAtUtc;
        _filesDirection = task.Direction;

        _fileFilter.Category = UiFilePair.AllStates;
        _fileFilter.PathContains = string.Empty;
        _fileFilter.ExcludedOnly = false;
        _fileFilter.HideExcluded = false;

        _fileScrollTop = 0;
        _fileSelected = -1;
        _previewRunId = null;
        _files = FilePage.Unavailable("正在分析差异…");
        _fileNotice = null;
        _filePreviewFailed = false;
        _filePreviewError = null;
        _fileProgressText = "正在分析差异…";
        _filePageLoading = false;
        _drawerOpen = false;
        _readOnlyNotice.Close();

        // 抽屉的配置每次打开任务都重新向 Host 读（不以任务列表里的旧值为准）。
        _drawerLoadVersion++;
        _drawerSaveVersion++;
        _drawer.Reset();
        _drawerScrollTop = 0;
        _drawerFocus = -1;

        // 先把布局算成当前窗口尺寸：后台取页要按可见行数取。
        RefreshPairLayout();

        _screen = UiScreen.FilePair;

        // 双列画面上说明板块要在，切画面后必须重算布局（任务列表平时不占那块宽度）。
        RefreshLayoutForScreen();
        RefreshPairLayout();
        InvalidateRect(_windowHandle, IntPtr.Zero, false);

        StartFilePreview(task.TaskId);
        RequestDrawerConfig(task.TaskId);
    }

    /// <summary>取消当前文件双列的后台预览 / 取页任务，并让它们的回调失效。</summary>
    private void CancelFilePairWork()
    {
        _filePairVersion++;
        _filePageVersion++;
        _filePageLoading = false;

        _filePairCts?.Cancel();
        _filePairCts?.Dispose();
        _filePairCts = null;
    }

    /// <summary>重新发起一次预览（F5 / 排除规则改完后自动重算）。</summary>
    private void RestartFilePreview(string progressText)
    {
        if (_filesTaskId is null)
        {
            return;
        }

        _previewRunId = null;
        _fileNotice = null;
        _filePreviewFailed = false;
        _filePreviewError = null;
        _fileProgressText = progressText;
        _fileScrollTop = 0;
        _fileSelected = -1;
        _files = FilePage.Unavailable(progressText);
        StartFilePreview(_filesTaskId);
    }

    /// <summary>发起一次只读预览，并在后台轮询进度；完成后取第一页。</summary>
    private void StartFilePreview(string taskId)
    {
        CancelFilePairWork();

        var version = _filePairVersion;
        var cts = new CancellationTokenSource();
        _filePairCts = cts;
        var token = cts.Token;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;
        var limit = Math.Clamp(_pairLayout.VisibleRows, 1, 100);

        _ = Task.Run(() => RunFilePreviewWorker(version, taskId, pipeName, hwnd, limit, token));
    }

    private void RunFilePreviewWorker(
        int version,
        string taskId,
        string? pipeName,
        IntPtr hwnd,
        int limit,
        CancellationToken token)
    {
        try
        {
            var (runId, startError) = HostPreview.Start(taskId, pipeName);

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (runId is null)
            {
                PostToUi(hwnd, () => ApplyFilePreviewFailure(version, startError ?? "Host 拒绝了预览请求。"));
                return;
            }

            PostToUi(hwnd, () => ApplyFilePreviewRunId(version, runId));

            while (!token.IsCancellationRequested)
            {
                var progress = SafeSend<GetRunProgressResponse>(
                    new GetRunProgressRequest { RunId = runId },
                    pipeName);

                if (progress.Error is not null || progress.Response?.Progress is null)
                {
                    PostToUi(hwnd, () => ApplyFilePreviewFailure(
                        version,
                        progress.Error ?? "Host 没有返回预览进度。"));

                    return;
                }

                var snapshot = progress.Response.Progress;

                if (snapshot.Finished)
                {
                    if (snapshot.Phase == IpcRunPhase.Failed || snapshot.Error is not null)
                    {
                        PostToUi(hwnd, () => ApplyFilePreviewFailure(version, snapshot.Error ?? "预览失败。", snapshot));
                        return;
                    }

                    if (snapshot.Phase == IpcRunPhase.Cancelled)
                    {
                        PostToUi(hwnd, () => ApplyFilePreviewFailure(version, "预览已取消。", snapshot));
                        return;
                    }

                    var page = SafeLoadFilePage(runId, pipeName, 0, limit);
                    PostToUi(hwnd, () => ApplyFilePreviewPage(version, page));
                    return;
                }

                var text = snapshot.Phase switch
                {
                    IpcRunPhase.Queued => "预览排队中…",
                    IpcRunPhase.Starting => "正在准备预览…",
                    IpcRunPhase.Scanning => "正在扫描两侧目录…",
                    IpcRunPhase.Planning => "正在生成差异列表…",
                    _ => "正在分析差异…",
                };

                PostToUi(hwnd, () => ApplyFileProgress(version, text));

                if (token.WaitHandle.WaitOne(250))
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PostToUi(hwnd, () => ApplyFilePreviewFailure(version, $"预览失败：{ex.Message}"));
        }
    }

    private void ApplyFilePreviewRunId(int version, string runId)
    {
        if (version != _filePairVersion || _screen != UiScreen.FilePair)
        {
            return;
        }

        _previewRunId = runId;
    }

    private void ApplyFileProgress(int version, string text)
    {
        if (version != _filePairVersion || _screen != UiScreen.FilePair)
        {
            return;
        }

        _fileProgressText = text;
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    private void ApplyFilePreviewFailure(int version, string error, RunProgress? snapshot = null)
    {
        if (version != _filePairVersion || _screen != UiScreen.FilePair)
        {
            return;
        }

        ShowReadOnlyNoticeIfAny(snapshot);

        _filePreviewFailed = true;
        _filePreviewError = error;
        _fileProgressText = null;
        _fileNotice = null;
        _files = FilePage.Unavailable(error);
        _filePageLoading = false;
        UpdateScrollBar();
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    private void ApplyFilePreviewPage(int version, FilePage page)
    {
        if (version != _filePairVersion || _screen != UiScreen.FilePair)
        {
            return;
        }

        _filePreviewFailed = false;
        _filePreviewError = null;
        _fileProgressText = null;
        _fileNotice = null;
        ApplyFilePage(page, FilePageSelect.First);
    }

    /// <summary>请求预览的某一页（后台线程取，回来后应用到 UI）。</summary>
    private void RequestFilePage(int offset, FilePageSelect select)
    {
        if (_previewRunId is null || _filePageLoading)
        {
            return;
        }

        var version = ++_filePageVersion;
        var runId = _previewRunId;
        var pipeName = _pipeName;
        var hwnd = _windowHandle;
        var limit = Math.Clamp(_pairLayout.VisibleRows, 1, 100);
        var safeOffset = Math.Max(0, offset);
        _filePageLoading = true;

        _ = Task.Run(() =>
        {
            var page = SafeLoadFilePage(runId, pipeName, safeOffset, limit);
            PostToUi(hwnd, () =>
            {
                if (version != _filePageVersion || _screen != UiScreen.FilePair)
                {
                    return;
                }

                _filePageLoading = false;
                ApplyFilePage(page, select);
            });
        });
    }

    private void ApplyFilePage(FilePage page, FilePageSelect select)
    {
        if (!page.Available)
        {
            if (_files.Available)
            {
                // 翻页失败不要清空已显示的数据，只在底栏提示。
                _fileNotice = page.Problem ?? "读取预览差异失败。";
            }
            else
            {
                _files = page;
            }

            UpdateScrollBar();
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        _files = page;
        _fileNotice = null;
        _filePreviewFailed = false;
        _filePreviewError = null;
        _fileProgressText = null;
        _fileScrollTop = 0;

        var rows = VisibleFileRows();

        _fileSelected = select switch
        {
            FilePageSelect.Last => rows.Count - 1,
            FilePageSelect.First => rows.Count > 0 ? 0 : -1,
            _ => rows.Count == 0 ? -1 : Math.Clamp(_fileSelected, 0, rows.Count - 1),
        };

        EnsureFileSelectionVisible();
        UpdateScrollBar();
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>文件列表显示的任务名（工具条用）。</summary>
    private string _filesTaskName = string.Empty;

    /// <summary>上次完整扫描时间（工具条上的「上次同步」，用户点名要的）。</summary>
    private DateTimeOffset? _filesLastScan;

    /// <summary>任务方向（工具条上的方向，用户点名要的）。</summary>
    private FileSync.Abstractions.Tasks.SyncDirection _filesDirection;

    /// <summary>一次性提示（预览发起失败等）。</summary>
    private string? _fileNotice;

    /// <summary>当前页里要显示的行（已应用筛选）。</summary>
    private List<UiFilePair.Row> VisibleFileRows()
    {
        var rows = new List<UiFilePair.Row>(_files.Items.Count);

        foreach (var entry in _files.Items)
        {
            var row = UiFilePair.Build(entry);

            if (UiFilePair.Matches(row, _fileFilter))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    // ------------------------------------------------------------------ 绘制

    /// <summary>画整个文件双列画面。</summary>
    private void DrawFilePair(IntPtr dc)
    {
        // 布局可能与窗口尺寸/DPI 不一致（例如刚起窗口时），这里按实际情况重算一次。
        RefreshPairLayout();

        DrawFilePairToolbar(dc);
        DrawFilePairHeader(dc);
        DrawFilePairRows(dc);
        DrawFilePairActionBar(dc);
    }

    /// <summary>工具条：任务名 · 上次同步 · 类别 / 筛选 / 详细配置（后三个是可点控件）。</summary>
    private void DrawFilePairToolbar(IntPtr dc)
    {
        var area = new Rect
        {
            Left = 0,
            Top = _pairLayout.ToolbarTop,
            Right = _layout.ClientWidth,
            Bottom = _pairLayout.ToolbarTop + _pairLayout.ToolbarHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        // 底部一条分隔线（工具条与表头之间要有边界，否则两条灰带连成一片）。
        DrawPanel(dc, new Rect { Left = area.Left, Top = area.Bottom - 1, Right = area.Right, Bottom = area.Bottom }, ColorBorder);

        var chips = PairChips();
        var contentRight = UiPairToolbar.ContentRight(chips, _layout.ClientWidth, _dpi);

        var padding = ScaleForDpi(8);
        var textTop = area.Top + Math.Max(0, ((area.Bottom - area.Top) - _pairLayout.RowHeight) / 2);

        // ① 任务名（最左，优先保证可见）。
        var leftSpace = Math.Max(0, contentRight - padding);
        var titleWidth = Math.Min(ScaleForDpi(240), leftSpace / 3);

        if (titleWidth > 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = padding, Top = textTop, Right = padding + titleWidth, Bottom = area.Bottom },
                _filesTaskName.Length == 0 ? "(未命名任务)" : _filesTaskName,
                ColorText,
                _fontBold,
                DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
        }

        // ② 上次同步 + 方向（用户点名要的两个字段）。
        var meta = string.Format(
            CultureInfo.InvariantCulture,
            "上次同步 {0}  ·  {1}",
            _filesLastScan is null ? "从未" : UiFilePair.TimeText(_filesLastScan),
            DirectionLabel(_filesDirection));

        var metaLeft = padding + titleWidth + padding;
        var metaWidth = Math.Max(0, Math.Min(ScaleForDpi(300), contentRight - metaLeft));

        if (metaWidth > 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = metaLeft, Top = textTop, Right = metaLeft + metaWidth, Bottom = area.Bottom },
                meta,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
        }

        // ③ 可点控件：类别 / 筛选 / 详细配置（几何与命中共用 UiPairToolbar.Place）。
        foreach (var chip in chips)
        {
            var rect = ToRect(chip.Rect);
            var active = chip.Chip switch
            {
                UiPairChip.Filter => _fileSearchActive || !string.IsNullOrEmpty(_fileFilter.PathContains),
                UiPairChip.Drawer => _drawerOpen,
                _ => _fileFilter.Category is not null
                    && !string.Equals(_fileFilter.Category, UiFilePair.AllStates, StringComparison.Ordinal),
            };

            DrawPanel(dc, rect, active ? ColorAccentSoft : ColorBackground);
            DrawFrame(dc, rect, active ? ColorAccent : ColorBorderStrong);
            DrawTextBlock(
                dc,
                new Rect { Left = rect.Left + 4, Top = rect.Top, Right = rect.Right - 4, Bottom = rect.Bottom },
                chip.Label,
                active ? ColorAccentText : ColorText,
                _fontUi,
                DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
        }
    }

    /// <summary>当前工具条三个控件的落位（画和点用同一份）。</summary>
    private IReadOnlyList<UiPairChipPlacement> PairChips() =>
        UiPairToolbar.Place(
            _pairLayout,
            _layout.ClientWidth,
            _dpi,
            _fileFilter.Category,
            _fileSearchActive ? _fileSearchBuffer : _fileFilter.PathContains,
            _drawerOpen);

    /// <summary>文件双列画面的鼠标点击：工具条控件 → 抽屉盖层 → 双列行。</summary>
    private void HandleFilePairClick(int x, int y)
    {
        RefreshPairLayout();

        if (UiPairToolbar.Hit(PairChips(), x, y) is { } chip)
        {
            switch (chip)
            {
                case UiPairChip.Drawer:
                    Dispatch(0, UiAction.FocusNext);
                    break;

                case UiPairChip.Filter:
                    Dispatch(0, UiAction.EditFilter);
                    break;

                case UiPairChip.Category:
                    Dispatch(0, UiAction.CategoryNext);
                    break;
            }

            return;
        }

        // 抽屉是覆盖层：点抽屉不能穿过去选中背后的行。
        // 抽屉里的控件（并发数 −/数值/+、冲突策略、排除规则编辑/删除、新增）在这里处理。
        if (_drawerOpen && UiPairHits.InDrawer(_pairLayout, _layout.ClientWidth, _layout.ActionBarTop, x, y))
        {
            HandleDrawerClick(DrawerRows(), x, y);
            return;
        }

        var row = UiPairHits.RowAt(
            _pairLayout,
            _layout.ClientWidth,
            _layout.ActionBarTop,
            _fileScrollTop,
            VisibleFileRows().Count,
            x,
            y);

        if (row < 0)
        {
            return;
        }

        // 点行之前先把筛选输入态收掉（点走即生效，与回车一致）。
        if (_fileSearchActive)
        {
            _fileFilter.PathContains = _fileSearchBuffer;
            _fileSearchActive = false;
        }

        _fileSelected = row;
        EnsureFileSelectionVisible();
    }

    // ------------------------------------------------------------------ 抽屉交互（待办清单 #4）

    /// <summary>抽屉里的鼠标点击：命中哪个控件就做那件事（与键盘走同一套方法）。</summary>
    private void HandleDrawerClick(IReadOnlyList<UiDrawerRow> rows, int x, int y)
    {
        var hit = UiDrawerPanel.Hit(rows, DrawerContent(), x, y);

        if (hit is null)
        {
            return;
        }

        _drawerFocus = hit.Value.RowIndex;
        EnsureDrawerFocusVisible(rows.Count);

        // 正在保存时不接新的改动（避免两份候选互相覆盖）；下一次点击即可。
        if (_drawer.Busy)
        {
            return;
        }

        switch (hit.Value.Kind)
        {
            case UiDrawerRowKind.Concurrency when hit.Value.Control == UiDrawerControl.StepDown:
                StepDrawerConcurrency(-1);
                return;

            case UiDrawerRowKind.Concurrency when hit.Value.Control == UiDrawerControl.StepUp:
                StepDrawerConcurrency(1);
                return;

            case UiDrawerRowKind.Concurrency when hit.Value.Control == UiDrawerControl.EditValue:
                OpenDrawerInput(
                    "并发数",
                    DrawerInputTarget.Concurrency,
                    -1,
                    _drawer.Config is { } config
                        ? config.MaxTransferConcurrency.ToString(CultureInfo.InvariantCulture)
                        : string.Empty);
                return;

            case UiDrawerRowKind.ConflictPolicy:
                SubmitDrawerCandidate(_drawer.CycleConflictPolicy(1), "已保存冲突策略。");
                return;

            case UiDrawerRowKind.ExcludeRule when hit.Value.Control == UiDrawerControl.Delete:
                SubmitDrawerCandidate(_drawer.RemoveRule(hit.Value.RuleIndex), "已删除排除规则。");
                return;

            case UiDrawerRowKind.ExcludeRule when hit.Value.Control == UiDrawerControl.EditValue:
                if (_drawer.Config is { } rules && hit.Value.RuleIndex >= 0 && hit.Value.RuleIndex < rules.Exclude.Count)
                {
                    OpenDrawerInput("编辑排除规则", DrawerInputTarget.EditRule, hit.Value.RuleIndex, rules.Exclude[hit.Value.RuleIndex]);
                }

                return;

            case UiDrawerRowKind.AddRule:
                OpenDrawerInput("新增排除规则", DrawerInputTarget.AddRule, -1, string.Empty);
                return;

            default:
                return;
        }
    }

    /// <summary>
    /// 抽屉展开时的键盘处理（焦点行 → 行内控件）。
    /// 返回 true 表示已经吃掉这个动作；false 表示继续交给画面本身（Tab / Esc / F5 / F1 等）。
    /// </summary>
    private bool HandleDrawerKey(UiAction action)
    {
        var rows = DrawerRows();
        var capacity = UiDrawerPanel.Capacity(DrawerContent(), _pairLayout.RowHeight);

        switch (action)
        {
            case UiAction.MoveUp:
                MoveDrawerFocus(rows, -1);
                return true;

            case UiAction.MoveDown:
                MoveDrawerFocus(rows, 1);
                return true;

            case UiAction.PageUp:
                MoveDrawerFocus(rows, -capacity);
                return true;

            case UiAction.PageDown:
                MoveDrawerFocus(rows, capacity);
                return true;

            case UiAction.Home:
                SetDrawerFocus(rows, NextInteractiveRow(rows, -1, 1));
                return true;

            case UiAction.End:
                SetDrawerFocus(rows, NextInteractiveRow(rows, rows.Count, -1));
                return true;

            case UiAction.CategoryPrevious:
                return AdjustDrawerRow(rows, -1);

            case UiAction.CategoryNext:
                return AdjustDrawerRow(rows, 1);

            case UiAction.Confirm:
                ConfirmDrawerRow(rows);
                return true;

            case UiAction.RemoveRule:
                RemoveFocusedDrawerRule(rows);
                return true;

            case UiAction.AddRule:
                if (!_drawer.Available || _drawer.Busy)
                {
                    return true;
                }

                OpenDrawerInput("新增排除规则", DrawerInputTarget.AddRule, -1, string.Empty);
                return true;

            default:
                return false;
        }
    }

    /// <summary>抽屉里的一行是否可交互（键盘焦点只停在可交互行上）。</summary>
    private static bool IsInteractiveDrawerRow(UiDrawerRow row) =>
        row.Kind is UiDrawerRowKind.Concurrency
            or UiDrawerRowKind.ConflictPolicy
            or UiDrawerRowKind.ExcludeRule
            or UiDrawerRowKind.AddRule;

    /// <summary>从 <paramref name="from"/> 出发（不含）找下一个 / 上一个可交互行；找不到返回 -1。</summary>
    private static int NextInteractiveRow(IReadOnlyList<UiDrawerRow> rows, int from, int direction)
    {
        if (rows.Count == 0 || direction == 0)
        {
            return -1;
        }

        var index = from < 0 || from >= rows.Count ? (direction > 0 ? -1 : rows.Count) : from;

        while (true)
        {
            index += direction;

            if (index < 0 || index >= rows.Count)
            {
                return -1;
            }

            if (IsInteractiveDrawerRow(rows[index]))
            {
                return index;
            }
        }
    }

    private void MoveDrawerFocus(IReadOnlyList<UiDrawerRow> rows, int delta)
    {
        var steps = Math.Max(1, Math.Abs(delta));
        var direction = delta >= 0 ? 1 : -1;
        var index = _drawerFocus;

        for (var i = 0; i < steps; i++)
        {
            var next = NextInteractiveRow(rows, index, direction);

            if (next < 0)
            {
                break;
            }

            index = next;
        }

        if (index >= 0)
        {
            _drawerFocus = index;
        }

        EnsureDrawerFocusVisible(rows.Count);
    }

    private void SetDrawerFocus(IReadOnlyList<UiDrawerRow> rows, int index)
    {
        if (index >= 0)
        {
            _drawerFocus = index;
        }

        EnsureDrawerFocusVisible(rows.Count);
    }

    /// <summary>把焦点行滚进可视区（与列表同一口径：用可见行数夹住）。</summary>
    private void EnsureDrawerFocusVisible(int rowCount)
    {
        var capacity = UiDrawerPanel.Capacity(DrawerContent(), _pairLayout.RowHeight);

        if (_drawerFocus >= rowCount)
        {
            _drawerFocus = rowCount - 1;
        }

        if (_drawerFocus >= 0)
        {
            if (_drawerFocus < _drawerScrollTop)
            {
                _drawerScrollTop = _drawerFocus;
            }
            else if (_drawerFocus >= _drawerScrollTop + capacity)
            {
                _drawerScrollTop = _drawerFocus - capacity + 1;
            }
        }

        _drawerScrollTop = UiDrawerPanel.ClampScroll(_drawerScrollTop, rowCount, capacity);
    }

    /// <summary>→ / ← ：并发数 −/+，冲突策略循环（其余行吃掉，不去切背后的筛选类别）。</summary>
    private bool AdjustDrawerRow(IReadOnlyList<UiDrawerRow> rows, int step)
    {
        if (_drawerFocus < 0 || _drawerFocus >= rows.Count)
        {
            SetDrawerFocus(rows, NextInteractiveRow(rows, -1, 1));
            return true;
        }

        switch (rows[_drawerFocus].Kind)
        {
            case UiDrawerRowKind.Concurrency:
                StepDrawerConcurrency(step);
                break;

            case UiDrawerRowKind.ConflictPolicy:
                if (!_drawer.Busy)
                {
                    SubmitDrawerCandidate(_drawer.CycleConflictPolicy(step), "已保存冲突策略。");
                }

                break;

            default:
                break;
        }

        return true;
    }

    /// <summary>Enter：并发数 → 输入框；冲突策略 → 循环；规则 → 编辑；新增 → 新增。</summary>
    private void ConfirmDrawerRow(IReadOnlyList<UiDrawerRow> rows)
    {
        if (_drawerFocus < 0 || _drawerFocus >= rows.Count)
        {
            SetDrawerFocus(rows, NextInteractiveRow(rows, -1, 1));
            return;
        }

        if (_drawer.Busy)
        {
            return;
        }

        var row = rows[_drawerFocus];

        switch (row.Kind)
        {
            case UiDrawerRowKind.Concurrency:
                OpenDrawerInput(
                    "并发数",
                    DrawerInputTarget.Concurrency,
                    -1,
                    _drawer.Config is { } config
                        ? config.MaxTransferConcurrency.ToString(CultureInfo.InvariantCulture)
                        : string.Empty);
                break;

            case UiDrawerRowKind.ConflictPolicy:
                SubmitDrawerCandidate(_drawer.CycleConflictPolicy(1), "已保存冲突策略。");
                break;

            case UiDrawerRowKind.ExcludeRule:
                OpenDrawerInput("编辑排除规则", DrawerInputTarget.EditRule, row.RuleIndex, row.Label);
                break;

            case UiDrawerRowKind.AddRule:
                OpenDrawerInput("新增排除规则", DrawerInputTarget.AddRule, -1, string.Empty);
                break;

            default:
                break;
        }
    }

    /// <summary>Delete：删掉焦点所在的那条排除规则。</summary>
    private void RemoveFocusedDrawerRule(IReadOnlyList<UiDrawerRow> rows)
    {
        if (_drawer.Busy || _drawerFocus < 0 || _drawerFocus >= rows.Count)
        {
            return;
        }

        var row = rows[_drawerFocus];

        if (row.Kind != UiDrawerRowKind.ExcludeRule)
        {
            return;
        }

        SubmitDrawerCandidate(_drawer.RemoveRule(row.RuleIndex), "已删除排除规则。");
    }

    /// <summary>并发数步进（−/+）；已经到 1 时只提示，不发保存请求。</summary>
    private void StepDrawerConcurrency(int delta)
    {
        if (_drawer.Busy)
        {
            return;
        }

        var candidate = _drawer.StepConcurrency(delta);

        if (candidate is null)
        {
            _drawer.SetStatus("并发数已是最小值 1。");
            return;
        }

        SaveDrawerConfig(candidate, "已保存并发数。");
    }

    /// <summary>提交一份抽屉候选配置；候选为 null（没有实际变化）时什么也不做。</summary>
    private void SubmitDrawerCandidate(TaskConfig? candidate, string message)
    {
        if (candidate is null)
        {
            return;
        }

        SaveDrawerConfig(candidate, message);
    }

    /// <summary>打开抽屉的输入框（并发数 / 排除规则）。</summary>
    private void OpenDrawerInput(string label, DrawerInputTarget target, int ruleIndex, string initial)
    {
        if (!_drawer.Available)
        {
            return;
        }

        _inputLabel = label;
        _inputOwner = InputOwner.Drawer;
        _drawerInputTarget = target;
        _drawerInputRuleIndex = ruleIndex;
        _input.Open(initial, triggerChar: null, selectAll: initial.Length > 0);
    }

    /// <summary>抽屉输入框提交（UI 只做数字格式转换；规则写法由 Host 校验）。</summary>
    private void SubmitDrawerInput(string text)
    {
        var target = _drawerInputTarget;
        var ruleIndex = _drawerInputRuleIndex;
        _drawerInputTarget = DrawerInputTarget.None;
        _drawerInputRuleIndex = -1;

        if (!_drawer.Available || _drawer.Busy)
        {
            return;
        }

        switch (target)
        {
            case DrawerInputTarget.Concurrency:
                {
                    if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1)
                    {
                        _drawer.SetProblem($"传输并发上限必须是 ≥ 1 的整数（当前输入「{text}」）。");
                        return;
                    }

                    if (value == _drawer.Config!.MaxTransferConcurrency)
                    {
                        _drawer.SetStatus("并发数没有变化。");
                        return;
                    }

                    SaveDrawerConfig(_drawer.Config with { MaxTransferConcurrency = value }, "已保存并发数。");
                    return;
                }

            case DrawerInputTarget.AddRule:
                {
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        _drawer.SetProblem("排除规则不能为空。");
                        return;
                    }

                    if (_drawer.AddRule(text) is { } candidate)
                    {
                        SaveDrawerConfig(candidate, "已添加排除规则。");
                    }

                    return;
                }

            case DrawerInputTarget.EditRule:
                {
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        _drawer.SetProblem("排除规则不能为空。");
                        return;
                    }

                    if (_drawer.ReplaceRule(ruleIndex, text) is { } candidate)
                    {
                        SaveDrawerConfig(candidate, "已修改排除规则。");
                    }

                    return;
                }

            default:
                return;
        }
    }

    /// <summary>展开 / 收起抽屉（Tab / Shift+Tab / 工具条「详细」）。</summary>
    private void ToggleDrawer()
    {
        _drawerOpen = !_drawerOpen;

        if (!_drawerOpen)
        {
            _drawerFocus = -1;
            return;
        }

        _drawerScrollTop = 0;
        _drawerFocus = -1;

        // 打开抽屉时若还没读到配置（没请求成功过），补读一次。
        if (!_drawer.Available && !_drawer.Busy && _filesTaskId is { } taskId)
        {
            RequestDrawerConfig(taskId);
        }
    }

    /// <summary>双列表头：A 侧 / → / B 侧。</summary>
    private void DrawFilePairHeader(IntPtr dc)
    {
        var top = _pairLayout.HeaderTop;
        var bottom = top + _pairLayout.HeaderHeight;

        var area = new Rect { Left = 0, Top = top, Right = _layout.ClientWidth, Bottom = bottom };

        DrawPanel(dc, area, ColorPanel);
        DrawPanel(dc, new Rect { Left = area.Left, Top = bottom - 1, Right = area.Right, Bottom = bottom }, ColorBorderStrong);

        var textTop = top + Math.Max(0, (_pairLayout.HeaderHeight - _pairLayout.RowHeight) / 2);
        var padding = ScaleForDpi(6);

        // A 侧表头：左边写「A 侧」，右边写「大小 · 时间」的列名。
        DrawTextBlock(
            dc,
            new Rect
            {
                Left = _pairLayout.ColumnALeft + padding,
                Top = textTop,
                Right = _pairLayout.ColumnALeft + _pairLayout.ColumnAWidth - padding,
                Bottom = bottom,
            },
            "A 侧",
            ColorMuted,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        DrawTextBlock(
            dc,
            new Rect
            {
                Left = _pairLayout.ColumnBLeft + padding,
                Top = textTop,
                Right = _pairLayout.ColumnBLeft + _pairLayout.ColumnBWidth - padding,
                Bottom = bottom,
            },
            "B 侧",
            ColorMuted,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        // 中间传输带表头用箭头图标，暗示这一列是方向。
        DrawTextBlock(
            dc,
            new Rect
            {
                Left = _pairLayout.TransferLeft,
                Top = textTop,
                Right = _pairLayout.TransferLeft + _pairLayout.TransferWidth,
                Bottom = bottom,
            },
            "→",
            ColorFaint,
            _fontUi,
            DT_CENTER | DT_SINGLELINE | DT_VCENTER);
    }

    /// <summary>数据行（虚拟滚动：只画可见行）。</summary>
    private void DrawFilePairRows(IntPtr dc)
    {
        var rowsArea = new Rect
        {
            Left = 0,
            Top = _pairLayout.RowsTop,
            Right = _pairLayout.BodyRight,
            Bottom = _pairLayout.RowsTop + _pairLayout.RowsHeight,
        };

        DrawPanel(dc, rowsArea, ColorBackground);

        var rows = VisibleFileRows();

        if (rows.Count == 0)
        {
            DrawFilePairEmpty(dc, rowsArea);
            return;
        }

        var visible = _pairLayout.VisibleRows;
        var end = Math.Min(rows.Count, _fileScrollTop + visible);

        // 行区不能画到底栏上（底栏是通用布局给的，比双列布局里的 28px 高）。
        var bottom = Math.Min(_pairLayout.RowsTop + _pairLayout.RowsHeight, _layout.ActionBarTop);

        for (var i = _fileScrollTop; i < end; i++)
        {
            var top = _pairLayout.RowsTop + ((i - _fileScrollTop) * _pairLayout.RowHeight);

            if (top + _pairLayout.RowHeight > bottom)
            {
                break;
            }

            DrawFilePairRow(dc, rows[i], i - _fileScrollTop, i);
        }
    }

    /// <summary>画一行：A 侧路径+大小+时间 · 中间箭头 · B 侧大小+时间。</summary>
    private void DrawFilePairRow(IntPtr dc, UiFilePair.Row row, int visibleIndex, int absoluteIndex)
    {
        var top = _pairLayout.RowsTop + (visibleIndex * _pairLayout.RowHeight);
        var bottom = top + _pairLayout.RowHeight;

        var selected = absoluteIndex == _fileSelected;

        if (selected)
        {
            DrawPanel(
                dc,
                new Rect { Left = 0, Top = top, Right = _pairLayout.BodyRight, Bottom = bottom },
                ColorSelection);

            // 左侧强调条：与任务列表一致（选中行靠它，不只靠底色）。
            var bar = new Rect
            {
                Left = 0,
                Top = top,
                Right = UiTaskColumns.SelectionBarWidthPx,
                Bottom = bottom,
            };

            DrawPanel(dc, bar, ColorAccent);
        }

        var padding = ScaleForDpi(6);
        var textTop = top + Math.Max(0, (_pairLayout.RowHeight - _pairLayout.RowHeight) / 2);

        // 被排除的行整体淡一点：用户要能一眼扫出「这些我没同步」。
        var textColor = row.IsExcluded
            ? ColorFaint
            : selected ? ColorText : ColorText;

        // ① A 侧：缩进 + 名字 + 大小 · 时间。
        //
        // ★ 只画**名字**（不是完整相对路径），层级用缩进表达：
        //   之前画的是 `docs\sub\note.md` 这种长串，用户分不清哪些在 root 下、哪些在子目录里。
        //   缩进宽度按 DPI 缩放，且与 UiFilePair.IndentFor 同一口径（两边算差 1px 就会看着“没对齐”）。
        var aRight = _pairLayout.ColumnALeft + _pairLayout.ColumnAWidth - padding;
        var indent = ScaleForDpi(UiFilePair.IndentFor(row.Depth));
        var barWidth = selected ? ScaleForDpi(UiTaskColumns.SelectionBarWidthPx) : 0;
        var nameLeft = _pairLayout.ColumnALeft + padding + barWidth + indent;

        // 目录名末尾加分隔符：目录与文件在字形上也分得开（不只靠缩进）。
        var nameText = row.IsDirectory ? row.Name + "\\" : row.Name;

        DrawTextBlock(
            dc,
            new Rect
            {
                Left = nameLeft,
                Top = textTop,
                Right = aRight,
                Bottom = bottom,
            },
            nameText,
            textColor,
            row.IsDirectory ? _fontBold : _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        // ② 中间：方向箭头（颜色表明这一行的动作）。
        var arrowColor = row.Direction switch
        {
            UiFilePair.PairDirection.AtoB => ColorAccent,
            UiFilePair.PairDirection.BtoA => ColorAccent,
            UiFilePair.PairDirection.Conflict => ColorWarning,
            _ => ColorFaint,
        };

        DrawTextBlock(
            dc,
            new Rect
            {
                Left = _pairLayout.TransferLeft,
                Top = textTop,
                Right = _pairLayout.TransferLeft + _pairLayout.TransferWidth,
                Bottom = bottom,
            },
            row.Arrow,
            arrowColor,
            _fontMono,
            DT_CENTER | DT_SINGLELINE | DT_VCENTER);

        // ③ B 侧：大小 · 时间 + 状态标签。
        var bLeft = _pairLayout.ColumnBLeft + padding;
        var bRight = _pairLayout.ColumnBLeft + _pairLayout.ColumnBWidth - padding;

        // 状态标签占右侧固定宽度（短标签，不被省略号吃掉）。
        var stateWidth = Math.Min(ScaleForDpi(110), Math.Max(0, (bRight - bLeft) / 3));
        var detailRight = bRight - stateWidth;

        DrawTextBlock(
            dc,
            new Rect { Left = bLeft, Top = textTop, Right = detailRight, Bottom = bottom },
            row.TextA + "  |  " + row.TextB,
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        DrawTextBlock(
            dc,
            new Rect { Left = detailRight, Top = textTop, Right = bRight, Bottom = bottom },
            row.StateText,
            StateColorOf(row),
            _fontUi,
            DT_RIGHT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>状态色（与任务列表的状态色保持同一套语义）。</summary>
    private static uint StateColorOf(UiFilePair.Row row)
    {
        if (row.IsExcluded)
        {
            return UiTheme.Faint;
        }

        return row.Direction switch
        {
            UiFilePair.PairDirection.Conflict => UiTheme.Warning,
            UiFilePair.PairDirection.AtoB => UiTheme.AccentText,
            UiFilePair.PairDirection.BtoA => UiTheme.AccentText,
            _ => UiTheme.Muted,
        };
    }

    /// <summary>空态：区分「还没预览」/「真的没有差异」/「筛选筛没了」。</summary>
    private void DrawFilePairEmpty(IntPtr dc, Rect area)
    {
        string title;
        string detail;

        if (!_files.Available)
        {
            if (_filePreviewFailed)
            {
                title = "预览失败";
                detail = _filePreviewError ?? _files.Problem ?? "Host 没有返回预览结果。";
            }
            else
            {
                title = "正在分析差异";
                detail = _fileProgressText ?? "正在等待 Host 完成只读预览…";
            }
        }
        else if (_files.TotalCount == 0)
        {
            title = "两侧已经一致";
            detail = "没有需要同步的文件。";
        }
        else
        {
            // ★ 有数据但当前筛选下为空 —— 必须说清是筛选造成的，
            // 否则用户会以为「文件都不见了」。
            title = "当前筛选下没有文件";
            detail = "清空筛选条件，或翻页查看其它页（筛选只作用于当前页）。";
        }

        var centerY = area.Top + ((area.Bottom - area.Top) / 2) - _pairLayout.RowHeight;

        DrawCenteredLine(dc, area, centerY, _pairLayout.RowHeight, title, ColorMuted, _fontBold);
        DrawCenteredLine(
            dc,
            area,
            centerY + _pairLayout.RowHeight,
            _pairLayout.RowHeight,
            detail,
            ColorFaint,
            _fontUi);
    }

    /// <summary>
    /// 右侧「任务配置」抽屉（覆盖层，不占常驻宽度）。
    ///
    /// 待办清单 #4：抽屉不再只是只读卡片 —— 并发数（−/数值/+）、冲突策略（点击循环）、
    /// 排除规则（逐条编辑 / 删除 / 新增）都能改，改动**立即经 Host 校验保存**
    /// （<c>SaveTaskConfig</c>）。几何与命中共用 <see cref="UiDrawerPanel.Place"/> 的一份结果。
    /// </summary>
    private void DrawFileDrawer(IntPtr dc)
    {
        var areaRect = UiDrawerPanel.Area(_pairLayout, _layout.ClientWidth, _layout.ActionBarTop);
        var area = ToRect(areaRect);

        if (area.Right <= area.Left || area.Bottom <= area.Top)
        {
            return;
        }

        DrawPanel(dc, area, ColorPanel);

        // 左边框：抽屉是覆盖层，没有边界会与双列糊在一起。
        DrawPanel(dc, new Rect { Left = area.Left, Top = area.Top, Right = area.Left + 1, Bottom = area.Bottom }, ColorBorderStrong);

        var padding = ScaleForDpi(UiDrawerPanel.PaddingPx);
        var rowHeight = _pairLayout.RowHeight;

        // 标题
        DrawTextBlock(
            dc,
            new Rect { Left = area.Left + padding, Top = area.Top + padding, Right = area.Right - padding, Bottom = area.Top + padding + rowHeight },
            "任务配置",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER);

        var content = ToRect(DrawerContent());
        var rows = DrawerRows();

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];

            // 只画「整行都在行区里」的行 —— 与命中同一条件（看得见的才点得动、反之亦然）。
            if (row.Row.Top < content.Top || row.Row.Bottom > content.Bottom)
            {
                continue;
            }

            DrawDrawerRow(dc, row, i == _drawerFocus);
        }

        // 抽屉底部：问题 / 状态 / 默认提示（最多两行，超出部分截掉）。
        var message = _drawer.Problem ?? _drawer.Status;
        var color = _drawer.Problem is not null
            ? ColorDanger
            : _drawer.Status is not null ? ColorSuccess : ColorFaint;
        var text = message ?? "改动立即经 Host 校验保存；完整编辑在配置详情页。";
        var scale = Math.Max(96, _dpi) / 96.0;
        var columns = Math.Max(8, (int)((content.Right - content.Left) / (UiCommandBar.UnitWidthPx * 2 * scale)));
        var line = 0;
        var messageTop = content.Bottom + Math.Max(1, ScaleForDpi(2));

        foreach (var part in UiShortcuts.Wrap(text, columns))
        {
            if (line >= UiDrawerPanel.MessageLines)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect
                {
                    Left = content.Left,
                    Top = messageTop + (line * rowHeight),
                    Right = content.Right,
                    Bottom = messageTop + ((line + 1) * rowHeight),
                },
                part,
                color,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

            line++;
        }
    }

    /// <summary>画抽屉里的一行（按种类分派；焦点行套一圈强调色内框）。</summary>
    private void DrawDrawerRow(IntPtr dc, UiDrawerRow row, bool focused)
    {
        var rect = ToRect(row.Row);

        switch (row.Kind)
        {
            case UiDrawerRowKind.Heading:
                DrawTextBlock(
                    dc,
                    new Rect { Left = rect.Left, Top = rect.Top + ScaleForDpi(4), Right = rect.Right, Bottom = rect.Bottom },
                    row.Label,
                    ColorMuted,
                    _fontCaption,
                    DT_LEFT | DT_SINGLELINE | DT_VCENTER);
                return;

            case UiDrawerRowKind.Info:
                DrawInfoRow(dc, rect, row.Label, row.Value);
                return;
        }

        // 其余行都有可点部件。焦点行先套一圈内框（不看颜色也认得出当前在哪一行）。
        if (focused)
        {
            DrawFrame(
                dc,
                new Rect
                {
                    Left = rect.Left,
                    Top = rect.Top + 1,
                    Right = rect.Right,
                    Bottom = rect.Bottom - 1,
                },
                ColorAccent);
        }

        switch (row.Kind)
        {
            case UiDrawerRowKind.Concurrency:
                {
                    // 标签在左，控件（− / 数值 / +）的矩形来自行内 placement。
                    var first = row.Controls.Count > 0 ? ToRect(row.Controls[0].Rect) : rect;
                    DrawTextBlock(
                        dc,
                        new Rect { Left = rect.Left + 2, Top = rect.Top, Right = Math.Max(rect.Left + 2, first.Left - ScaleForDpi(4)), Bottom = rect.Bottom },
                        row.Label,
                        ColorText,
                        _fontUi,
                        DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

                    foreach (var control in row.Controls)
                    {
                        var label = control.Control switch
                        {
                            UiDrawerControl.StepDown => "−",
                            UiDrawerControl.StepUp => "＋",
                            _ => row.Value,
                        };

                        DrawDrawerButton(dc, ToRect(control.Rect), label, focused && control.Control == UiDrawerControl.EditValue);
                    }

                    return;
                }

            case UiDrawerRowKind.ConflictPolicy:
                {
                    var valueLeft = rect.Left + ((rect.Right - rect.Left) * 45 / 100);
                    DrawTextBlock(
                        dc,
                        new Rect { Left = rect.Left + 2, Top = rect.Top, Right = Math.Max(rect.Left + 2, valueLeft - ScaleForDpi(4)), Bottom = rect.Bottom },
                        row.Label,
                        ColorText,
                        _fontUi,
                        DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

                    if (row.Controls.Count > 0)
                    {
                        DrawDrawerButton(dc, ToRect(row.Controls[0].Rect), row.Value, focused);
                    }

                    return;
                }

            case UiDrawerRowKind.ExcludeRule:
                {
                    UiDrawerControlPlacement? text = null;
                    UiDrawerControlPlacement? delete = null;

                    foreach (var control in row.Controls)
                    {
                        if (control.Control == UiDrawerControl.EditValue)
                        {
                            text = control;
                        }
                        else if (control.Control == UiDrawerControl.Delete)
                        {
                            delete = control;
                        }
                    }

                    if (text is { } textBox)
                    {
                        DrawDrawerButton(dc, ToRect(textBox.Rect), row.Label, focused);
                    }

                    if (delete is { } deleteBox)
                    {
                        DrawDrawerButton(dc, ToRect(deleteBox.Rect), "删除", focused, danger: true);
                    }

                    return;
                }

            case UiDrawerRowKind.AddRule:
                {
                    if (row.Controls.Count > 0)
                    {
                        DrawDrawerButton(dc, ToRect(row.Controls[0].Rect), row.Label, focused, accent: true);
                    }

                    return;
                }

            default:
                return;
        }
    }

    /// <summary>只读信息行：左标签、右值。</summary>
    private void DrawInfoRow(IntPtr dc, Rect rect, string label, string value)
    {
        var labelWidth = Math.Max(0, (rect.Right - rect.Left) * 40 / 100);

        DrawTextBlock(
            dc,
            new Rect { Left = rect.Left, Top = rect.Top, Right = rect.Left + labelWidth, Bottom = rect.Bottom },
            label,
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        DrawTextBlock(
            dc,
            new Rect { Left = rect.Left + labelWidth + ScaleForDpi(4), Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom },
            value,
            ColorText,
            _fontUi,
            DT_RIGHT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>抽屉里的小按钮 / 文本框（与底栏按钮同一套配色语义）。</summary>
    private void DrawDrawerButton(IntPtr dc, Rect rect, string label, bool focused, bool danger = false, bool accent = false)
    {
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
        {
            return;
        }

        DrawPanel(dc, rect, focused ? ColorAccentSoft : ColorBackground);
        DrawFrame(dc, rect, focused ? ColorAccent : ColorBorderStrong);

        var color = danger
            ? ColorDanger
            : accent || focused ? ColorAccentText : ColorText;

        // 删除 / 新增按钮文字居中，规则文本与冲突策略值靠左。
        var format = danger || accent ? DT_CENTER : DT_LEFT;

        DrawTextBlock(
            dc,
            new Rect { Left = rect.Left + ScaleForDpi(4), Top = rect.Top, Right = rect.Right - ScaleForDpi(4), Bottom = rect.Bottom },
            label,
            color,
            _fontUi,
            format | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>抽屉里「信息」段的只读事实（标签 + 值）。</summary>
    private IReadOnlyList<(string Label, string Value)> DrawerFacts()
    {
        var direction = _drawer.Config?.Direction ?? _filesDirection;

        return
        [
            ("同步方向", DirectionLabel(direction)),
            ("上次同步", _filesLastScan is null ? "从未" : UiFilePair.TimeText(_filesLastScan)),
            ("差异总数", _files.TotalCount.ToString(CultureInfo.InvariantCulture)),
            ("当前筛选", _fileFilter.Category ?? UiFilePair.AllStates),
            ("隐藏已排除", _fileFilter.HideExcluded ? "是" : "否"),
        ];
    }

    /// <summary>抽屉里摆好的全部行（画与点共用同一份几何）。</summary>
    private IReadOnlyList<UiDrawerRow> DrawerRows() =>
        UiDrawerPanel.Place(DrawerContent(), _pairLayout.RowHeight, _dpi, _drawer.Config, DrawerFacts(), _drawerScrollTop);

    /// <summary>抽屉里「可滚动行区」的矩形。</summary>
    private UiRect DrawerContent()
    {
        var area = UiDrawerPanel.Area(_pairLayout, _layout.ClientWidth, _layout.ActionBarTop);

        return UiDrawerPanel.Content(area, _pairLayout.RowHeight, _dpi);
    }

    /// <summary>底栏：状态 + 快捷键。</summary>
    private void DrawFilePairActionBar(IntPtr dc)
    {
        string message;

        if (_fileSearchActive)
        {
            message = $"筛选：{_fileSearchBuffer}▏";
        }
        else if (_syncNowProgress is not null)
        {
            // 「立即同步」进行中优先显示：这是一次**写操作**，用户必须看得出来它正在跑。
            message = _syncNowProgress;
        }
        else if (_fileNotice is not null)
        {
            message = _fileNotice;
        }
        else if (_files.Available)
        {
            var filtered = VisibleFileRows().Count;
            message = _fileFilter.IsActive
                ? $"{_files.RangeText}（筛选后 {filtered} 项，仅当前页）"
                : _files.RangeText;
        }
        else if (_filePreviewFailed)
        {
            message = _filePreviewError ?? _files.Problem ?? "预览失败。";
        }
        else if (_syncNowResult is not null)
        {
            message = _syncNowResult;
        }
        else
        {
            message = _fileProgressText ?? "正在分析差异…";
        }

        DrawActionBar(dc, message);
    }

    /// <summary>方向的中文标签（工具条与抽屉共用）。</summary>
    private static string DirectionLabel(FileSync.Abstractions.Tasks.SyncDirection direction) => direction switch
    {
        FileSync.Abstractions.Tasks.SyncDirection.TwoWay => "双向",
        FileSync.Abstractions.Tasks.SyncDirection.OneWayToB => "A → B 单向",
        FileSync.Abstractions.Tasks.SyncDirection.OneWayToA => "B → A 单向",
        _ => direction.ToString(),
    };
}

/// <summary>
/// 文件双列画面的键盘处理（另一个 partial 块里用；放在同一文件里靠近绘制逻辑）。
/// </summary>
internal sealed partial class Win32Window
{
    /// <summary>文件画面的按键。</summary>
    /// <param name="virtualKey">原始虚拟键（筛选框要区分字母/数字）。</param>
    /// <param name="action">翻译后的动作（导航、确认、退出等）。</param>
    private void HandleFilePairKey(int virtualKey, UiAction action)
    {
        // 筛选框在输入状态时独占键盘：否则输入的字母会被当成快捷键。
        if (_fileSearchActive)
        {
            var ctrl = (GetKeyState(0x11) & 0x8000) != 0;

            if (virtualKey == 0x56 && ctrl && TryReadClipboardText() is { } pasted)
            {
                foreach (var ch in pasted)
                {
                    if (ch >= 0x20 && ch != 0x7F)
                    {
                        _fileSearchBuffer += ch;
                    }
                }

                UpdateScrollBar();
                InvalidateRect(_windowHandle, IntPtr.Zero, false);
                return;
            }

            HandleFileSearchKey(virtualKey);
            return;
        }

        // 抽屉展开时键盘焦点在抽屉上：与鼠标共用同一套行 / 控件模型。
        if (_drawerOpen && HandleDrawerKey(action))
        {
            UpdateScrollBar();
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        switch (action)
        {
            case UiAction.MoveUp:
                MoveFileSelection(-1);
                break;

            case UiAction.MoveDown:
                MoveFileSelection(1);
                break;

            case UiAction.PageUp:
                MoveFileSelection(-_pairLayout.VisibleRows);
                break;

            case UiAction.PageDown:
                MoveFileSelection(_pairLayout.VisibleRows);
                break;

            case UiAction.Home:
                if (_files.Available && _files.Offset > 0)
                {
                    RequestFilePage(0, FilePageSelect.First);
                }
                else
                {
                    _fileSelected = VisibleFileRows().Count == 0 ? -1 : 0;
                    EnsureFileSelectionVisible();
                }

                break;

            case UiAction.End:
                {
                    var limit = Math.Max(1, _files.Limit);
                    var lastOffset = _files.Available
                        ? Math.Max(0, ((Math.Max(1, _files.TotalCount) - 1) / limit) * limit)
                        : 0;

                    if (_files.Available && _files.Offset != lastOffset)
                    {
                        RequestFilePage(lastOffset, FilePageSelect.Last);
                    }
                    else
                    {
                        var count = VisibleFileRows().Count;
                        _fileSelected = count == 0 ? -1 : count - 1;
                        EnsureFileSelectionVisible();
                    }

                    break;
                }

            case UiAction.FocusNext:
            case UiAction.FocusPrevious:
                // Tab = 开关右侧详细配置抽屉（用户要的「其他设置通过抽屉显示」）。
                ToggleDrawer();
                break;

            case UiAction.Refresh:
                if (_filesTaskId is not null)
                {
                    RestartFilePreview("正在重新分析差异…");

                    // 抽屉里的配置也从 Host 重新读（别的地方可能改过它）。
                    RequestDrawerConfig(_filesTaskId);
                }

                break;

            case UiAction.SyncNow:
                if (_filesTaskId is not null)
                {
                    StartSyncNow(_filesTaskId, _filesTaskName);
                }

                break;

            case UiAction.Escape:
                // 抽屉开着时 Esc 先收抽屉；否则回任务列表。
                if (_drawerOpen)
                {
                    ToggleDrawer();
                    break;
                }

                CancelFilePairWork();
                _drawerLoadVersion++;
                _drawerSaveVersion++;
                _drawer.Reset();
                _screen = UiScreen.TaskList;
                RefreshLayoutForScreen();
                UpdateScrollBar();
                RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.ToggleHideExcluded:
                // 隐藏被排除规则跳过的文件（最常用的一条筛选）。
                _fileFilter.HideExcluded = !_fileFilter.HideExcluded;
                _fileSelected = -1;
                break;

            case UiAction.CategoryPrevious:
                CycleFileCategory(-1);
                break;

            case UiAction.CategoryNext:
                CycleFileCategory(1);
                break;

            case UiAction.EditFilter:
                _fileSearchActive = true;
                _fileSearchBuffer = _fileFilter.PathContains;
                break;

            default:
                // 其它键不作为页面快捷键（避免误触）。
                return;
        }

        UpdateScrollBar();
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>筛选输入态：像真的输入框一样工作（可退格、可回显、Esc 取消）。</summary>
    private void HandleFileSearchKey(int virtualKey)
    {
        switch (virtualKey)
        {
            case UiKeyMap.VkEscape:
                // 取消：恢复进入时的值。
                _fileSearchActive = false;
                _fileSearchBuffer = _fileFilter.PathContains;
                break;

            case UiKeyMap.VkReturn:
                _fileFilter.PathContains = _fileSearchBuffer;
                _fileSearchActive = false;
                _fileSelected = -1;
                break;

            case UiKeyMap.VkBack:
                if (_fileSearchBuffer.Length > 0)
                {
                    _fileSearchBuffer = _fileSearchBuffer[..^1];
                }

                break;

            default:
                break;
        }

        UpdateScrollBar();
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>筛选输入态（进入时独占键盘）。</summary>
    private bool _fileSearchActive;

    /// <summary>筛选输入框里正在编辑的文字（回车才生效，Esc 丢弃）。</summary>
    private string _fileSearchBuffer = string.Empty;

    /// <summary>在筛选下拉框的可选项之间循环（←/→）。</summary>
    private void CycleFileCategory(int delta)
    {
        var options = UiFileFilter.CategoryOptions;
        var current = _fileFilter.Category ?? UiFilePair.AllStates;
        var index = -1;

        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i], current, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            index = 0;
        }

        index = ((index + delta) % options.Count + options.Count) % options.Count;
        _fileFilter.Category = options[index];
        _fileSelected = -1;
    }

    /// <summary>
    /// 上下移动选中行（在**当前页筛选后的可见行**范围内；越过页边界时向 Host 取下一页）。
    /// </summary>
    private void MoveFileSelection(int delta)
    {
        if (delta == 0 || !_files.Available)
        {
            return;
        }

        var count = VisibleFileRows().Count;

        if (count == 0)
        {
            if (delta > 0 && HasNextFilePage())
            {
                RequestFilePage(NextFileOffset(), FilePageSelect.First);
            }
            else if (delta < 0 && HasPrevFilePage())
            {
                RequestFilePage(PrevFileOffset(), FilePageSelect.Last);
            }

            return;
        }

        if (_fileSelected < 0)
        {
            if (delta < 0 && HasPrevFilePage())
            {
                RequestFilePage(PrevFileOffset(), FilePageSelect.Last);
                return;
            }

            _fileSelected = delta < 0 ? count - 1 : 0;
        }
        else
        {
            var next = _fileSelected + delta;

            if (next < 0)
            {
                if (HasPrevFilePage())
                {
                    RequestFilePage(PrevFileOffset(), FilePageSelect.Last);
                    return;
                }

                next = 0;
            }
            else if (next >= count)
            {
                if (HasNextFilePage())
                {
                    RequestFilePage(NextFileOffset(), FilePageSelect.First);
                    return;
                }

                next = count - 1;
            }

            _fileSelected = next;
        }

        EnsureFileSelectionVisible();
    }

    private bool HasNextFilePage() =>
        _files.Available && _files.Offset + _files.Items.Count < _files.TotalCount;

    private bool HasPrevFilePage() => _files.Available && _files.Offset > 0;

    private int NextFileOffset() => _files.Offset + Math.Max(1, _files.Items.Count);

    private int PrevFileOffset()
    {
        var pageSize = Math.Max(1, _files.Limit);
        return Math.Max(0, _files.Offset - pageSize);
    }

    /// <summary>让选中行保持在可见范围内（虚拟滚动：滚动位置是页内下标）。</summary>
    private void EnsureFileSelectionVisible()
    {
        if (_fileSelected < 0)
        {
            return;
        }

        var visible = Math.Max(1, _pairLayout.VisibleRows);

        if (_fileSelected < _fileScrollTop)
        {
            _fileScrollTop = _fileSelected;
        }
        else if (_fileSelected >= _fileScrollTop + visible)
        {
            _fileScrollTop = _fileSelected - visible + 1;
        }

        _fileScrollTop = Math.Max(0, _fileScrollTop);
    }
}
