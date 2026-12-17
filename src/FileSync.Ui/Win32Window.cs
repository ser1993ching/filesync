using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>
/// 自绘主窗口（T4.2）：**三区 + 底栏 + 全键盘可达**。
///
/// ### 它是什么、不是什么
///
/// 它是窗口骨架：布局、自绘、键盘导航、取页/翻页的接线都通了，
/// 数据来源只有一个 —— <see cref="HostBridge"/>（命名管道上的行分隔 JSON）。
/// 它**不是**完整的任务管理界面：任务详情、首次预览、冲突中心、设置属于 T4.3–T4.5。
///
/// ### 三条硬约束（来自 <c>docs/UI方案-自绘低内存.md</c> 与 v3 总览）
///
/// <list type="number">
/// <item><b>永不持有全量清单</b>：内存里只有 <see cref="TaskPage"/> 这一页
/// （容量 = 可见行数，翻页就丢掉上一页）。分页永远问 Host 要，UI 不排序、不过滤、不建索引。</item>
/// <item><b>不直接改基线或文件</b>：UI 里没有任何 <c>File</c>/<c>Directory</c> 写操作，
/// 也没有对 Engine / Storage 的引用（<c>ArchitectureTests</c> 卡着）。</item>
/// <item><b>零 UI 框架</b>：<c>UseWPF=false</c> / <c>UseWindowsForms=false</c>，
/// 只有 <c>user32</c> / <c>gdi32</c> / <c>kernel32</c> 的 P/Invoke。</item>
/// </list>
///
/// ### 内存做法（对应规范 §4 的表格）
///
/// <list type="bullet">
/// <item>窗口类背景刷用 <c>COLOR_WINDOW+1</c> 系统刷，<c>WM_ERASEBKGND</c> 返回 1 自己擦 —— 不建自己的 brush；</item>
/// <item>字体/GDI 对象在窗口创建时建一次、<c>WM_DESTROY</c> 才释放，**绝不在 <c>WM_PAINT</c> 里创建**；</item>
/// <item>不做全窗双缓冲（1200×800 位图 ≈ 3.8 MB，占掉整个预算一半），
/// 逐行直绘 + <c>WM_ERASEBKGND</c> 返回 1 + 只画可见行；</item>
/// <item>绘制路径上不拼字符串：行文本用 <c>stackalloc</c> 缓冲拼，
/// 超宽就靠 <c>DrawTextW</c> 的 <c>DT_END_ELLIPSIS</c> 截断。</item>
/// </list>
/// </summary>
internal sealed class Win32Window : IDisposable
{
    private const string WindowClassName = "FileSyncUiWindow";

    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;

    /// <summary>纵向滚动条（列表要能拖）。</summary>
    private const uint WS_VSCROLL = 0x00200000;

    private const int SW_SHOW = 5;
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);
    private const int COLOR_WINDOW_BRUSH = 5;
    private const int TRANSPARENT_BKMODE = 1;

    // 消息

    private const uint WM_PAINT = 0x000F;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private const uint WM_VSCROLL = 0x0115;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_SETFOCUS = 0x0007;

    private const uint SB_LINEUP = 0;
    private const uint SB_LINEDOWN = 1;
    private const uint SB_THUMBPOSITION = 4;
    private const uint SB_THUMBTRACK = 5;

    private const uint DT_LEFT = 0x0000;
    private const uint DT_CENTER = 0x0001;
    private const uint DT_RIGHT = 0x0002;
    private const uint DT_TOP = 0x0000;
    private const uint DT_VCENTER = 0x0004;
    private const uint DT_SINGLELINE = 0x0020;
    private const uint DT_END_ELLIPSIS = 0x8000;
    private const uint DT_NOPREFIX = 0x0800;
    private const uint DT_WORDBREAK = 0x0010;
    private const uint DT_PATH_ELLIPSIS = 0x4000;

    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;

    private const int FW_NORMAL = 400;
    private const int FW_BOLD = 700;

    /// <summary>进度轮询定时器号。</summary>
    private const int ProgressTimerId = 1;

    /// <summary>进度轮询间隔（毫秒）。规范：状态数字最多 2 次/秒刷新。</summary>
    private const int ProgressPollMs = 400;

    private const int DEFAULT_CHARSET = 1;
    private const int CLEARTYPE_QUALITY = 5;

    private const int LWA_ALPHA = 0x2;

    // 配色（规范 §7 S4 要求高对比度；这里取「浅底深字 + 强调蓝」，深色模式属于 T4.5）
    private const uint ColorBackground = 0xFFFFFF;
    private const uint ColorPanel = 0xF7F7F7;
    private const uint ColorText = 0x1A1A1A;
    private const uint ColorMuted = 0x6B6B6B;
    private const uint ColorAccent = 0xD77800;
    private const uint ColorSelection = 0xE8F0FE;
    private const uint ColorWarning = 0x2A2ACD;

    private readonly string _title;
    private readonly string? _pipeName;
    private readonly int _requestedDpi;
    private WindowProc _windowProc;
    private IntPtr _windowHandle;
    private UiLayout _layout = UiLayout.Compute(960, 640);
    private int _dpi = 96;

    // GDI 对象：建一次，全程复用，WM_DESTROY 释放。**不要在 WM_PAINT 里创建**。
    private IntPtr _fontUi;
    private IntPtr _fontMono;
    private IntPtr _fontBold;

    private UiSelection _selection = new();
    private TaskPage _page = TaskPage.Unavailable("尚未向 Host 取数据。");
    private UiRegion _region;
    private bool _showHelp;
    private int _scrollTop;

    /// <summary>预览 / 进度画面的状态（T4.3）。</summary>
    private readonly UiRunView _run = new();

    /// <summary>冲突中心 / 恢复中心 / 日志的状态（T4.4）。</summary>
    private readonly UiCenterView _centers = new();

    /// <summary>设置页的状态（T4.5）。</summary>
    private readonly UiSettingsView _settings = new();

    /// <summary>单行文本输入（设置页新增排除规则用，T4.5）。</summary>
    private readonly UiTextInput _input = new();

    /// <summary>回收区画面的状态（阶段 4）：查看 / 定位 / 还原。</summary>
    private readonly UiRecycleView _recycle = new();

    /// <summary>二次确认状态（预览决策 / 立即恢复 / 还原共用一份）。</summary>
    private readonly UiConfirm _confirm = new();

    /// <summary>预览跑完之后要去的中心（None = 停在预览画面）。</summary>
    private CenterTarget _afterPreview = CenterTarget.None;

    /// <summary>预览差异列表的选中状态（与任务列表分开，互不干扰）。</summary>
    private UiSelection _previewSelection = new();

    /// <summary>当前预览 / 执行对应的任务 id（提交决策时要用）。</summary>
    private string _runTaskId = string.Empty;

    public Win32Window(string title, string? pipeName = null, int requestedDpi = 96)
    {
        _title = title;
        _pipeName = pipeName;
        _requestedDpi = Math.Clamp(requestedDpi, 96, 480);
        _windowProc = OnWindowMessage;
    }

    /// <summary>最近一页数据（测试与诊断用；窗口内不再持有别的清单）。</summary>
    public TaskPage CurrentPage => _page;

    /// <summary>当前选中状态（测试与诊断用）。</summary>
    public UiSelection Selection => _selection;

    /// <summary>当前布局（测试与诊断用）。</summary>
    public UiLayout CurrentLayout => _layout;

    /// <summary>预览 / 进度状态（测试与诊断用）。</summary>
    public UiRunView RunView => _run;

    /// <summary>中心状态（测试与诊断用）。</summary>
    public UiCenterView CenterView => _centers;

    /// <summary>回收区状态（测试与诊断用）。</summary>
    public UiRecycleView RecycleView => _recycle;

    /// <summary>二次确认状态（测试与诊断用）。</summary>
    public UiConfirm Confirm => _confirm;

    /// <summary>设置页状态（测试与诊断用）。</summary>
    public UiSettingsView Settings => _settings;

    public void Dispose()
    {
        _windowProc = null!;
        ReleaseFonts();
    }

    /// <summary>跑消息循环，返回进程退出码。</summary>
    public int Run()
    {
        var instance = GetModuleHandle(null);

        var windowClass = new WindowClassEx
        {
            Style = CS_HREDRAW | CS_VREDRAW,
            WindowProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
            Instance = instance,
            Icon = LoadIcon(IntPtr.Zero, 32512),
            Cursor = LoadCursor(IntPtr.Zero, 32512),
            BackgroundBrush = (IntPtr)(COLOR_WINDOW_BRUSH + 1),
            ClassName = WindowClassName,
            IconSmall = IntPtr.Zero,
        };

        windowClass.Size = (uint)Marshal.SizeOf<WindowClassEx>();

        // RegisterClassExW 要的是 **WNDCLASSEX**（80 字节），不是 11 字段的那个畸形结构体。
        // 用错会静默地把 cbSize 当成 style（T4.6 修的那起错位事故）。
        if (RegisterClassEx(ref windowClass) == 0)
        {
            return Marshal.GetLastWin32Error();
        }

        _windowHandle = CreateWindowEx(
            0,
            WindowClassName,
            _title,
            WS_OVERLAPPEDWINDOW | WS_VSCROLL,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            1100,
            720,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (_windowHandle == IntPtr.Zero)
        {
            return Marshal.GetLastWin32Error();
        }

        _dpi = DetectDpi(_windowHandle);
        CreateFonts(_dpi);

        // 打开窗口就把「当前页」取回来：一次 stats 级别的分页请求，不握全量。
        ReloadPage(0);
        UpdateScrollBar();

        ShowWindow(_windowHandle, SW_SHOW);
        UpdateWindow(_windowHandle);

        var message = default(NativeMessage);
        while (GetMessage(ref message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        return unchecked((int)message.WParam);
    }

    public static void ShowError(string caption, string text) =>
        MessageBox(IntPtr.Zero, text, caption, 0x10);

    // ------------------------------------------------------------------ 消息

    private IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case WM_PAINT:
                Paint(hwnd);
                return IntPtr.Zero;

            case WM_ERASEBKGND:
                // 返回 1 = 已处理。自绘窗口自己擦背景，避免系统刷一遍再被盖掉（闪烁 + 白刷一次）。
                return 1;

            case WM_SIZE:
                OnSize(hwnd);
                return IntPtr.Zero;

            case WM_DPICHANGED:
                OnDpiChanged(hwnd, wParam);
                return IntPtr.Zero;

            case WM_GETMINMAXINFO:
                OnGetMinMaxInfo(lParam);
                return IntPtr.Zero;

            case WM_KEYDOWN:
                OnKeyDown(hwnd, wParam);
                return IntPtr.Zero;

            case WM_CHAR:
                OnChar(wParam);
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                OnLeftButtonDown(lParam);
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
                OnMouseWheel(hwnd, wParam);
                return IntPtr.Zero;

            case WM_VSCROLL:
                OnScroll(hwnd, wParam);
                return IntPtr.Zero;

            case WM_TIMER:
                OnTimer(hwnd);
                return IntPtr.Zero;

            case WM_SETFOCUS:
                InvalidateRect(hwnd, IntPtr.Zero, false);
                return IntPtr.Zero;

            case WM_CLOSE:
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                ReleaseFonts();
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProc(hwnd, message, wParam, lParam);
        }
    }

    private void OnSize(IntPtr hwnd)
    {
        _layout = UiLayout.Compute(
            ClientWidth(hwnd),
            ClientHeight(hwnd),
            _dpi);

        // 可见行数变了 → 当前页容量也变了：重新按同样起点取一页（不预取、不缓存旧页）。
        ReloadPage(_selection.PageOffset);
        UpdateScrollBar();
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnDpiChanged(IntPtr hwnd, IntPtr wParam)
    {
        _dpi = (int)((long)wParam & 0xFFFF);

        ReleaseFonts();
        CreateFonts(_dpi);

        // 规范 S4：窗口缩放/换屏后重算布局，125%/150% 下不模糊。
        _layout = UiLayout.Compute(ClientWidth(hwnd), ClientHeight(hwnd), _dpi);
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnGetMinMaxInfo(IntPtr lParam)
    {
        // 最小窗口尺寸：勉强放得下两栏。太小的话布局会退化成一列，自绘会很难看。
        //
        // 写的是 ptMinTrackSize（偏移 24 处的 POINT）。旧代码写的 MinTrackX/MinTrackY
        // 落在偏移 32/36，既不是 ptMinTrackSize 也不是 ptMaxTrackSize —— 等于从来没生效过。
        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MinTrackSize.X = 480;
        info.MinTrackSize.Y = 320;
        Marshal.StructureToPtr(info, lParam, false);
    }

    private void OnKeyDown(IntPtr hwnd, IntPtr wParam)
    {
        var shift = (GetKeyState(0x10) & 0x8000) != 0;
        var action = UiKeyMap.Translate((int)wParam, shift);

        // 二次确认浮层是最上面的一层：它没关掉之前，下面的键一律不生效。
        // （规范 §5：破坏性操作要二次确认；确认层必须「独占」键盘。）
        if (_confirm.Active)
        {
            switch (action)
            {
                case UiAction.Yes:
                    OnConfirmAccepted();
                    break;
                case UiAction.No:
                case UiAction.Escape:
                    _confirm.Cancel();
                    _run.Notify("已取消；什么都没做。");
                    break;
                default:
                    break;
            }

            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        if (_showHelp && action == UiAction.Escape)
        {
            // Esc 先关掉最上面那一层，而不是直接退出 —— 用户按 Esc 通常是想撤销当前动作。
            _showHelp = false;
            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        switch (CurrentScreen())
        {
            case UiScreen.TaskList:
                HandleTaskListKey(hwnd, action);
                break;

            case UiScreen.Preview:
                HandlePreviewKey(hwnd, action);
                break;

            case UiScreen.Progress:
                HandleProgressKey(hwnd, action);
                break;

            case UiScreen.ConflictCenter:
                HandleConflictKey(hwnd, action);
                break;

            case UiScreen.RecoveryCenter:
                HandleRecoveryKey(hwnd, action);
                break;

            case UiScreen.LogView:
                HandleLogKey(hwnd, action);
                break;

            case UiScreen.Settings:
                HandleSettingsKey(hwnd, action);
                break;

            case UiScreen.RecycleCenter:
                HandleRecycleKey(hwnd, action);
                break;

            default:
                break;
        }

        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    /// <summary>当前画面（运行画面与中心画面各管各的，取「最近打开的那个」）。</summary>
    private UiScreen CurrentScreen()
    {
        if (_run.Screen != UiScreen.TaskList)
        {
            return _run.Screen;
        }

        // 打开一张子画面时**它自己不负责**把别的子画面收回去（三个视图各管各的状态），
        // 所以这里三个都要看：谁不在 TaskList 状态，它就是当前画面。
        // 顺序是为了「万一同时开着」时不随机 —— 实际不会发生，原因逐条写在这里：
        //   · 从任务列表按 S / T 进子画面时，必然是列表态（Esc 已经让上一个子画面 BackToTasks）；
        //   · 子画面里按键只在自己的 HandleXxxKey 里分派，别的画面收不到打开指令；
        //   · 界面上没有「子画面里再开另一个子画面」的入口。
        // 若哪天加了这种入口，**在那里**先 BackToTasks 再 Open，别指望这里兜底。
        if (_centers.Screen != UiScreen.TaskList)
        {
            return _centers.Screen;
        }

        if (_settings.Screen != UiScreen.TaskList)
        {
            return _settings.Screen;
        }

        return _recycle.Screen;
    }

    /// <summary>
    /// 字符输入（T4.5 设置页）。
    ///
    /// 只在**输入态**吃字符；其余时候一律丢弃（窗口其它地方没有文本框）。
    /// Backspace 走这里（0x08 是控制字符，WM_KEYDOWN 那边不处理）。
    /// </summary>
    private void OnChar(IntPtr wParam)
    {
        if (!_input.Active)
        {
            return;
        }

        var ch = (char)(wParam.ToInt64() & 0xFFFF);

        if (ch == UiKeyMap.VkBack)
        {
            _input.Backspace();
        }
        else
        {
            _input.Append(ch);
        }

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>任务列表画面的按键。</summary>
    private void HandleTaskListKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.MoveUp:
                MoveSelection(-1);
                break;

            case UiAction.MoveDown:
                MoveSelection(1);
                break;

            case UiAction.PageUp:
                MoveSelection(-_layout.VisibleRows);
                break;

            case UiAction.PageDown:
                MoveSelection(_layout.VisibleRows);
                break;

            case UiAction.Home:
                JumpTo(0);
                break;

            case UiAction.End:
                JumpTo(int.MaxValue);
                break;

            case UiAction.FocusNext:
                _region = UiKeyMap.NextRegion(_region);
                break;

            case UiAction.FocusPrevious:
                _region = UiKeyMap.NextRegion(_region, backwards: true);
                break;

            case UiAction.Refresh:
                ReloadPage(_selection.PageOffset);
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Confirm:
                // Enter = 打开这个任务的首次同步预览（只读）。
                StartPreview(CenterTarget.None);
                break;

            case UiAction.OpenConflicts:
                // 冲突中心：先跑一次只读预览（冲突来自那一轮的判定结果），
                // 预览跑完自动进冲突中心。
                StartPreview(CenterTarget.Conflicts);
                break;

            case UiAction.OpenRecovery:
                OpenRecoveryCenter();
                break;

            case UiAction.OpenLogs:
                OpenLogView();
                break;

            case UiAction.OpenSettings:
                OpenSettings();
                break;

            case UiAction.OpenRecycle:
                OpenRecycleCenter();
                break;

            case UiAction.Escape:
                DestroyWindow(hwnd);
                return;

            default:
                return;
        }
    }

    /// <summary>预览画面的按键（1–5 选策略、Enter 确认、翻页看差异）。</summary>
    private void HandlePreviewKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.Select1:
                _run.SelectDecision(IpcDecision.KeepBoth);
                break;

            case UiAction.Select2:
                _run.SelectDecision(IpcDecision.PreferA);
                break;

            case UiAction.Select3:
                _run.SelectDecision(IpcDecision.PreferB);
                break;

            case UiAction.Select4:
                _run.SelectDecision(IpcDecision.NewOnly);
                break;

            case UiAction.Select5:
                _run.SelectDecision(IpcDecision.Skip);
                break;

            case UiAction.Confirm:
                {
                    var text = _run.TryBeginDecisionConfirm();

                    if (text is not null)
                    {
                        _confirm.Open(UiConfirmKind.Decision, text);
                    }

                    break;
                }

            case UiAction.MoveUp:
                MovePreviewSelection(-1);
                break;

            case UiAction.MoveDown:
                MovePreviewSelection(1);
                break;

            case UiAction.PageUp:
                MovePreviewSelection(-_layout.VisibleRows);
                break;

            case UiAction.PageDown:
                MovePreviewSelection(_layout.VisibleRows);
                break;

            case UiAction.Refresh:
                PollProgress();
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _run.BackToTasks();
                _previewSelection = new UiSelection();
                break;

            default:
                return;
        }
    }

    /// <summary>进度画面的按键。</summary>
    private void HandleProgressKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.Refresh:
                PollProgress();
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                // 回任务列表；**不取消运行** —— 后台那一轮继续跑，Host 侧管它。
                _run.BackToTasks();

                // 用户已经离开了：预览跑完也不要再把他拽回冲突中心。
                _afterPreview = CenterTarget.None;
                break;

            default:
                return;
        }
    }

    /// <summary>冲突中心的按键。</summary>
    private void HandleConflictKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.MoveDown:
                LoadConflictPage(_centers.ConflictOffset + _layout.PageSize);
                break;

            case UiAction.MoveUp:
                LoadConflictPage(Math.Max(0, _centers.ConflictOffset - _layout.PageSize));
                break;

            case UiAction.PageDown:
                LoadConflictPage(_centers.ConflictOffset + _layout.PageSize);
                break;

            case UiAction.PageUp:
                LoadConflictPage(Math.Max(0, _centers.ConflictOffset - _layout.PageSize));
                break;

            case UiAction.Refresh:
                LoadConflictPage(_centers.ConflictOffset);
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _centers.BackToTasks();
                break;

            default:
                return;
        }
    }

    /// <summary>恢复中心的按键。</summary>
    private void HandleRecoveryKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.MoveDown:
                LoadRecoveryPage(_centers.RecoveryOffset + _layout.PageSize);
                break;

            case UiAction.MoveUp:
                LoadRecoveryPage(Math.Max(0, _centers.RecoveryOffset - _layout.PageSize));
                break;

            case UiAction.PageDown:
                LoadRecoveryPage(_centers.RecoveryOffset + _layout.PageSize);
                break;

            case UiAction.PageUp:
                LoadRecoveryPage(Math.Max(0, _centers.RecoveryOffset - _layout.PageSize));
                break;

            case UiAction.Confirm:
                {
                    // 「立即恢复」是**写操作**（可能重放提交、删临时文件、推进基线），
                    // 所以必须二次确认。
                    var pending = _centers.RecoverySummary?.PendingCount ?? 0;

                    if (pending == 0)
                    {
                        _centers.Notify("没有未完成的操作，不需要恢复。");
                        break;
                    }

                    _confirm.Open(
                        UiConfirmKind.RunRecovery,
                        $"将立即执行一次恢复：最多 {pending} 个未完成操作会被取证判定，"
                        + "可能重放提交、删除临时文件并推进基线。");

                    break;
                }

            case UiAction.Refresh:
                LoadRecoveryPage(_centers.RecoveryOffset);
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _centers.BackToTasks();
                break;

            default:
                return;
        }
    }

    /// <summary>日志画面的按键。</summary>
    private void HandleLogKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.MoveDown:
                if (_centers.MoveLogFile(1))
                {
                    LoadLogTail();
                }

                break;

            case UiAction.MoveUp:
                if (_centers.MoveLogFile(-1))
                {
                    LoadLogTail();
                }

                break;

            case UiAction.PageDown:
                _centers.ScrollLogLines(_layout.VisibleRows, _layout.VisibleRows);
                break;

            case UiAction.PageUp:
                _centers.ScrollLogLines(-_layout.VisibleRows, _layout.VisibleRows);
                break;

            case UiAction.Confirm:
                LoadLogTail();
                break;

            case UiAction.Refresh:
                LoadLogFiles();
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _centers.BackToTasks();
                break;

            default:
                return;
        }
    }

    /// <summary>设置页的按键（T4.5）。</summary>
    private void HandleSettingsKey(IntPtr hwnd, UiAction action)
    {
        // 输入态独占键盘：只有 Enter（提交）、Esc（取消）有效（Backspace 走 WM_CHAR 分支）。
        if (_input.Active)
        {
            switch (action)
            {
                case UiAction.Confirm:
                    SubmitNewRule();
                    break;

                case UiAction.Escape:
                    _input.Close();
                    _settings.CancelAdd();
                    break;

                default:
                    break;
            }

            return;
        }

        switch (action)
        {
            case UiAction.MoveDown:
                _settings.MoveSelection(1);
                break;

            case UiAction.MoveUp:
                _settings.MoveSelection(-1);
                break;

            case UiAction.AddRule:
                _settings.BeginAdd();
                _input.Open();
                break;

            case UiAction.RemoveRule:
                RemoveSelectedRule();
                break;

            case UiAction.Confirm:
                // Enter：重新取一次设置（刷新）。
                LoadSettings();
                break;

            case UiAction.Refresh:
                LoadSettings();
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _settings.BackToTasks();
                break;

            default:
                return;
        }
    }

    /// <summary>回收区画面的按键。</summary>
    private void HandleRecycleKey(IntPtr hwnd, UiAction action)
    {
        switch (action)
        {
            case UiAction.MoveDown:
                if (_recycle.MoveSelection(1))
                {
                    LoadRecycleDetail();
                }

                break;

            case UiAction.MoveUp:
                if (_recycle.MoveSelection(-1))
                {
                    LoadRecycleDetail();
                }

                break;

            case UiAction.PageDown:
                LoadRecyclePage(_recycle.NextPageOffset());
                break;

            case UiAction.PageUp:
                LoadRecyclePage(_recycle.PreviousPageOffset());
                break;

            case UiAction.Home:
                LoadRecyclePage(0);
                break;

            case UiAction.End:
                LoadRecyclePage(_recycle.NextPageOffset());
                break;

            case UiAction.Confirm:
                {
                    // ★ 还原是**写操作**：先攒确认正文（这一步不写），拿到正文才开确认层。
                    var text = _recycle.TryBeginRestoreConfirm();

                    if (text is not null)
                    {
                        _confirm.Open(UiConfirmKind.RestoreRecycle, text);
                    }

                    break;
                }

            case UiAction.Refresh:
                LoadRecyclePage(_recycle.Offset);
                break;

            case UiAction.OpenRecycle:
                // T：在 A / B / 两侧之间切。纯筛选，不改任何东西。
                _recycle.CycleSide();
                LoadRecyclePage(0);
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _recycle.BackToTasks();
                break;

            default:
                return;
        }
    }

    /// <summary>打开设置页。</summary>
    private void OpenSettings()
    {
        var selected = _selection.SelectedIndex;

        if (selected < 0 || selected >= _page.Items.Count)
        {
            _run.Notify("先选中一个任务再按 S。");
            return;
        }

        var task = _page.Items[selected];

        _settings.Open(task.TaskId, task.Name);
        LoadSettings();
    }

    /// <summary>取设置（只读）。</summary>
    private void LoadSettings()
    {
        if (_settings.TaskId is null)
        {
            return;
        }

        var (response, error) = HostBridge.Send<GetTaskSettingsResponse>(
            new GetTaskSettingsRequest { TaskId = _settings.TaskId },
            _pipeName);

        if (response?.Settings is null)
        {
            _settings.Fail(error ?? "取不到任务设置。");
            return;
        }

        _settings.ApplySettings(response.Settings);
    }

    /// <summary>提交新规则（写入走 Host 校验）。</summary>
    private void SubmitNewRule()
    {
        var pattern = _input.Text.Trim();

        _input.Close();

        if (pattern.Length == 0)
        {
            _settings.CancelAdd();
            _settings.Fail("规则不能为空。");
            return;
        }

        if (_settings.TaskId is null)
        {
            _settings.CancelAdd();
            return;
        }

        var (response, error) = HostBridge.Send<AddExcludeRuleResponse>(
            new AddExcludeRuleRequest { TaskId = _settings.TaskId, Pattern = pattern },
            _pipeName);

        if (response?.Settings is null)
        {
            _settings.Fail(error ?? "Host 拒绝了这条规则。");
            return;
        }

        _settings.ApplySettings(response.Settings);
        _settings.Notify($"已新增排除规则：{pattern}（下次同步生效；被排除的路径不参与判定，也不会产生删除）。");
    }

    /// <summary>删除选中的规则（写入走 Host）。</summary>
    private void RemoveSelectedRule()
    {
        var pattern = _settings.SelectedPattern();

        if (pattern is null)
        {
            _settings.Notify("没有选中的规则。");
            return;
        }

        if (_settings.TaskId is null)
        {
            return;
        }

        var (response, error) = HostBridge.Send<RemoveExcludeRuleResponse>(
            new RemoveExcludeRuleRequest { TaskId = _settings.TaskId, Pattern = pattern },
            _pipeName);

        if (response?.Settings is null)
        {
            _settings.Fail(error ?? "Host 拒绝了删除请求。");
            return;
        }

        _settings.ApplySettings(response.Settings);
        _settings.Notify($"已删除排除规则：{pattern}（下次同步生效；被排除过的文件会按正常三方判定回来）。");
    }

    /// <summary>二次确认被接受（Y）：按种类分别执行。</summary>
    private void OnConfirmAccepted()
    {
        var kind = _confirm.Kind;

        if (!_confirm.Confirm())
        {
            return;
        }

        switch (kind)
        {
            case UiConfirmKind.Decision:
                SubmitDecision();
                break;

            case UiConfirmKind.RunRecovery:
                RunRecoveryNow();
                break;

            case UiConfirmKind.RestoreRecycle:
                RestoreRecycleNow();
                break;

            default:
                break;
        }
    }

    private void OnLeftButtonDown(IntPtr lParam)
    {
        var point = UnpackPoint(lParam);

        // 鼠标只做「点中一行就选中它」（规范 §4：不做 hover、不做动画）。
        if (point.X < _layout.DetailLeft
            || point.Y >= _layout.DetailTop + _layout.DetailHeight)
        {
            return;
        }

        var row = (point.Y - _layout.DetailTop) / Math.Max(1, _layout.RowHeight);

        if (row < 0 || row >= _page.Items.Count)
        {
            return;
        }

        _selection.Load(_selection.PageOffset, _page.Items.Count, _page.TotalCount, _selection.PageOffset + row);
        _region = UiRegion.Detail;
        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    private void OnMouseWheel(IntPtr hwnd, IntPtr wParam)
    {
        var delta = (short)(((long)wParam >> 16) & 0xFFFF);
        MoveSelection(delta > 0 ? -1 : 1);
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnScroll(IntPtr hwnd, IntPtr wParam)
    {
        var code = (uint)((long)wParam & 0xFFFF);

        switch (code)
        {
            case SB_LINEUP:
                MoveSelection(-1);
                break;

            case SB_LINEDOWN:
                MoveSelection(1);
                break;

            case SB_THUMBTRACK:
            case SB_THUMBPOSITION:
                {
                    var position = (int)(((long)wParam >> 16) & 0xFFFF);
                    JumpTo(position);
                    break;
                }

            default:
                return;
        }

        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    // ------------------------------------------------------------------ 导航

    private void MoveSelection(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var before = _selection.SelectedIndex;
        var direction = delta < 0 ? -1 : 1;

        _selection.Move(delta);

        if (_selection.NeedsPageReload)
        {
            // 越过页边界：换页（问 Host 要下一块），不预取。
            var nextOffset = delta < 0
                ? Math.Max(0, _selection.PageOffset - _layout.PageSize)
                : _selection.PageOffset + _layout.PageSize;

            ReloadPage(nextOffset, followDirection: direction);
            return;
        }

        if (before != _selection.SelectedIndex)
        {
            _scrollTop = _selection.SelectedIndex;
        }
    }

    private void JumpTo(int absoluteIndex)
    {
        var target = Math.Clamp(
            absoluteIndex == int.MaxValue ? Math.Max(0, _page.TotalCount - 1) : absoluteIndex,
            0,
            Math.Max(0, _page.TotalCount - 1));

        var pageStart = (target / Math.Max(1, _layout.PageSize)) * Math.Max(1, _layout.PageSize);

        ReloadPage(pageStart, keepAbsolute: target);
    }

    /// <summary>
    /// 取一页（替换掉内存里那一页 —— 这是「永不持有全量清单」的实现点）。
    /// </summary>
    /// <param name="offset">起始下标。</param>
    /// <param name="keepAbsolute">换页后想保持的绝对选中下标（-1 = 选页首）。</param>
    /// <param name="followDirection">换页后按方向接续（-1 选页尾 / +1 选页首）。</param>
    private void ReloadPage(int offset, int keepAbsolute = -1, int followDirection = 0)
    {
        var safeOffset = Math.Max(0, offset);
        var limit = Math.Max(1, _layout.PageSize);

        _page = HostBridge.LoadFirstPage(_pipeName, safeOffset, limit);

        if (!_page.Available)
        {
            _selection = new UiSelection();
            _scrollTop = 0;
            return;
        }

        _selection.Load(_page.Offset, _page.Items.Count, _page.TotalCount, keepAbsolute);

        if (keepAbsolute < 0 && followDirection != 0)
        {
            // 按方向接续：↑ 越过页首 → 上一页的页尾；↓ 越过页尾 → 下一页的页首。
            _selection.LoadFollowing();
        }

        _scrollTop = _selection.SelectedIndex;
    }

    private void UpdateScrollBar()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        var total = Math.Max(1, _page.TotalCount);
        var page = Math.Max(1, _layout.PageSize);
        var position = Math.Clamp(_selection.PageOffset, 0, Math.Max(0, total - 1));

        SetScrollRange(_windowHandle, 1, 0, Math.Max(0, total - 1), true);
        SetScrollPos(_windowHandle, 1, position, true);
        GC.KeepAlive(page);
    }

    // ---------------------------------------------------------------- 预览 / 进度

    /// <summary>
    /// 启动一次只读预览（任务列表里按 Enter，或按 C 去冲突中心）。
    ///
    /// 这是**首次同步的强制只读步骤**：不预览就没有决策，决策不了就不能执行。
    /// UI 自己不发任何写命令，只发一条「开始预览」。
    /// </summary>
    /// <param name="after">预览跑完之后要去哪个中心。</param>
    private void StartPreview(CenterTarget after)
    {
        var selected = _selection.SelectedIndex;

        if (selected < 0 || selected >= _page.Items.Count)
        {
            _run.Notify("先选中一个任务再按 Enter。");
            return;
        }

        var task = _page.Items[selected];

        var (response, error) = HostBridge.Send<StartPreviewResponse>(
            new StartPreviewRequest { TaskId = task.TaskId },
            _pipeName);

        if (response is null || response.RunId is null)
        {
            _run.Fail(error ?? "Host 没有受理预览请求。");
            return;
        }

        _runTaskId = task.TaskId;
        _run.BeginPreview(response.RunId);
        _previewSelection = new UiSelection();
        _afterPreview = after;

        StartProgressTimer();
    }

    /// <summary>
    /// 轮询一次运行进度（定时器与 F5 都走它）。
    /// </summary>
    private void PollProgress()
    {
        if (_run.RunId is null)
        {
            return;
        }

        var (response, error) = HostBridge.Send<GetRunProgressResponse>(
            new GetRunProgressRequest { RunId = _run.RunId },
            _pipeName);

        if (response is null || response.Progress is null)
        {
            _run.Fail(error ?? "取不到运行进度。");
            StopProgressTimer();
            return;
        }

        var previous = _run.Phase;

        _run.ApplyProgress(response.Progress);

        // 预览刚跑完 → 取第一页差异（统计与明细都在这一页里）。
        if (_run.Screen == UiScreen.Preview
            && previous != IpcRunPhase.Completed
            && _run.Phase == IpcRunPhase.Completed
            && _run.Summary is not null)
        {
            LoadPreviewPage(0);
        }

        // 预览是为了去冲突中心：跑完就切过去。
        if (_afterPreview == CenterTarget.Conflicts && _run.Phase == IpcRunPhase.Completed)
        {
            _afterPreview = CenterTarget.None;
            _run.BackToTasks();
            OpenConflictCenter();
        }

        if (_run.Finished)
        {
            StopProgressTimer();
        }
    }

    /// <summary>打开冲突中心（冲突来自最近一次预览）。</summary>
    private void OpenConflictCenter()
    {
        if (_run.RunId is null || _runTaskId.Length == 0)
        {
            _centers.OpenConflictShell();
            return;
        }

        _centers.OpenConflicts(_runTaskId, CurrentTaskName());
        LoadConflictPage(0);
    }

    /// <summary>取冲突中心的一页。</summary>
    private void LoadConflictPage(int offset)
    {
        if (_run.RunId is null)
        {
            return;
        }

        var limit = Math.Max(1, _layout.PageSize);

        var (response, error) = HostBridge.Send<ListConflictsResponse>(
            new ListConflictsRequest
            {
                RunId = _run.RunId,
                Offset = Math.Max(0, offset),
                Limit = limit,
            },
            _pipeName);

        if (response is null)
        {
            _centers.Fail(error ?? "取不到冲突列表。");
            return;
        }

        _centers.ApplyConflicts(
            response.Page.Items,
            response.Page.TotalCount,
            response.Page.Offset,
            response.Policy);
    }

    /// <summary>打开恢复中心（只读）。</summary>
    private void OpenRecoveryCenter()
    {
        var selected = _selection.SelectedIndex;

        if (selected < 0 || selected >= _page.Items.Count)
        {
            _run.Notify("先选中一个任务再按 R。");
            return;
        }

        var task = _page.Items[selected];

        _centers.OpenRecovery(task.TaskId, task.Name);
        LoadRecoveryPage(0);
    }

    /// <summary>取恢复中心的一页（只读）。</summary>
    private void LoadRecoveryPage(int offset)
    {
        if (_centers.TaskId is null)
        {
            return;
        }

        var limit = Math.Max(1, _layout.PageSize);

        var (response, error) = HostBridge.Send<GetRecoveryResponse>(
            new GetRecoveryRequest
            {
                TaskId = _centers.TaskId,
                Offset = Math.Max(0, offset),
                Limit = limit,
            },
            _pipeName);

        if (response is null)
        {
            _centers.Fail(error ?? "取不到恢复中心的数据。");
            return;
        }

        _centers.ApplyRecovery(
            response.Page.Items,
            response.Page.TotalCount,
            response.Page.Offset,
            response.Summary);
    }

    /// <summary>立即执行一次恢复（**写操作**，已二次确认）。</summary>
    private void RunRecoveryNow()
    {
        if (_centers.TaskId is null)
        {
            return;
        }

        var (response, error) = HostBridge.Send<RunRecoveryResponse>(
            new RunRecoveryRequest { TaskId = _centers.TaskId },
            _pipeName);

        if (response?.Report is null)
        {
            _centers.Fail(error ?? "恢复没跑起来。");
            return;
        }

        _centers.ApplyRecoveryReport(response.Report);
        LoadRecoveryPage(0);
    }

    /// <summary>打开日志画面。</summary>
    private void OpenLogView()
    {
        var selected = _selection.SelectedIndex;

        if (selected < 0 || selected >= _page.Items.Count)
        {
            _run.Notify("先选中一个任务再按 L。");
            return;
        }

        var task = _page.Items[selected];

        _centers.OpenLogs(task.TaskId, task.Name);
        LoadLogFiles();
    }

    /// <summary>列日志文件。</summary>
    private void LoadLogFiles()
    {
        if (_centers.TaskId is null)
        {
            return;
        }

        var (response, error) = HostBridge.Send<ListLogsResponse>(
            new ListLogsRequest { TaskId = _centers.TaskId },
            _pipeName);

        if (response is null)
        {
            _centers.Fail(error ?? "取不到日志列表。");
            return;
        }

        _centers.ApplyLogFiles(response.Files);

        if (_centers.LogFileIndex >= 0)
        {
            LoadLogTail();
        }
    }

    /// <summary>读选中日志文件的尾部。</summary>
    private void LoadLogTail()
    {
        if (_centers.TaskId is null
            || _centers.LogFileIndex < 0
            || _centers.LogFileIndex >= _centers.LogFiles.Count)
        {
            return;
        }

        var file = _centers.LogFiles[_centers.LogFileIndex];

        var (response, error) = HostBridge.Send<GetLogTailResponse>(
            new GetLogTailRequest
            {
                TaskId = _centers.TaskId,
                FileName = file.Name,
                Lines = 500,
            },
            _pipeName);

        if (response is null)
        {
            _centers.Fail(error ?? "读不到日志内容。");
            return;
        }

        _centers.ApplyLogLines(response.Lines);
    }

    /// <summary>打开回收区画面（查看 / 定位 / 还原）。</summary>
    private void OpenRecycleCenter()
    {
        var selected = _selection.SelectedIndex;

        if (selected < 0 || selected >= _page.Items.Count)
        {
            _run.Notify("先选中一个任务再按 T。");
            return;
        }

        var task = _page.Items[selected];

        _recycle.Open(task.TaskId, task.Name);
        LoadRecyclePage(0);
    }

    /// <summary>取回收区的一页（**只读**：只发 ListRecycle）。</summary>
    private void LoadRecyclePage(int offset)
    {
        if (_recycle.TaskId is null)
        {
            return;
        }

        var limit = Math.Max(1, _layout.PageSize);

        var (response, error) = HostBridge.Send<ListRecycleResponse>(
            new ListRecycleRequest
            {
                TaskId = _recycle.TaskId,
                Side = _recycle.Side,
                Offset = Math.Max(0, offset),
                Limit = limit,
            },
            _pipeName);

        if (response is null)
        {
            _recycle.Fail(error ?? "取不到回收区列表。");
            return;
        }

        _recycle.ApplyPage(
            response.Page.Items,
            response.Page.TotalCount,
            response.Page.Offset,
            limit,
            response.Summary);
    }

    /// <summary>取选中条目的实地信息（**只读**：只发 GetRecycleEntry）。</summary>
    private void LoadRecycleDetail()
    {
        if (_recycle.TaskId is null || _recycle.Selected is not { } entry)
        {
            return;
        }

        var (response, error) = HostBridge.Send<GetRecycleEntryResponse>(
            new GetRecycleEntryRequest
            {
                TaskId = _recycle.TaskId,
                Side = entry.Side,
                RecyclePath = entry.RecyclePath,
            },
            _pipeName);

        if (response is null)
        {
            _recycle.Fail(error ?? "取不到条目信息。");
            return;
        }

        _recycle.ApplyDetail(response);
    }

    /// <summary>执行还原（**写操作**，已二次确认）。</summary>
    private void RestoreRecycleNow()
    {
        if (_recycle.TaskId is null || _recycle.Selected is not { } entry)
        {
            return;
        }

        var (response, error) = HostBridge.Send<RestoreRecycleEntryResponse>(
            new RestoreRecycleEntryRequest
            {
                TaskId = _recycle.TaskId,
                Side = entry.Side,
                RecyclePath = entry.RecyclePath,
                TargetPath = _recycle.TargetPath,
            },
            _pipeName);

        if (response is null)
        {
            _recycle.Fail(error ?? "还原没跑起来。源文件仍在回收区原处。");
            return;
        }

        _recycle.ApplyRestore(response);

        // 还原成功后回收区里已经没这条了：重新取当前页（不假设它一定成功）。
        if (response.Succeeded)
        {
            LoadRecyclePage(_recycle.Offset);
        }
    }

    /// <summary>当前选中任务的显示名（中心的标题用）。</summary>
    private string CurrentTaskName()
    {
        var selected = _selection.SelectedIndex;

        return selected >= 0 && selected < _page.Items.Count ? _page.Items[selected].Name : string.Empty;
    }

    /// <summary>取预览差异的一页（只保留这一页）。</summary>
    private void LoadPreviewPage(int offset)
    {
        if (_run.RunId is null)
        {
            return;
        }

        var limit = Math.Max(1, _layout.PageSize);

        var (response, error) = HostBridge.Send<GetPreviewPageResponse>(
            new GetPreviewPageRequest
            {
                RunId = _run.RunId,
                Offset = Math.Max(0, offset),
                Limit = limit,
            },
            _pipeName);

        if (response is null || response.Summary is null)
        {
            _run.Fail(error ?? "取不到预览差异。");
            return;
        }

        _run.ApplyPreviewPage(response.Summary, response.Page.Items, response.Page.TotalCount, response.Page.Offset);
        _previewSelection.Load(response.Page.Offset, response.Page.Items.Count, response.Page.TotalCount);
    }

    /// <summary>提交决策（确认层里按 Y）。</summary>
    private void SubmitDecision()
    {
        var decision = _run.Decision ?? IpcDecision.KeepBoth;
        var fingerprint = _run.Summary?.Fingerprint ?? string.Empty;

        if (_run.RunId is null || fingerprint.Length == 0)
        {
            _run.Fail("预览信息不完整，无法提交决策（请重新预览）。");
            return;
        }

        var (response, error) = HostBridge.Send<StartSyncResponse>(
            new StartSyncRequest
            {
                TaskId = _runTaskId,
                PreviewRunId = _run.RunId,
                Fingerprint = fingerprint,
                Decision = decision,
            },
            _pipeName);

        if (response is null)
        {
            _run.Fail(error ?? "Host 拒绝了决策请求。");
            return;
        }

        if (!response.Accepted || response.RunId is null)
        {
            // 「不同步」：合法的决策结果，没有运行，也没有写操作。
            _run.BackToTasks();
            _run.Notify("已按「不同步」放弃本轮（未做任何写操作）。");
            return;
        }

        _run.BeginExecute(response.RunId);
        StartProgressTimer();
    }

    /// <summary>预览差异列表的上下移动（越界就换页，不预取）。</summary>
    private void MovePreviewSelection(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        _previewSelection.Move(delta);

        if (!_previewSelection.NeedsPageReload)
        {
            return;
        }

        var nextOffset = delta < 0
            ? Math.Max(0, _previewSelection.PageOffset - _layout.PageSize)
            : _previewSelection.PageOffset + _layout.PageSize;

        LoadPreviewPage(nextOffset);

        if (_previewSelection.PageCount > 0)
        {
            _previewSelection.LoadFollowing();
        }
    }

    /// <summary>开 / 关进度轮询定时器。</summary>
    private void StartProgressTimer()
    {
        if (_windowHandle != IntPtr.Zero)
        {
            SetTimer(_windowHandle, ProgressTimerId, ProgressPollMs, IntPtr.Zero);
        }
    }

    private void StopProgressTimer()
    {
        if (_windowHandle != IntPtr.Zero)
        {
            KillTimer(_windowHandle, ProgressTimerId);
        }
    }

    private void OnTimer(IntPtr hwnd)
    {
        PollProgress();
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    // ------------------------------------------------------------------ 绘制

    private void Paint(IntPtr hwnd)
    {
        var paint = default(PaintStruct);
        var dc = BeginPaint(hwnd, ref paint);

        if (dc == IntPtr.Zero)
        {
            return;
        }

        try
        {
            SetBkMode(dc, TRANSPARENT_BKMODE);

            var client = new Rect
            {
                Left = 0,
                Top = 0,
                Right = _layout.ClientWidth,
                Bottom = _layout.ClientHeight,
            };

            // 背景：整块擦成面板色（WM_ERASEBKGND 已返回 1，系统没替我们刷）。
            DrawPanel(dc, client, ColorBackground);

            DrawTitle(dc);

            switch (CurrentScreen())
            {
                case UiScreen.Preview:
                    DrawPreviewSummary(dc);
                    DrawPreviewList(dc);
                    DrawDecisionBar(dc);
                    break;

                case UiScreen.Progress:
                    DrawProgressSummary(dc);
                    DrawProgressDetail(dc);
                    DrawActionBar(dc);
                    break;

                case UiScreen.ConflictCenter:
                    DrawConflictSummary(dc);
                    DrawConflictList(dc);
                    DrawCenterActionBar(dc, _centers.Status, _centers.Problem);
                    break;

                case UiScreen.RecoveryCenter:
                    DrawRecoverySummary(dc);
                    DrawRecoveryList(dc);
                    DrawCenterActionBar(dc, _centers.Status, _centers.Problem);
                    break;

                case UiScreen.LogView:
                    DrawLogSummary(dc);
                    DrawLogList(dc);
                    DrawCenterActionBar(dc, _centers.Status, _centers.Problem);
                    break;

                case UiScreen.Settings:
                    DrawSettingsSummary(dc);
                    DrawSettingsRules(dc);
                    DrawSettingsActionBar(dc);
                    break;

                case UiScreen.RecycleCenter:
                    DrawRecycleSummary(dc);
                    DrawRecycleList(dc);
                    DrawCenterActionBar(dc, _recycle.Status, _recycle.Problem);
                    break;

                default:
                    DrawSummary(dc);
                    DrawDetail(dc);
                    DrawActionBar(dc);
                    break;
            }

            if (_showHelp)
            {
                DrawHelpOverlay(dc);
            }

            if (_confirm.Active)
            {
                DrawConfirmOverlay(dc);
            }
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

    private void DrawTitle(IntPtr dc)
    {
        var rect = new Rect { Left = 12, Top = 4, Right = _layout.ClientWidth - 12, Bottom = 24 };
        var text = CurrentScreen() switch
        {
            UiScreen.Preview => "FileSync — 首次同步预览（只读）",
            UiScreen.Progress => $"FileSync — 运行进度  {PhaseText(_run.Phase)}",
            UiScreen.ConflictCenter => $"FileSync — 冲突中心  {_centers.TaskName}",
            UiScreen.RecoveryCenter => $"FileSync — 恢复中心  {_centers.TaskName}",
            UiScreen.LogView => $"FileSync — 日志  {_centers.TaskName}",
            UiScreen.Settings => $"FileSync — 设置  {_settings.TaskName}",
            UiScreen.RecycleCenter => $"FileSync — 回收区  {_recycle.TaskName}  [{_recycle.SideText}]",
            _ => _page.Available
                ? $"FileSync — 任务列表  {_page.RangeText}"
                : "FileSync — 任务列表",
        };

        DrawTextBlock(dc, rect, text, ColorText, _fontBold, DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
    }

    private void DrawSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;

        var focused = _region == UiRegion.Summary;
        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            (focused ? "▶ 统计" : "统计"),
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += lineHeight + 4;

        // 统计区只放**数字**：这些数字全部来自 Host 的分页应答（totalCount），
        // UI 不自己数文件、不去读任务目录。
        var rows = new (string Label, string Value)[]
        {
            ("任务总数", _page.TotalCount.ToString(CultureInfo.InvariantCulture)),
            ("本页", _page.Items.Count.ToString(CultureInfo.InvariantCulture)),
            ("冲突", Sum(_page.Items, t => t.PendingConflicts)),
            ("待恢复", Sum(_page.Items, t => t.PendingRecoveryItems)),
            ("有租约", Count(_page.Items, t => t.LeaseOwner is not null)),
        };

        foreach (var (label, value) in rows)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + _layout.RowHeight },
                label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                value,
                ColorText,
                _fontMono,
                DT_RIGHT | DT_SINGLELINE);

            y += lineHeight;
        }

        y += 8;

        if (!_page.Available)
        {
            var problem = _page.Problem ?? "未连接到 Host。";
            var top = y;

            foreach (var part in Wrap(problem, Math.Max(8, (_layout.SummaryWidth - 24) / 14)))
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = top, Right = area.Right - 8, Bottom = top + _layout.RowHeight },
                    part,
                    ColorWarning,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                top += lineHeight;
            }

            top += 4;
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = top, Right = area.Right - 8, Bottom = top + _layout.RowHeight * 3 },
                "先启动 Host：filesync ipc serve（然后按 F5 刷新）。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
        }
        else if (_page.TotalCount > _page.Items.Count)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                $"列表已分页（每页 {_page.Limit} 条），PgUp/PgDn 翻页。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    private void DrawDetail(IntPtr dc)
    {
        var header = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + 26 + _layout.RowHeight,
        };

        var focused = _region is UiRegion.Detail;
        DrawPanel(dc, header, ColorPanel);
        DrawTextBlock(
            dc,
            Inset(header, 8),
            (focused ? "▶ 名称 / 路径" : "名称 / 路径") + "        方向      状态            上次完成扫描",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        // 虚拟列表：只画可见行（行数 = 可见行数，与总文件数无关）。
        var top = header.Bottom;
        var bottom = _layout.DetailTop + _layout.DetailHeight;
        var visible = Math.Max(1, (bottom - top) / Math.Max(1, _layout.RowHeight));

        for (var i = 0; i < visible; i++)
        {
            var rowTop = top + (i * _layout.RowHeight);

            if (rowTop + _layout.RowHeight > bottom)
            {
                break;
            }

            var row = new Rect
            {
                Left = _layout.DetailLeft,
                Top = rowTop,
                Right = _layout.DetailLeft + _layout.DetailWidth,
                Bottom = rowTop + _layout.RowHeight,
            };

            if (i >= _page.Items.Count)
            {
                break;
            }

            var selected = i == _selection.SelectedIndex;

            if (selected)
            {
                DrawPanel(dc, row, ColorSelection);
                // 选中行再加一道边框，只靠底色在省电屏上不够明显。
                DrawFrame(dc, row, ColorAccent);
            }

            var item = _page.Items[i];

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + 8, Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.52), Bottom = row.Bottom },
                item.Name,
                ColorText,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.52), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.64), Bottom = row.Bottom },
                DirectionText(item.Direction),
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.64), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.8), Bottom = row.Bottom },
                StateText(item.State),
                item.State == TaskRunState.Failed ? ColorWarning : ColorMuted,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.8), Top = row.Top, Right = row.Right - 8, Bottom = row.Bottom },
                item.LastCompleteScanAtUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "从未完整扫描",
                ColorMuted,
                _fontMono,
                DT_RIGHT | DT_VCENTER | DT_SINGLELINE);
        }

        DrawSelectedDetail(dc);
    }

    private void DrawSelectedDetail(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailInfoTop,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailInfoTop + _layout.DetailInfoHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var selected = _selection.SelectedIndex;

        if (selected < 0 || selected >= _page.Items.Count)
        {
            DrawTextBlock(
                dc,
                Inset(area, 10),
                "用 ↑↓ 选择一行；PgUp/PgDn 翻页；Tab 切换区域；F5 重新取页；F1 帮助；Esc 退出。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);

            return;
        }

        var item = _page.Items[selected];
        var x = area.Left + 10;
        var y = area.Top + 6;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + line },
            item.Name + "   " + item.TaskId,
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + line },
            "A: " + item.RootA,
            ColorMuted,
            _fontMono,
            DT_LEFT | DT_SINGLELINE | DT_PATH_ELLIPSIS);

        y += line;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + line },
            "B: " + item.RootB,
            ColorMuted,
            _fontMono,
            DT_LEFT | DT_SINGLELINE | DT_PATH_ELLIPSIS);

        y += line;

        var extra = "冲突 " + item.PendingConflicts.ToString(CultureInfo.InvariantCulture)
            + "   待恢复 " + item.PendingRecoveryItems.ToString(CultureInfo.InvariantCulture)
            + "   变化提示 " + (item.ChangeNotificationSource ?? "无")
            + (item.ChangeNotificationReliable ? "（可信）" : "（仅提示）")
            + "   租约 " + (item.LeaseOwner ?? "无");

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + line },
            extra,
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
    }

    private void DrawActionBar(IntPtr dc)
    {
        var area = new Rect
        {
            Left = 0,
            Top = _layout.ActionBarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ClientHeight,
        };

        DrawPanel(dc, area, _region == UiRegion.ActionBar ? ColorSelection : ColorPanel);

        var x = 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        // 与规范 §5 的底栏一致：动作 + 快捷键提示。真正的决策面（1–5 + Enter）在 T4.3 接，
        // 这里先把「底栏存在、键盘有提示」这件事画出来，不假装能点。
        var shortcuts = "↑↓ 移动    PgUp/PgDn 翻页    Enter 预览    C 冲突    R 恢复    L 日志    S 设置    F5 刷新    F1 帮助    Esc 退出";

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            shortcuts,
            ColorText,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            "决策（全保留 / 以 A 为准 / 以 B 为准 / 只同步新增 / 不同步）按 Enter 进入预览后选择；本窗口只读。",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        var notice = _run.Problem ?? _centers.Problem ?? _run.Status ?? _centers.Status;

        if (notice is not null)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
                notice,
                _run.Problem is null && _centers.Problem is null ? ColorMuted : ColorWarning,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += line;
        }

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            "选中 " + _selection.PositionText + "    第 " + (RegionText(_region)),
            ColorMuted,
            _fontMono,
            DT_LEFT | DT_SINGLELINE);
    }

    /// <summary>
    /// 预览画面的统计区（左栏）。
    ///
    /// 数字**全部来自 Host 的应答**（<see cref="UiRunView.Summary"/>），
    /// UI 不自己数文件、不自己分类 —— 那正是「UI 不持有全量清单」的延伸。
    /// </summary>
    private void DrawPreviewSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "统计",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += lineHeight + 4;

        var summary = _run.Summary;

        if (summary is null)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                PhaseText(_run.Phase),
                ColorMuted,
                _fontMono,
                DT_LEFT | DT_SINGLELINE);

            y += _layout.RowHeight;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight * 4 },
                _run.Problem ?? _run.Status ?? "预览中…",
                _run.Problem is null ? ColorMuted : ColorWarning,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
            return;
        }

        var rows = new (string Label, int Value)[]
        {
            ("相同", summary.SameCount),
            ("仅 A 有", summary.OnlyOnACount),
            ("仅 B 有", summary.OnlyOnBCount),
            ("两侧不同", summary.DifferentCount),
            ("冲突", summary.ConflictCount),
            ("删除", summary.DeleteCount),
            ("待人工", summary.AttentionCount),
        };

        foreach (var (label, value) in rows)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + _layout.RowHeight },
                label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                value.ToString(CultureInfo.InvariantCulture),
                ColorText,
                _fontMono,
                DT_RIGHT | DT_SINGLELINE);

            y += lineHeight;
        }

        y += 6;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "A 侧条目 " + summary.ScannedOnA.ToString(CultureInfo.InvariantCulture),
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += lineHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "B 侧条目 " + summary.ScannedOnB.ToString(CultureInfo.InvariantCulture),
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += lineHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "差异合计 " + _run.TotalEntries.ToString(CultureInfo.InvariantCulture),
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
    }

    /// <summary>预览画面的差异明细（右栏，虚拟滚动：只画可见行）。</summary>
    private void DrawPreviewList(IntPtr dc)
    {
        var header = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + 26 + _layout.RowHeight,
        };

        DrawPanel(dc, header, ColorPanel);
        DrawTextBlock(
            dc,
            Inset(header, 8),
            "类型      路径                              A 大小        B 大小",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        var top = header.Bottom;
        var bottom = _layout.DetailTop + _layout.DetailHeight;
        var visible = Math.Max(1, (bottom - top) / Math.Max(1, _layout.RowHeight));

        for (var i = 0; i < visible; i++)
        {
            if (i >= _run.Entries.Count)
            {
                break;
            }

            var rowTop = top + (i * _layout.RowHeight);
            var row = new Rect
            {
                Left = _layout.DetailLeft,
                Top = rowTop,
                Right = _layout.DetailLeft + _layout.DetailWidth,
                Bottom = rowTop + _layout.RowHeight,
            };

            if (i == _previewSelection.SelectedIndex)
            {
                DrawPanel(dc, row, ColorSelection);
                DrawFrame(dc, row, ColorAccent);
            }

            var entry = _run.Entries[i];

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + 8, Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.12), Bottom = row.Bottom },
                UiRunView.CategoryText(entry.Category),
                entry.Category == PreviewCategory.Attention ? ColorWarning : ColorMuted,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.12), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.66), Bottom = row.Bottom },
                entry.Path,
                ColorText,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_PATH_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.66), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.83), Bottom = row.Bottom },
                entry.IsDirectory ? "—" : FormatBytes(entry.LengthA),
                ColorMuted,
                _fontMono,
                DT_RIGHT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.83), Top = row.Top, Right = row.Right - 8, Bottom = row.Bottom },
                entry.IsDirectory ? "—" : FormatBytes(entry.LengthB),
                ColorMuted,
                _fontMono,
                DT_RIGHT | DT_VCENTER | DT_SINGLELINE);
        }

        if (_run.Entries.Count == 0 && _run.Summary is not null)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = _layout.DetailLeft + 12, Top = top + 8, Right = _layout.DetailLeft + _layout.DetailWidth - 12, Bottom = top + _layout.RowHeight * 3 },
                "没有需要处理的差异。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
        }
    }

    /// <summary>预览画面的决策底栏（规范 §5 的 1–5）。</summary>
    private void DrawDecisionBar(IntPtr dc)
    {
        var area = new Rect
        {
            Left = 0,
            Top = _layout.ActionBarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ClientHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        var choices = new (string Key, string Label, IpcDecision Decision)[]
        {
            ("1", "全保留", IpcDecision.KeepBoth),
            ("2", "以 A 为准", IpcDecision.PreferA),
            ("3", "以 B 为准", IpcDecision.PreferB),
            ("4", "只同步新增", IpcDecision.NewOnly),
            ("5", "不同步", IpcDecision.Skip),
        };

        var cursor = x;

        foreach (var (key, label, decision) in choices)
        {
            var selected = _run.Decision == decision;
            var text = selected ? "[" + key + "] " + label + " ✓" : "[" + key + "] " + label;

            DrawTextBlock(
                dc,
                new Rect { Left = cursor, Top = y, Right = cursor + (int)(_layout.ClientWidth / 6), Bottom = y + line },
                text,
                selected ? ColorAccent : ColorMuted,
                selected ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            cursor += (int)(_layout.ClientWidth / 6);
        }

        y += line;

        var message = _run.Problem ?? _run.Status ?? "按 1–5 选策略，Enter 提交，Esc 返回任务列表。";

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            message,
            _run.Problem is null ? ColorMuted : ColorWarning,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            $"差异 {_previewSelection.PositionText}    ↑↓ 翻行    PgUp/PgDn 翻页    F5 刷新",
            ColorMuted,
            _fontMono,
            DT_LEFT | DT_SINGLELINE);
    }

    /// <summary>进度画面的统计区。</summary>
    private void DrawProgressSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "运行",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += lineHeight + 4;

        var rows = new (string Label, string Value)[]
        {
            ("阶段", PhaseText(_run.Phase)),
            ("已用时", ElapsedText()),
            ("已完成", _run.Completed.ToString(CultureInfo.InvariantCulture)),
            ("总数", _run.Total.ToString(CultureInfo.InvariantCulture)),
            ("成功", _run.SucceededCount.ToString(CultureInfo.InvariantCulture)),
            ("失败", _run.FailedCount.ToString(CultureInfo.InvariantCulture)),
            ("跳过", _run.SkippedCount.ToString(CultureInfo.InvariantCulture)),
        };

        foreach (var (label, value) in rows)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + _layout.RowHeight },
                label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                value,
                ColorText,
                _fontMono,
                DT_RIGHT | DT_SINGLELINE);

            y += lineHeight;
        }
    }

    /// <summary>进度画面的右侧说明区。</summary>
    private void DrawProgressDetail(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + _layout.DetailHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var message = _run.Problem ?? _run.Status ?? "运行中…";

        DrawTextBlock(
            dc,
            Inset(area, 12),
            message,
            _run.Problem is null ? ColorText : ColorWarning,
            _fontUi,
            DT_LEFT | DT_WORDBREAK);
    }

    /// <summary>
    /// 二次确认浮层（自绘，不是 MessageBox —— 规范 §5）。
    ///
    /// 破坏性操作（删除、覆盖）必须二次确认：这里把**将要发生什么**写清楚
    /// （复制多少项、删除多少项），而不是只问一句「确定吗」。
    /// </summary>
    private void DrawConfirmOverlay(IntPtr dc)
    {
        var width = Math.Min(_layout.ClientWidth - 40, 520);
        var height = Math.Min(_layout.ClientHeight - 40, 200);
        var left = (_layout.ClientWidth - width) / 2;
        var top = (_layout.ClientHeight - height) / 2 - 20;

        var area = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        var lines = new List<string>
        {
            _confirm.Kind switch
            {
                UiConfirmKind.RunRecovery => "确认执行恢复",
                UiConfirmKind.RestoreRecycle => "确认还原（目标为推定值）",
                _ => "确认提交决策",
            },
            string.Empty,
        };

        foreach (var part in Wrap(_confirm.Text, 46))
        {
            lines.Add(part);
        }

        lines.Add(string.Empty);
        lines.Add("[Y] 确认    [N] 取消");

        var y = area.Top + 10;

        foreach (var line in lines)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 14, Top = y, Right = area.Right - 14, Bottom = y + _layout.RowHeight },
                line,
                line.StartsWith('[') ? ColorAccent : ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }
    }

    /// <summary>阶段的文名。</summary>
    private static string PhaseText(IpcRunPhase phase) => phase switch
    {
        IpcRunPhase.Queued => "排队",
        IpcRunPhase.Starting => "准备中",
        IpcRunPhase.Scanning => "扫描中",
        IpcRunPhase.Planning => "生成计划",
        IpcRunPhase.Executing => "执行中",
        IpcRunPhase.Completed => "已完成",
        IpcRunPhase.Failed => "失败",
        IpcRunPhase.Cancelled => "已取消",
        _ => "未知",
    };

    /// <summary>已用时（秒）。</summary>
    private string ElapsedText()
    {
        if (_run.StartedAtUtc is not { } started)
        {
            return "—";
        }

        var end = _run.FinishedAtUtc ?? DateTimeOffset.UtcNow;
        var seconds = Math.Max(0, (end - started).TotalSeconds);

        return seconds.ToString("F1", CultureInfo.InvariantCulture) + " s";
    }

    /// <summary>字节数的人话表示。</summary>
    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "—";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];

        double value = bytes;
        var unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(unit == 0 ? "F0" : "F1", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>
    /// 冲突中心的统计区。
    ///
    /// ★ 抬头必须写清「当前策略下实际会怎么做」与「哪些策略不可用」——
    /// 摆一排按不动的策略按钮就是在暗示不存在的能力。
    /// </summary>
    private void DrawConflictSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "当前策略",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += line + 4;

        var policy = _centers.Policy;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            policy?.Name ?? "（未知）",
            policy is { Available: false } ? ColorWarning : ColorAccent,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line + 6;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "冲突总数 " + _centers.ConflictTotal.ToString(CultureInfo.InvariantCulture),
            ColorText,
            _fontMono,
            DT_LEFT | DT_SINGLELINE);

        y += line + 8;

        // 策略说明可能很长：折行显示（自绘的折行是按字符数切的，不追求排版质量）。
        if (policy is not null)
        {
            foreach (var part in Wrap(policy.Note, Math.Max(8, (_layout.SummaryWidth - 24) / 12)))
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
                    part,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                y += line;
            }
        }
    }

    /// <summary>冲突中心的列表区。</summary>
    private void DrawConflictList(IntPtr dc)
    {
        var header = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + 26 + _layout.RowHeight,
        };

        DrawPanel(dc, header, ColorPanel);
        DrawTextBlock(
            dc,
            Inset(header, 8),
            "路径                            A 大小        B 大小      实际会怎么做",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        var top = header.Bottom;
        var bottom = _layout.DetailTop + _layout.DetailHeight;
        var visible = Math.Max(1, (bottom - top) / Math.Max(1, _layout.RowHeight));

        for (var i = 0; i < visible && i < _centers.Conflicts.Count; i++)
        {
            var rowTop = top + (i * _layout.RowHeight);
            var row = new Rect
            {
                Left = _layout.DetailLeft,
                Top = rowTop,
                Right = _layout.DetailLeft + _layout.DetailWidth,
                Bottom = rowTop + _layout.RowHeight,
            };

            var conflict = _centers.Conflicts[i];

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + 8, Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.34), Bottom = row.Bottom },
                conflict.Path,
                ColorText,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_PATH_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.34), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.44), Bottom = row.Bottom },
                FormatBytes(conflict.LengthA),
                ColorMuted,
                _fontMono,
                DT_RIGHT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.44), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.54), Bottom = row.Bottom },
                FormatBytes(conflict.LengthB),
                ColorMuted,
                _fontMono,
                DT_RIGHT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.54), Top = row.Top, Right = row.Right - 8, Bottom = row.Bottom },
                conflict.ActualAction,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
        }

        if (_centers.Conflicts.Count == 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = _layout.DetailLeft + 12, Top = top + 8, Right = _layout.DetailLeft + _layout.DetailWidth - 12, Bottom = top + _layout.RowHeight * 3 },
                "没有冲突。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
        }
    }

    /// <summary>恢复中心的统计区。</summary>
    private void DrawRecoverySummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "恢复",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += lineHeight + 4;

        var summary = _centers.RecoverySummary;

        var rows = new (string Label, string Value)[]
        {
            ("未完成操作", (_centers.RecoverySummary?.PendingCount ?? 0).ToString(CultureInfo.InvariantCulture)),
            ("记录不可读", (_centers.RecoverySummary?.UnreadableRecordCount ?? 0).ToString(CultureInfo.InvariantCulture)),
            ("隔离区条目", (_centers.RecoverySummary?.QuarantineCount ?? 0).ToString(CultureInfo.InvariantCulture)),
        };

        foreach (var (label, value) in rows)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + _layout.RowHeight },
                label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                value,
                ColorText,
                _fontMono,
                DT_RIGHT | DT_SINGLELINE);

            y += lineHeight;
        }

        y += 8;

        if (summary is not null)
        {
            foreach (var part in Wrap(summary.Note, Math.Max(8, (_layout.SummaryWidth - 24) / 12)))
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                    part,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                y += _layout.RowHeight;
            }
        }

        var report = _centers.LastRecoveryReport;

        if (report is not null)
        {
            y += 8;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                "上次恢复：已收敛 " + report.ResolvedCount.ToString(CultureInfo.InvariantCulture)
                    + "，需重试 " + report.RetryableCount.ToString(CultureInfo.InvariantCulture)
                    + "，需人工 " + report.ManualCount.ToString(CultureInfo.InvariantCulture),
                report.ManualCount > 0 ? ColorWarning : ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    /// <summary>恢复中心的列表区。</summary>
    private void DrawRecoveryList(IntPtr dc)
    {
        var header = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + 26 + _layout.RowHeight,
        };

        DrawPanel(dc, header, ColorPanel);
        DrawTextBlock(
            dc,
            Inset(header, 8),
            "侧  动作              最后记录                  路径",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        var top = header.Bottom;
        var bottom = _layout.DetailTop + _layout.DetailHeight;
        var visible = Math.Max(1, (bottom - top) / Math.Max(1, _layout.RowHeight));

        for (var i = 0; i < visible && i < _centers.Recoveries.Count; i++)
        {
            var rowTop = top + (i * _layout.RowHeight);
            var row = new Rect
            {
                Left = _layout.DetailLeft,
                Top = rowTop,
                Right = _layout.DetailLeft + _layout.DetailWidth,
                Bottom = rowTop + _layout.RowHeight,
            };

            var entry = _centers.Recoveries[i];

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + 8, Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.05), Bottom = row.Bottom },
                entry.Side.ToUpperInvariant(),
                ColorMuted,
                _fontMono,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.05), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.2), Bottom = row.Bottom },
                entry.Action,
                ColorText,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.2), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.45), Bottom = row.Bottom },
                entry.LastRecord,
                ColorMuted,
                _fontMono,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.45), Top = row.Top, Right = row.Right - 8, Bottom = row.Bottom },
                entry.Path,
                ColorText,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_PATH_ELLIPSIS);
        }

        if (_centers.Recoveries.Count == 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = _layout.DetailLeft + 12, Top = top + 8, Right = _layout.DetailLeft + _layout.DetailWidth - 12, Bottom = top + _layout.RowHeight * 3 },
                "没有未完成的操作。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
        }
    }

    /// <summary>回收区画面的统计区（摘要 + 推定目标提示 + 选中项详情）。</summary>
    private void DrawRecycleSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;
        var wrapWidth = Math.Max(8, (_layout.SummaryWidth - 24) / 12);

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "回收区",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += lineHeight + 4;

        var rows = new (string Label, string Value)[]
        {
            ("侧", _recycle.SideText),
            ("条目总数", _recycle.Total.ToString(CultureInfo.InvariantCulture)),
            ("本页", _recycle.Entries.Count.ToString(CultureInfo.InvariantCulture)
                + " / 起始 " + _recycle.Offset.ToString(CultureInfo.InvariantCulture)),
            ("总字节", FormatBytes(_recycle.Summary?.TotalBytes ?? 0)),
        };

        foreach (var (label, value) in rows)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + _layout.RowHeight },
                label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                value,
                ColorText,
                _fontMono,
                DT_RIGHT | DT_SINGLELINE);

            y += lineHeight;
        }

        y += 8;

        // ★ 推定目标这条限制必须在主画面上就能看到，不能只藏在确认框里。
        foreach (var part in Wrap(UiRecycleView.InferredTargetNotice, wrapWidth))
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                part,
                ColorWarning,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }

        // 选中项详情。
        if (_recycle.Selected is { } selected)
        {
            y += 8;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                "选中：" + selected.OriginalName,
                ColorText,
                _fontBold,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += lineHeight;

            var detailRows = new (string Label, string Value)[]
            {
                ("侧", selected.Side.ToUpperInvariant()),
                ("类型", _recycle.SelectedDetail?.ActualKind ?? selected.Kind),
                ("操作编号", selected.OperationId),
                ("删除时间", selected.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
                ("回收区路径", selected.RecyclePath),
            };

            foreach (var (label, value) in detailRows)
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + _layout.RowHeight },
                    label,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                DrawTextBlock(
                    dc,
                    new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                    value,
                    ColorText,
                    _fontMono,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                y += lineHeight;
            }

            // 还原目标（推定值，可改）。
            y += 4;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                "还原目标（推定）：" + _recycle.TargetPath,
                ColorAccent,
                _fontMono,
                DT_LEFT | DT_SINGLELINE | DT_NOPREFIX | DT_PATH_ELLIPSIS);

            y += lineHeight;

            if (_recycle.SelectedDetail is not null)
            {
                foreach (var part in Wrap(_recycle.SelectedDetail.Note, wrapWidth))
                {
                    DrawTextBlock(
                        dc,
                        new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                        part,
                        ColorMuted,
                        _fontUi,
                        DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                    y += _layout.RowHeight;
                }
            }
        }

        // 最近一次还原的结果（成功/拒绝都说清）。
        if (_recycle.LastRestore is { } restore)
        {
            y += 8;

            foreach (var part in Wrap(restore.Message ?? (restore.Succeeded ? "已还原。" : "还原失败。"), wrapWidth))
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                    part,
                    restore.Succeeded ? ColorMuted : ColorWarning,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                y += _layout.RowHeight;
            }
        }
    }

    /// <summary>回收区的列表区。</summary>
    private void DrawRecycleList(IntPtr dc)
    {
        var header = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + 26 + _layout.RowHeight,
        };

        DrawPanel(dc, header, ColorPanel);
        DrawTextBlock(
            dc,
            Inset(header, 8),
            "侧  原名                          删除时间          大小      操作",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        var top = header.Bottom;
        var bottom = _layout.DetailTop + _layout.DetailHeight;
        var visible = Math.Max(1, (bottom - top) / Math.Max(1, _layout.RowHeight));

        for (var i = 0; i < visible && i < _recycle.Entries.Count; i++)
        {
            var rowTop = top + (i * _layout.RowHeight);
            var row = new Rect
            {
                Left = _layout.DetailLeft,
                Top = rowTop,
                Right = _layout.DetailLeft + _layout.DetailWidth,
                Bottom = rowTop + _layout.RowHeight,
            };

            var entry = _recycle.Entries[i];
            var isSelected = i == _recycle.SelectedIndex;
            var color = isSelected ? ColorAccent : ColorText;

            if (isSelected)
            {
                DrawPanel(dc, row, ColorPanel);
            }

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + 8, Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.05), Bottom = row.Bottom },
                entry.Side.ToUpperInvariant(),
                ColorMuted,
                _fontMono,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.05), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.38), Bottom = row.Bottom },
                (entry.Kind == "Directory" ? "[目录] " : string.Empty) + entry.OriginalName,
                color,
                _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_PATH_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.38), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.58), Bottom = row.Bottom },
                entry.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                ColorMuted,
                _fontMono,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.58), Top = row.Top, Right = row.Left + (int)(_layout.DetailWidth * 0.7), Bottom = row.Bottom },
                entry.Kind == "Directory" ? "—" : FormatBytes(entry.Length),
                ColorMuted,
                _fontMono,
                DT_RIGHT | DT_VCENTER | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = row.Left + (int)(_layout.DetailWidth * 0.72), Top = row.Top, Right = row.Right - 8, Bottom = row.Bottom },
                entry.OperationId,
                ColorMuted,
                _fontMono,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
        }

        if (_recycle.Entries.Count == 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = _layout.DetailLeft + 12, Top = top + 8, Right = _layout.DetailLeft + _layout.DetailWidth - 12, Bottom = top + _layout.RowHeight * 3 },
                _recycle.Summary is null ? "回收区没有条目。" : _recycle.Summary.Note,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
        }
    }

    /// <summary>日志画面的统计区（文件列表 + 当前文件）。</summary>
    private void DrawLogSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "日志文件",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += line + 6;

        for (var i = 0; i < _centers.LogFiles.Count && i < 20; i++)
        {
            var file = _centers.LogFiles[i];
            var selected = i == _centers.LogFileIndex;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
                (selected ? "▶ " : "  ") + file.Name,
                selected ? ColorAccent : ColorMuted,
                selected ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += line;
        }
    }

    /// <summary>日志画面内容区。</summary>
    private void DrawLogList(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + _layout.DetailHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var visible = Math.Max(1, _layout.VisibleRows);
        var offset = Math.Clamp(_centers.LogLineOffset, 0, Math.Max(0, _centers.LogLines.Count - visible));
        var y = area.Top + 4;

        for (var i = 0; i < visible && offset + i < _centers.LogLines.Count; i++)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 8, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                _centers.LogLines[offset + i],
                ColorText,
                _fontMono,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }

        if (_centers.LogLines.Count == 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 12, Top = area.Top + 8, Right = area.Right - 12, Bottom = area.Top + _layout.RowHeight * 3 },
                "（还没有内容，或还没选文件）",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
        }
    }

    /// <summary>设置页的左栏：任务设置（只读）。</summary>
    private void DrawSettingsSummary(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.SummaryLeft,
            Top = _layout.SummaryTop + 26,
            Right = _layout.SummaryLeft + _layout.SummaryWidth,
            Bottom = _layout.SummaryTop + _layout.SummaryHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "任务设置",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE);

        y += line + 4;

        var settings = _settings.Settings;

        if (settings is null)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line * 3 },
                _settings.Problem ?? _settings.Status ?? "正在取设置…",
                _settings.Problem is null ? ColorMuted : ColorWarning,
                _fontUi,
                DT_LEFT | DT_WORDBREAK);
            return;
        }

        var rows = new (string Label, string Value)[]
        {
            ("方向", settings.Direction.ToString()),
            ("冲突策略", settings.ConflictPolicy.ToString()),
            ("A 删除", settings.DeleteModeA.ToString()),
            ("B 删除", settings.DeleteModeB.ToString()),
            ("排除规则", settings.ExcludeRules.Count.ToString(CultureInfo.InvariantCulture)),
        };

        foreach (var (label, value) in rows)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + _layout.SummaryWidth / 2, Bottom = y + line },
                label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            DrawTextBlock(
                dc,
                new Rect { Left = x + _layout.SummaryWidth / 2, Top = y, Right = area.Right - 8, Bottom = y + line },
                value,
                ColorText,
                _fontMono,
                DT_RIGHT | DT_SINGLELINE);

            y += line + 2;
        }

        y += 6;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "A: " + settings.RootA,
            ColorMuted,
            _fontMono,
            DT_LEFT | DT_SINGLELINE | DT_PATH_ELLIPSIS);

        y += line;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "B: " + settings.RootB,
            ColorMuted,
            _fontMono,
            DT_LEFT | DT_SINGLELINE | DT_PATH_ELLIPSIS);
    }

    /// <summary>设置页的右栏：排除规则列表 + 输入行。</summary>
    private void DrawSettingsRules(IntPtr dc)
    {
        var area = new Rect
        {
            Left = _layout.DetailLeft,
            Top = _layout.DetailTop + 26,
            Right = _layout.DetailLeft + _layout.DetailWidth,
            Bottom = _layout.DetailTop + _layout.DetailHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 6;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
            "排除规则（被排除的路径在判定表里不存在：不产生动作，也不产生删除）",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line + 4;

        var rules = _settings.Settings?.ExcludeRules ?? [];

        for (var i = 0; i < rules.Count; i++)
        {
            var selected = i == _settings.SelectedRule;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
                (selected ? "▶ " : "  ") + rules[i],
                selected ? ColorAccent : ColorText,
                selected ? _fontBold : _fontMono,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += line;
        }

        if (rules.Count == 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + line },
                "（还没有排除规则；按 A 新增）",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE);
        }

        // 输入行：只在输入态显示。
        if (_input.Active)
        {
            var inputTop = area.Bottom - line - 4;

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = inputTop - line, Right = area.Right - 8, Bottom = inputTop },
                "新规则：",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE);

            DrawTextBlock(
                dc,
                new Rect { Left = x + 60, Top = inputTop - line, Right = area.Right - 8, Bottom = inputTop },
                _input.Text + "_",
                ColorText,
                _fontMono,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    /// <summary>设置页的底栏。</summary>
    private void DrawSettingsActionBar(IntPtr dc)
    {
        var area = new Rect
        {
            Left = 0,
            Top = _layout.ActionBarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ClientHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            _settings.Problem ?? _settings.Status ?? string.Empty,
            _settings.Problem is null ? ColorMuted : ColorWarning,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        var hints = _input.Active
            ? "输入规则：* ? 通配，** 跨目录，末尾 / 表示目录前缀    Enter 提交    Esc 取消"
            : "A 新增规则    Delete 删除选中规则    ↑↓ 选择    Enter/F5 刷新    Esc 返回任务列表";

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            hints,
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
    }

    /// <summary>中心画面的通用底栏（状态 / 错误 + 快捷键提示）。</summary>
    private void DrawCenterActionBar(IntPtr dc, string? status, string? problem)
    {
        var area = new Rect
        {
            Left = 0,
            Top = _layout.ActionBarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ClientHeight,
        };

        DrawPanel(dc, area, ColorPanel);

        var x = 12;
        var y = area.Top + 8;
        var line = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            status ?? string.Empty,
            problem is null ? ColorMuted : ColorWarning,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        var hints = CurrentScreen() switch
        {
            UiScreen.ConflictCenter => "PgUp/PgDn 翻页    F5 刷新    Esc 返回任务列表",
            UiScreen.RecoveryCenter => "PgUp/PgDn 翻页    Enter 立即恢复（需再按 Y 确认）    F5 刷新    Esc 返回任务列表",
            UiScreen.RecycleCenter => "↑↓ 选条目    PgUp/PgDn 翻页    T 切 A/B/两侧    Enter 还原（需再按 Y 确认）    F5 刷新    Esc 返回任务列表",
            _ => "↑↓ 选文件    PgUp/PgDn 滚内容    F5 刷新    Esc 返回任务列表",
        };

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
            hints,
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += line;

        if (problem is not null)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 12, Bottom = y + line },
                problem,
                ColorWarning,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    private void DrawHelpOverlay(IntPtr dc)
    {
        // 自绘浮层而不是 MessageBox：MessageBox 是系统对话框，样式与内存都不受控（规范 §5）。
        var width = Math.Min(_layout.ClientWidth - 40, 480);
        var height = Math.Min(_layout.ClientHeight - 40, 220);
        var left = (_layout.ClientWidth - width) / 2;
        var top = (_layout.ClientHeight - height) / 2 - 20;

        var area = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        var lines = new[]
        {
            "帮助（F1 或 Esc 关闭）",
            string.Empty,
            "↑ / ↓     移动选中行",
            "PgUp/PgDn 翻页（每次向 Host 取一页）",
            "Home/End  跳到首行 / 末行",
            "Tab       切换区域（统计 / 明细 / 底栏）",
            "Enter     任务列表：打开首次同步预览（只读）",
            "C / R / L 任务列表：冲突中心 / 恢复中心 / 日志",
            "S         任务列表：设置（增删排除规则）",
            "1 – 5     预览画面：选策略（全保留 / 以A / 以B / 只新增 / 不同步）",
            "Enter     预览画面：提交决策（需再按 Y 二次确认）",
            "F5        重新取当前页 / 刷新进度",
            "Esc       关闭帮助；再按一次退出",
            string.Empty,
            "本窗口只读：所有数据来自 Host 的分页应答，",
            "不持有全量清单，也不直接改基线或文件。",
        };

        var y = area.Top + 10;

        foreach (var line in lines)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 14, Top = y, Right = area.Right - 14, Bottom = y + _layout.RowHeight },
                line,
                y == area.Top + 10 ? ColorText : ColorMuted,
                y == area.Top + 10 ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }
    }

    // ------------------------------------------------------------------ GDI 辅助

    private void CreateFonts(int dpi)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var height = -(int)Math.Round(9 * 96 / 72.0 * scale);

        _fontUi = CreateFontW(height, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        _fontBold = CreateFontW(height, 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        _fontMono = CreateFontW(height, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Consolas");
    }

    private void ReleaseFonts()
    {
        foreach (var font in new[] { _fontUi, _fontBold, _fontMono })
        {
            if (font != IntPtr.Zero)
            {
                DeleteObject(font);
            }
        }

        _fontUi = IntPtr.Zero;
        _fontBold = IntPtr.Zero;
        _fontMono = IntPtr.Zero;
    }

    private static void DrawPanel(IntPtr dc, Rect rect, uint color)
    {
        // 系统颜色刷：选中 COLOR_WINDOW+1 起的窗口类背景刷，避免每个面板各建一个 HBRUSH。
        var brush = CreateSolidBrush(color);

        try
        {
            FillRect(dc, ref rect, brush);
        }
        finally
        {
            DeleteObject(brush);
        }
    }

    private static void DrawFrame(IntPtr dc, Rect rect, uint color)
    {
        var brush = CreateSolidBrush(color);

        try
        {
            var r = rect;
            FrameRectNative(dc, ref r, brush);
        }
        finally
        {
            DeleteObject(brush);
        }
    }

    private static void DrawTextBlock(IntPtr dc, Rect rect, string text, uint color, IntPtr font, uint format)
    {
        var previous = SelectObject(dc, font);

        try
        {
            SetTextColor(dc, color);
            DrawTextW(dc, text, text.Length, ref rect, format);
        }
        finally
        {
            SelectObject(dc, previous);
        }
    }

    private static Rect Inset(Rect rect, int padding) => new()
    {
        Left = rect.Left + padding,
        Top = rect.Top + padding,
        Right = rect.Right - padding,
        Bottom = rect.Bottom - padding,
    };

    private static Point UnpackPoint(IntPtr lParam)
    {
        var value = (long)lParam;

        return new Point
        {
            X = (short)(value & 0xFFFF),
            Y = (short)((value >> 16) & 0xFFFF),
        };
    }

    private static string DirectionText(SyncDirection direction) => direction switch
    {
        SyncDirection.OneWayToB => "A → B",
        SyncDirection.OneWayToA => "B → A",
        _ => "双向",
    };

    private static string StateText(TaskRunState state) => state switch
    {
        TaskRunState.Idle => "空闲",
        TaskRunState.Starting => "启动中",
        TaskRunState.Scanning => "扫描中",
        TaskRunState.Planning => "计划中",
        TaskRunState.Executing => "执行中",
        TaskRunState.Recovering => "恢复中",
        TaskRunState.Paused => "已暂停",
        TaskRunState.Failed => "失败",
        _ => "未知",
    };

    private static string RegionText(UiRegion region) => region switch
    {
        UiRegion.Summary => "统计",
        UiRegion.Detail => "明细",
        _ => "底栏",
    };

    private static string Sum(IReadOnlyList<TaskSummary> items, Func<TaskSummary, int> selector)
    {
        // 注意：这里遍历的是**本页**，不是全量清单。所以统计数字明说是「本页」口径。
        var total = 0;

        foreach (var item in items)
        {
            total += selector(item);
        }

        return total.ToString(CultureInfo.InvariantCulture);
    }

    private static string Count(IReadOnlyList<TaskSummary> items, Func<TaskSummary, bool> predicate)
    {
        var total = 0;

        foreach (var item in items)
        {
            if (predicate(item))
            {
                total++;
            }
        }

        return total.ToString(CultureInfo.InvariantCulture);
    }

    private static IEnumerable<string> Wrap(string text, int chunk)
    {
        // 极简折行：按字符数切，不追求排版质量（自绘本来就只服务「能读」）。
        var size = Math.Max(4, chunk);

        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    private static int DetectDpi(IntPtr hwnd)
    {
        var dpi = GetDpiForWindow(hwnd);

        return dpi == 0 ? 96 : (int)dpi;
    }

    private static int ClientWidth(IntPtr hwnd)
    {
        var rect = default(Rect);
        GetClientRect(hwnd, ref rect);

        return Math.Max(1, rect.Right - rect.Left);
    }

    private static int ClientHeight(IntPtr hwnd)
    {
        var rect = default(Rect);
        GetClientRect(hwnd, ref rect);

        return Math.Max(1, rect.Bottom - rect.Top);
    }

    // ------------------------------------------------------------------ 原生声明

    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// <c>PAINTSTRUCT</c>（
    /// <c>HDC hdc; BOOL fErase; RECT rcPaint; BOOL fRestore; BOOL fIncUpdate; BYTE rgbReserved[32];</c>）。
    ///
    /// ### 必须与 Win32 声明逐字节一致（T4.6 修的一起真事故）
    ///
    /// 旧定义只有 6 个字段（56 字节），**漏掉了 <c>rgbReserved[32]</c>**，而真实结构体是 72 字节。
    /// <c>BeginPaint</c> 会无条件写满 72 字节到调用方给的栈槽 ——
    /// 于是每次 <c>WM_PAINT</c> 都越界写 16 字节，踩到栈上的 /GS 守卫，
    /// 进程直接 <c>0xC0000409</c>（STATUS_STACK_BUFFER_OVERRUN）崩掉。
    ///
    /// 这个 bug 从 T4.2 就存在，一直到 T4.6 才被发现，因为**没有任何用例真正创建过窗口**
    /// （<c>tests/</c> 里 <c>Win32Window</c> 零引用）。症状还依赖栈布局：
    /// 同样的 56 字节结构体在独立探针里不崩，在产品 <c>Paint()</c> 的栈帧里必崩。
    ///
    /// 修法上不要“加够 32 字节的填充就算”，要按字段名对齐 —— 以后有人要用
    /// <c>fRestore</c>/<c>fIncUpdate</c> 时不会又踩一遍。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr DeviceContext;
        public int Erase;
        public Rect PaintRect;
        public int Restore;
        public int IncUpdate;

        /// <summary>Win32 保留区（32 字节）。**不能删**：删了就回到 56 字节越界写。</summary>
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Location;
    }

    /// <summary>
    /// <c>MINMAXINFO</c> —— <b>五个 POINT，40 字节</b>。
    ///
    /// 旧定义是 7 个字段、48 字节，而且字段语义整个错：
    /// <c>MinTrackX</c>/<c>MinTrackY</c> 落在偏移 32/36，而真实的 <c>ptMinTrackSize</c>
    /// 是偏移 24 处的一个 <c>POINT</c>。后果有两个：
    /// <list type="number">
    /// <item>写 <c>MinTrackX/Y</c> 从来没生效过 —— 「最小窗口尺寸 480×320」形同虚设；</item>
    /// <item><c>StructureToPtr</c> 往系统给的 40 字节缓冲区里写 48 字节，越界 8 字节。</item>
    /// </list>
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    /// <summary>
    /// <c>WNDCLASSEX</c>（12 个字段 / 80 字节），配 <c>RegisterClassExW</c>。
    ///
    /// 旧定义是 11 个字段、72 字节：带了 <c>cbSize</c> 却**缺 <c>hIconSm</c>**，
    /// 两边都不对应 —— 而 <c>CharSet.Unicode</c> 解析到的是 <c>RegisterClassW</c>，
    /// 它按 <c>WNDCLASS</c>（10 字段 / 40 字节、**无 cbSize**）读前 40 字节，于是整体错位一个字段：
    /// Windows 把 <c>cbSize</c>(0x48) 读成了 <c>style</c>，`CS_HREDRAW|CS_VREDRAW` 从未生效
    /// （实测 <c>GetClassLongPtr(GCL_STYLE)</c> 返回 0x0048，期望 0x0003），
    /// 图标/光标/背景刷同样各自错位一格。
    ///
    /// 选 <c>WNDCLASSEX</c> 而不是裸 <c>WNDCLASS</c>：现有代码本来就在设 <c>cbSize</c>，
    /// 走 Ex 版改造最小，而且 Ex 版才能指定小图标（任务栏/Alt+Tab 用的那个）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WindowProc;
        public int ClassExtraBytes;
        public int WindowExtraBytes;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr BackgroundBrush;
        public IntPtr MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string ClassName;

        /// <summary>小图标（16×16）。0 让系统退回用 <see cref="Icon"/> 缩放。</summary>
        public IntPtr IconSmall;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int extendedStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr parameter);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetMessage(ref NativeMessage message, IntPtr hwnd, int minFilter, int maxFilter);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetTimer(IntPtr hwnd, int id, uint interval, IntPtr timerCallback);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    // DispatchMessageW 返回 LRESULT（LRESULT = LONG_PTR），**不是 BOOL**。
    // 旧声明写成 `IntPtr` 却带了 `[return: MarshalAs(UnmanagedType.Bool)]`，
    // 那是非法的托管/非托管类型组合 —— 一调用就抛 MarshalDirectiveException，
    // 进程以 0xE0434352（托管未处理异常）退出。
    //
    // 症状很有欺骗性：窗口已经建出来了（所以 FindWindow 找得到），
    // 但因为消息循环在第一次 DispatchMessage 就炸，ShowWindow / WM_PAINT 全没走完，
    // 于是窗口“存在但不可见”。T4.6 的窗口启动用例正是这么把它抳出来的。
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, ref PaintStruct paint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hwnd, ref PaintStruct paint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, ref Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetScrollRange(IntPtr hwnd, int bar, int min, int max, bool redraw);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetScrollPos(IntPtr hwnd, int bar, int position, bool redraw);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr deviceContext, string text, int length, ref Rect rect, uint format);

    [DllImport("user32.dll", EntryPoint = "FrameRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FrameRectNative(IntPtr deviceContext, ref Rect rect, IntPtr brush);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr deviceContext, ref Rect rect, IntPtr brush);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr deviceContext, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr deviceContext, uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(
        int height,
        int width,
        int escapement,
        int orientation,
        int weight,
        uint italic,
        uint underline,
        uint strikeOut,
        uint charSet,
        uint outPrecision,
        uint clipPrecision,
        uint quality,
        uint pitchAndFamily,
        string faceName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr @object);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr @object);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, int iconId);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursorId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
