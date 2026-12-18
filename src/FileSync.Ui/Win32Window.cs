using System.Globalization;
using System.Runtime.InteropServices;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>
/// 自绘主窗口（精简 UI）：**三区 + 底栏 + 全键盘可达**。
///
/// ### 它做什么
///
/// 只做两件事：
/// <list type="number">
/// <item><b>配置同步任务</b>：任务列表 → 配置详情（<see cref="UiConfigView"/>），
/// 逐字段编辑、增删排除规则、保存（校验在 Host）；</item>
/// <item><b>看配置的日志 / 完成项</b>：日志文件尾部 + journal 的已完成操作（<see cref="UiLogView"/>）。</item>
/// </list>
///
/// 不做文件对比 / 差异预览 / 冲突处理 / 恢复中心 / 回收区界面 —— 那些能力仍在 CLI 与引擎里。
///
/// ### 三条硬约束（来自 <c>docs/UI方案-自绘低内存.md</c> 与 v3 总览）
///
/// <list type="number">
/// <item><b>永不持有全量清单</b>：任务列表只保留 <see cref="TaskPage"/> 一页，
/// 配置页只保留当前一条草稿，完成项只保留 Host 给的有界列表；</item>
/// <item><b>不直接改基线或文件</b>：UI 里没有任何 <c>File</c>/<c>Directory</c> 写操作，
/// 也没有对 Engine / Storage 的引用（<c>ArchitectureTests</c> 卡着）；</item>
/// <item><b>零 UI 框架</b>：只有 <c>user32</c> / <c>gdi32</c> / <c>kernel32</c> 的 P/Invoke。</item>
/// </list>
///
/// ### 内存做法（对应规范 §4 的表格）
///
/// <list type="bullet">
/// <item>窗口类背景刷用 <c>COLOR_WINDOW+1</c> 系统刷，<c>WM_ERASEBKGND</c> 返回 1 自己擦；</item>
/// <item>字体在窗口创建时建一次、<c>WM_DESTROY</c> 才释放，**绝不在 <c>WM_PAINT</c> 里创建**；</item>
/// <item>不做全窗双缓冲，逐行直绘 + 只画可见行；</item>
/// <item>绘制路径上不拼大字符串，超宽靠 <c>DrawTextW</c> 的 <c>DT_END_ELLIPSIS</c> 截断。</item>
/// </list>
/// </summary>
// partial：主界面「A/B 双列」的绘制与数据在 Win32Window.FilePair.cs。
// 拆文件的理由不是好看，是这个类已经 3000+ 行，再往里塞一整个画面
// 会让「某次改动到底碰了哪儿」在 review 时看不出来。
internal sealed partial class Win32Window : IDisposable
{
    private const string WindowClassName = "FileSyncUiWindow";

    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;

    /// <summary>纵向滚动条。</summary>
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
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_SETFOCUS = 0x0007;

    private const int SB_VERT = 1;
    private const uint SB_LINEUP = 0;
    private const uint SB_LINEDOWN = 1;
    private const uint SB_THUMBPOSITION = 4;
    private const uint SB_THUMBTRACK = 5;

    private const uint DT_LEFT = 0x0000;
    private const uint DT_CENTER = 0x0001;
    private const uint DT_RIGHT = 0x0002;
    private const uint DT_VCENTER = 0x0004;
    private const uint DT_SINGLELINE = 0x0020;
    private const uint DT_END_ELLIPSIS = 0x8000;
    private const uint DT_NOPREFIX = 0x0800;

    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;

    private const int FW_NORMAL = 400;
    private const int FW_BOLD = 700;

    private const int DEFAULT_CHARSET = 1;
    private const int CLEARTYPE_QUALITY = 5;

    // 配色：**全部走 UiTheme**（单一颜色定义源）。
    // ★ 这里之前是手写的 0xRRGGBB 常量，而 GDI 的 COLORREF 是 0x00BBGGRR（BGR），
    //   导致「强调橙 0xD77800」实渲成蓝色 #0078D7，与橙色应用图标不搭。
    //   详见 UiTheme 的类注释。
    private static readonly uint ColorBackground = UiTheme.Background;
    private static readonly uint ColorPanel = UiTheme.Panel;
    private static readonly uint ColorText = UiTheme.Text;
    private static readonly uint ColorMuted = UiTheme.Muted;
    private static readonly uint ColorAccent = UiTheme.Accent;
    private static readonly uint ColorSelection = UiTheme.Selection;
    private static readonly uint ColorAccentSoft = UiTheme.AccentSoft;
    private static readonly uint ColorAccentText = UiTheme.AccentText;
    private static readonly uint ColorBorder = UiTheme.Border;
    private static readonly uint ColorBorderStrong = UiTheme.BorderStrong;
    private static readonly uint ColorFaint = UiTheme.Faint;
    private static readonly uint ColorDanger = UiTheme.Danger;
    private static readonly uint ColorSuccess = UiTheme.Success;
    private static readonly uint ColorWarning = UiTheme.Warning;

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

    // 字号层级（P1）：之前只有 9pt 一个字号，标题与正文一样大。
    private IntPtr _fontTitle;
    private IntPtr _fontHeading;
    private IntPtr _fontCaption;

    // 任务列表
    private UiSelection _selection = new();
    private TaskPage _page = TaskPage.Unavailable("尚未向 Host 取数据。");
    private UiRegion _region;
    private bool _showHelp;
    private int _taskScrollTop;
    private string? _taskNotice;
    private string? _taskProblem;

    // 配置详情
    private readonly UiConfigView _config = new();
    private int _configScrollTop;

    // 日志与完成项
    private readonly UiLogView _logs = new();
    private UiScreen _logReturnScreen = UiScreen.TaskList;
    private int _logFileScrollTop;

    // 输入 / 确认
    private readonly UiTextInput _input = new();
    private string _inputLabel = string.Empty;
    private readonly UiConfirm _confirm = new();
    private string? _pendingDeleteTaskId;
    private string? _pendingDeleteTaskName;

    // 当前画面
    private UiScreen _screen = UiScreen.TaskList;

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

    /// <summary>配置页状态（测试与诊断用）。</summary>
    public UiConfigView ConfigView => _config;

    /// <summary>日志与完成项状态（测试与诊断用）。</summary>
    public UiLogView LogView => _logs;

    /// <summary>二次确认状态（测试与诊断用）。</summary>
    public UiConfirm Confirm => _confirm;

    public void Dispose()
    {
        _windowProc = null!;
        ReleaseFonts();
    }

    /// <summary>跑消息循环，返回进程退出码。</summary>
    public int Run()
    {
        var instance = GetModuleHandle(null);

        // 窗口图标用**本模块的资源**（<c>&lt;ApplicationIcon&gt;</c> 嵌进去的那份），
        // 而不是系统的 IDI_APPLICATION —— 否则标题栏 / 任务栏会挂一个系统默认图标。
        //
        // .NET SDK 的 Win32 资源生成把 <c>&lt;ApplicationIcon&gt;</c> 的图标组
        // 放在 **RT_GROUP_ICON id = 32512**，正好是 IDI_APPLICATION 的值
        // （实测：枚举 exe 资源得到 RT_GROUP_ICON id=32512 + RT_ICON id=1..9）。
        // 前提由 <c>UiWindowStartupTests</c> 的「可执行文件里确实有这个图标组」用例钉住。
        var icon = LoadIcon(instance, (IntPtr)32512);

        if (icon == IntPtr.Zero)
        {
            // 资源里没有（理论上不会）：退回系统默认图标，绝不给窗口传 NULL。
            icon = LoadIcon(IntPtr.Zero, (IntPtr)32512);
        }

        var windowClass = new WindowClassEx
        {
            Style = CS_HREDRAW | CS_VREDRAW,
            WindowProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
            Instance = instance,
            Icon = icon,
            Cursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
            BackgroundBrush = (IntPtr)(COLOR_WINDOW_BRUSH + 1),
            ClassName = WindowClassName,
            IconSmall = IntPtr.Zero,
        };

        windowClass.Size = (uint)Marshal.SizeOf<WindowClassEx>();

        // RegisterClassExW 要的是 **WNDCLASSEX**（80 字节），不是 11 字段的那个畸形结构体。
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

        // 打开窗口就把「当前页」取回来：一次分页请求，不握全量。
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
                // 返回 1 = 已处理。自绘窗口自己擦背景，避免系统刷一遍再被盖掉。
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

            case WM_SETFOCUS:
                // 回到窗口时如果上一次没连上 Host，自动重试一次。
                //
                // 这是调试时「经常提示连不上」的主药：典型顺序是「先开 UI，再去另一个终端
                // 启 Host，然后回来点窗口」—— 之前必须手动 F5，而且不按就一直是错的状态。
                //
                // ★ 不用定时器：规范 §4 明确「无 hover 动画、无定时器」。
                // 焦点事件驱动同样能覆盖这个场景，而且空闲 CPU 仍然是 0。
                ReconnectIfUnavailable();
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

        if (_screen == UiScreen.TaskList)
        {
            // 可见行数变了 → 重新按同样起点取一页（不预取、不缓存旧页）。
            ReloadPage(_selection.PageOffset);
        }

        EnsureTaskSelectionVisible();
        EnsureConfigSelectionVisible();
        UpdateScrollBar();
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnDpiChanged(IntPtr hwnd, IntPtr wParam)
    {
        _dpi = (int)((long)wParam & 0xFFFF);

        ReleaseFonts();
        CreateFonts(_dpi);

        // 窗口缩放/换屏后重算布局，125%/150% 下不模糊。
        _layout = UiLayout.Compute(ClientWidth(hwnd), ClientHeight(hwnd), _dpi);
        EnsureConfigSelectionVisible();
        UpdateScrollBar();
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnGetMinMaxInfo(IntPtr lParam)
    {
        // 写的是 ptMinTrackSize（偏移 24 处的 POINT）。
        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MinTrackSize.X = 480;
        info.MinTrackSize.Y = 320;
        Marshal.StructureToPtr(info, lParam, false);
    }

    private void OnKeyDown(IntPtr hwnd, IntPtr wParam)
    {
        var virtualKey = (int)wParam;

        // 输入框最优先：Enter 提交、Esc 取消、左右移光标；其余键不落到下面。
        if (_input.Active)
        {
            switch (virtualKey)
            {
                case UiKeyMap.VkReturn:
                    SubmitInput();
                    break;

                case UiKeyMap.VkEscape:
                    CancelInput();
                    break;

                case 0x25:
                    _input.MoveCursor(-1);
                    break;

                case 0x27:
                    _input.MoveCursor(1);
                    break;

                default:
                    break;
            }

            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        // 二次确认浮层独占键盘。
        if (_confirm.Active)
        {
            switch (UiKeyMap.TranslateConfirm(virtualKey))
            {
                case UiAction.Yes:
                    OnConfirmAccepted();
                    break;

                case UiAction.No:
                    _confirm.Cancel();
                    break;

                default:
                    break;
            }

            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        if (_showHelp)
        {
            if (virtualKey is UiKeyMap.VkEscape or UiKeyMap.VkF1)
            {
                _showHelp = false;
                InvalidateRect(hwnd, IntPtr.Zero, false);
            }

            return;
        }

        var shift = (GetKeyState(0x10) & 0x8000) != 0;
        var action = UiKeyMap.Translate(virtualKey, shift);

        switch (_screen)
        {
            case UiScreen.TaskList:
                HandleTaskListKey(action);
                break;

            case UiScreen.ConfigDetail:
                HandleConfigKey(action);
                break;

            case UiScreen.LogView:
                HandleLogKey(action);
                break;

            case UiScreen.FilePair:
                HandleFilePairKey(virtualKey, action);
                break;
        }

        UpdateScrollBar();
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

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

    private void OnLeftButtonDown(IntPtr lParam)
    {
        if (_input.Active || _confirm.Active || _showHelp)
        {
            return;
        }

        var point = UnpackPoint(lParam);

        if (point.X < _layout.DetailLeft
            || point.Y < _layout.DetailTop
            || point.Y >= _layout.DetailTop + _layout.DetailHeight)
        {
            return;
        }

        var row = (point.Y - _layout.DetailTop) / Math.Max(1, _layout.RowHeight);

        switch (_screen)
        {
            case UiScreen.TaskList:
                {
                    // 表头占一行：点在表头上只换焦点，不选任务；
                    // 否则整列点击都会错位一条（表头 → 第 0 条，第 0 行 → 第 1 条）。
                    if (_layout.HasTaskListHeader)
                    {
                        if (row == 0)
                        {
                            _region = UiRegion.Detail;
                            break;
                        }

                        row--;
                    }

                    var index = _taskScrollTop + row;

                    if (index < 0 || index >= _page.Items.Count)
                    {
                        return;
                    }

                    _selection.Load(
                        _selection.PageOffset,
                        _page.Items.Count,
                        _page.TotalCount,
                        _selection.PageOffset + index);
                    _region = UiRegion.Detail;
                    EnsureTaskSelectionVisible();
                    break;
                }

            case UiScreen.ConfigDetail:
                {
                    var index = _configScrollTop + row;
                    _config.Select(index);
                    EnsureConfigSelectionVisible();
                    break;
                }

            case UiScreen.LogView:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    var index = _logFileScrollTop + row;

                    if (index >= 0 && index < _logs.LogFiles.Count && _logs.SelectLogFile(index))
                    {
                        EnsureLogFileVisible();
                        ReloadLogTail();
                    }
                }

                break;
        }

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    private void OnMouseWheel(IntPtr hwnd, IntPtr wParam)
    {
        var delta = (short)(((long)wParam >> 16) & 0xFFFF);
        var step = delta > 0 ? -1 : 1;

        switch (_screen)
        {
            case UiScreen.TaskList:
                MoveSelection(step);
                break;

            case UiScreen.ConfigDetail:
                _config.Move(step);
                EnsureConfigSelectionVisible();
                break;

            case UiScreen.LogView:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(step, 1);
                }
                else
                {
                    _logs.ScrollCompleted(step, 1);
                }

                break;
        }

        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnScroll(IntPtr hwnd, IntPtr wParam)
    {
        var code = (uint)((long)wParam & 0xFFFF);
        var delta = code switch
        {
            SB_LINEUP => -1,
            SB_LINEDOWN => 1,
            _ => 0,
        };

        if (code is SB_THUMBTRACK or SB_THUMBPOSITION)
        {
            var position = (int)(((long)wParam >> 16) & 0xFFFF);

            switch (_screen)
            {
                case UiScreen.TaskList:
                    JumpTo(position);
                    break;

                case UiScreen.ConfigDetail:
                    _config.Select(position);
                    EnsureConfigSelectionVisible();
                    break;

                case UiScreen.LogView:
                    if (_logs.Mode == UiLogMode.Logs)
                    {
                        _logs.ScrollLogLines(position - _logs.LogLineOffset, 1);
                    }
                    else
                    {
                        _logs.ScrollCompleted(position - _logs.CompletedOffset, 1);
                    }

                    break;
            }

            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        if (delta == 0)
        {
            return;
        }

        switch (_screen)
        {
            case UiScreen.TaskList:
                MoveSelection(delta);
                break;

            case UiScreen.ConfigDetail:
                _config.Move(delta);
                EnsureConfigSelectionVisible();
                break;

            case UiScreen.LogView:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(delta, 1);
                }
                else
                {
                    _logs.ScrollCompleted(delta, 1);
                }

                break;
        }

        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    // ------------------------------------------------------------------ 任务列表

    private void HandleTaskListKey(UiAction action)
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
                // Enter = 进入「主界面」：A/B 双列看文件（WORKLOG §85）。
                // 配置编辑仍然在 E —— 两件事分开，默认动作给最常看的那一屏。
                if (TryGetSelectedTask(out var pairTask))
                {
                    OpenFilePair(pairTask);
                }

                break;

            case UiAction.OpenConfig:
                OpenConfigForSelected();
                break;

            case UiAction.NewTask:
                _config.OpenNew();
                _screen = UiScreen.ConfigDetail;
                _configScrollTop = 0;
                _taskProblem = null;
                break;

            case UiAction.DeleteTask:
                if (TryGetSelectedTask(out var task))
                {
                    _pendingDeleteTaskId = task.TaskId;
                    _pendingDeleteTaskName = task.Name;
                    _confirm.Open(
                        UiConfirmKind.DeleteTask,
                        $"删除任务配置「{task.Name}」？只删配置，不删同步目录与任务状态数据。按 Y 确认，N 取消。");
                }
                else
                {
                    _taskProblem = "先选中一个任务再按 D。";
                }

                break;

            case UiAction.OpenLogs:
                if (TryGetSelectedTask(out var logTask))
                {
                    OpenLogs(logTask.TaskId, logTask.Name, UiScreen.TaskList);
                }
                else
                {
                    _taskProblem = "先选中一个任务再按 L。";
                }

                break;

            case UiAction.Escape:
                if (_windowHandle != IntPtr.Zero)
                {
                    DestroyWindow(_windowHandle);
                }

                break;

            default:
                break;
        }
    }

    private bool TryGetSelectedTask(out TaskSummary task)
    {
        if (_selection.SelectedIndex >= 0 && _selection.SelectedIndex < _page.Items.Count)
        {
            task = _page.Items[_selection.SelectedIndex];
            return true;
        }

        task = null!;
        return false;
    }

    private void OpenConfigForSelected()
    {
        if (!TryGetSelectedTask(out var task))
        {
            _taskProblem = "先选中一个任务再按 Enter。";
            return;
        }

        var (response, error) = HostBridge.Send<GetTaskConfigResponse>(
            new GetTaskConfigRequest { TaskId = task.TaskId },
            _pipeName);

        if (error is not null || response?.Config is null)
        {
            _taskProblem = error ?? "Host 没有返回任务配置。";
            return;
        }

        _config.OpenExisting(response.Config);
        _screen = UiScreen.ConfigDetail;
        _configScrollTop = 0;
        _taskProblem = null;
        _taskNotice = null;
    }

    private void OpenLogs(string taskId, string taskName, UiScreen returnScreen)
    {
        _logs.Open(taskId, taskName);
        _logReturnScreen = returnScreen;
        _screen = UiScreen.LogView;
        _logFileScrollTop = 0;
        ReloadLogs();
    }

    private void MoveSelection(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var direction = delta < 0 ? -1 : 1;
        _selection.Move(delta);

        if (_selection.NeedsPageReload)
        {
            var nextOffset = delta < 0
                ? Math.Max(0, _selection.PageOffset - _layout.PageSize)
                : _selection.PageOffset + _layout.PageSize;

            ReloadPage(nextOffset, followDirection: direction);
            return;
        }

        EnsureTaskSelectionVisible();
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
    private void ReloadPage(int offset, int keepAbsolute = -1, int followDirection = 0)
    {
        var safeOffset = Math.Max(0, offset);
        var limit = Math.Max(1, _layout.PageSize);

        _page = HostBridge.LoadFirstPage(_pipeName, safeOffset, limit);

        if (!_page.Available)
        {
            _selection = new UiSelection();
            _taskScrollTop = 0;
            return;
        }

        _selection.Load(_page.Offset, _page.Items.Count, _page.TotalCount, keepAbsolute);

        if (keepAbsolute < 0 && followDirection != 0)
        {
            _selection.LoadFollowing();
        }

        EnsureTaskSelectionVisible();
    }

    /// <summary>
    /// 窗口重新拿到焦点时，如果上次因为连不上 Host 而显示错误，就**自动重试一次**。
    ///
    /// ### 要解决的问题
    ///
    /// 调试时的真实顺序常常是：先起 UI（此时 Host 还没跑）→ 窗口显示「连不上 Host」→
    /// 去另一个终端起 Host → 回来看窗口。修之前这一步之后**必须手动按 F5**，
    /// 不按就一直挂着旧的错误——这就是「经常提示连不上」的体感来源。
    ///
    /// ### 为什么钉在焦点事件上
    ///
    /// 规范 §4 写的是「无定时器」（内存 + 闪烁 + 可预测性三重不划算），
    /// 而「人回到窗口」正好就是那个该重试的时刻：不需要后台轮询，
    /// 空闲时 CPU 仍是 0，也不会在用户正编辑时偷偷刷新。
    ///
    /// ### 不做什么
    ///
    /// - 不重试已经连上的情况（否则每次切窗口都多一条 IPC）；
    /// - 不动「有未保存修改」的配置页（那会丢掉草稿，而且 <see cref="ReloadConfig"/> 自己会拦）；
    /// - 新建未保存的配置也不碰。
    /// </summary>
    private void ReconnectIfUnavailable()
    {
        switch (_screen)
        {
            case UiScreen.TaskList:
                if (_page.Available)
                {
                    return;
                }

                ReloadPage(_selection.PageOffset);
                break;

            case UiScreen.ConfigDetail:
                // 草稿优先：脏或未保存时不碰，交给 F5 / S 的既有拦截逻辑。
                if (_config.IsNew || _config.Dirty || string.IsNullOrEmpty(_config.TaskId))
                {
                    return;
                }

                // 只有真的出过错才重读（连上了就不该平白多一次 IPC）。
                if (_config.Problem is null)
                {
                    return;
                }

                ReloadConfig();
                break;

            case UiScreen.FilePair:
                // 已经有运行号时**只补取一页**，不重新发起预览 ——
                // 重发会让正在算的那一轮白算，而且用户切个窗口就换一次 RunId。
                if (_previewRunId is not null)
                {
                    if (!_files.Available)
                    {
                        ReloadFiles(_fileScrollTop);
                    }
                }
                else if (_filesTaskId is not null)
                {
                    // 压根没拿到运行号（上次发起就失败了）：重新发起。
                    var (runId, error) = HostPreview.Start(_filesTaskId, _pipeName);
                    _previewRunId = runId;
                    _fileNotice = error;

                    if (runId is not null)
                    {
                        ReloadFiles(0);
                    }
                }

                break;

            case UiScreen.LogView:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    ReloadLogs();
                }
                else
                {
                    ReloadCompleted();
                }

                break;

            default:
                return;
        }
    }

    private void EnsureTaskSelectionVisible()
    {
        // ★ 用 TaskDataRows 而不是 VisibleRows：表头吃掉一行，
        // 否则最后一条任务会被滚出可视区（能选中但看不见）。
        var visible = Math.Max(1, _layout.TaskDataRows);
        var count = _page.Items.Count;
        var selected = _selection.SelectedIndex;

        if (selected >= 0)
        {
            if (selected < _taskScrollTop)
            {
                _taskScrollTop = selected;
            }
            else if (selected >= _taskScrollTop + visible)
            {
                _taskScrollTop = selected - visible + 1;
            }
        }

        _taskScrollTop = Math.Clamp(_taskScrollTop, 0, Math.Max(0, count - visible));
    }

    // ------------------------------------------------------------------ 配置页

    private void HandleConfigKey(UiAction action)
    {
        switch (action)
        {
            case UiAction.MoveUp:
                _config.Move(-1);
                EnsureConfigSelectionVisible();
                break;

            case UiAction.MoveDown:
                _config.Move(1);
                EnsureConfigSelectionVisible();
                break;

            case UiAction.PageUp:
                _config.Page(-1, _layout.VisibleRows);
                EnsureConfigSelectionVisible();
                break;

            case UiAction.PageDown:
                _config.Page(1, _layout.VisibleRows);
                EnsureConfigSelectionVisible();
                break;

            case UiAction.Home:
                _config.Home();
                EnsureConfigSelectionVisible();
                break;

            case UiAction.End:
                _config.End();
                EnsureConfigSelectionVisible();
                break;

            case UiAction.Confirm:
                ConfirmConfigField();
                break;

            case UiAction.AddRule:
                // 按下 A 的那一下，Windows 随后还会送来同一个字符的 WM_CHAR；
                // 不丢弃它，规则就会变成 "a*.tmp" 而不是 "*.tmp"（真机实测踩到过）。
                OpenInput("新增排除规则", _config.BeginAddRule(), triggerChar: 'A');
                break;

            case UiAction.RemoveRule:
                if (_config.RemoveSelectedRule() is null)
                {
                    _config.SetStatus("当前行不是排除规则；把光标移到排除规则上再按 Delete。");
                }

                EnsureConfigSelectionVisible();
                break;

            case UiAction.SaveConfig:
                SaveConfig();
                break;

            case UiAction.OpenLogs:
                if (string.IsNullOrEmpty(_config.TaskId))
                {
                    _config.SetStatus("先按 S 保存配置，再看日志与完成项。");
                }
                else
                {
                    OpenLogs(_config.TaskId, _config.TaskName, UiScreen.ConfigDetail);
                }

                break;

            case UiAction.Refresh:
                ReloadConfig();
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                if (_config.Dirty)
                {
                    _confirm.Open(
                        UiConfirmKind.DiscardChanges,
                        "放弃未保存的配置修改并返回任务列表？按 Y 放弃，N 取消。");
                }
                else
                {
                    CloseConfig();
                }

                break;

            default:
                break;
        }
    }

    private void ConfirmConfigField()
    {
        var field = _config.SelectedField;

        if (field is null)
        {
            return;
        }

        if (field.Kind is UiConfigFieldKind.Enum or UiConfigFieldKind.Bool)
        {
            _config.CycleSelected();
            return;
        }

        if (field.Kind == UiConfigFieldKind.ReadOnly)
        {
            _config.SetStatus("任务 id 是只读的。");
            return;
        }

        var initial = _config.BeginEditSelected();

        if (initial is not null)
        {
            // 编辑已有值：初值处于「全选中」，用户敲的第一个字符直接替换它
            // （否则并发数 "1" 会变成 "12" 这种静默跑偏）。
            OpenInput(field.Label, initial, selectAll: true);
        }
    }

    /// <summary>打开输入框。</summary>
    /// <param name="label">输入框标题（字段名）。</param>
    /// <param name="initial">初值。</param>
    /// <param name="triggerChar">
    /// 触发本次打开的按键所产生的字符（丢弃它）；没有则 null。
    /// </param>
    /// <param name="selectAll">初值是否全选中（第一次输入即替换）。</param>
    private void OpenInput(string label, string initial, char? triggerChar = null, bool selectAll = false)
    {
        _inputLabel = label;
        _input.Open(initial, triggerChar, selectAll);
    }

    private void SubmitInput()
    {
        _config.ApplyEditText(_input.Text);
        _input.Close();
        _inputLabel = string.Empty;
        EnsureConfigSelectionVisible();
    }

    private void CancelInput()
    {
        _config.CancelEdit();
        _input.Close();
        _inputLabel = string.Empty;
    }

    private void SaveConfig()
    {
        if (!_config.TryBuildConfig(out var config, out var localError))
        {
            _config.SetProblem(localError!);
            return;
        }

        var (response, error) = HostBridge.Send<SaveTaskConfigResponse>(
            new SaveTaskConfigRequest { Config = config },
            _pipeName);

        if (error is not null || response?.Config is null)
        {
            _config.SetProblem(error ?? "Host 没有返回保存后的配置。");
            return;
        }

        _config.MarkSaved(response.Config, response.Created);
        EnsureConfigSelectionVisible();
    }

    private void ReloadConfig()
    {
        if (_config.IsNew || string.IsNullOrEmpty(_config.TaskId))
        {
            _config.SetStatus("新建配置尚未保存，没有可刷新的内容。");
            return;
        }

        if (_config.Dirty)
        {
            _config.SetStatus("有未保存的修改：按 S 保存，或按 Esc 放弃后再刷新。");
            return;
        }

        var (response, error) = HostBridge.Send<GetTaskConfigResponse>(
            new GetTaskConfigRequest { TaskId = _config.TaskId },
            _pipeName);

        if (error is not null || response?.Config is null)
        {
            _config.SetProblem(error ?? "Host 没有返回任务配置。");
            return;
        }

        _config.OpenExisting(response.Config);
        _config.SetStatus("已从 Host 重新读取配置。");
        _configScrollTop = 0;
        EnsureConfigSelectionVisible();
    }

    private void CloseConfig()
    {
        _config.Close();
        _screen = UiScreen.TaskList;
        ReloadPage(_selection.PageOffset);
        UpdateScrollBar();
    }

    private void EnsureConfigSelectionVisible()
    {
        var visible = Math.Max(1, _layout.VisibleRows);
        var count = _config.Fields.Count;
        var selected = _config.SelectedIndex;

        if (selected >= 0)
        {
            if (selected < _configScrollTop)
            {
                _configScrollTop = selected;
            }
            else if (selected >= _configScrollTop + visible)
            {
                _configScrollTop = selected - visible + 1;
            }
        }

        _configScrollTop = Math.Clamp(_configScrollTop, 0, Math.Max(0, count - visible));
    }

    // ------------------------------------------------------------------ 日志 / 完成项

    private void HandleLogKey(UiAction action)
    {
        switch (action)
        {
            case UiAction.ToggleCompleted:
                _logs.ToggleMode();
                _logFileScrollTop = 0;

                if (_logs.Mode == UiLogMode.Completed)
                {
                    ReloadCompleted();
                }
                else if (_logs.LogFiles.Count == 0)
                {
                    ReloadLogs();
                }

                break;

            case UiAction.MoveUp:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    if (_logs.MoveLogFile(-1))
                    {
                        EnsureLogFileVisible();
                        ReloadLogTail();
                    }
                }
                else
                {
                    _logs.ScrollCompleted(-1, 1);
                }

                break;

            case UiAction.MoveDown:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    if (_logs.MoveLogFile(1))
                    {
                        EnsureLogFileVisible();
                        ReloadLogTail();
                    }
                }
                else
                {
                    _logs.ScrollCompleted(1, 1);
                }

                break;

            case UiAction.PageUp:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(-1, _layout.VisibleRows);
                }
                else
                {
                    _logs.ScrollCompleted(-1, _layout.VisibleRows);
                }

                break;

            case UiAction.PageDown:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(1, _layout.VisibleRows);
                }
                else
                {
                    _logs.ScrollCompleted(1, _layout.VisibleRows);
                }

                break;

            case UiAction.Home:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(-1, 1_000_000);
                }
                else
                {
                    _logs.ScrollCompleted(-1, 1_000_000);
                }

                break;

            case UiAction.End:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(1, 1_000_000);
                }
                else
                {
                    _logs.ScrollCompleted(1, 1_000_000);
                }

                break;

            case UiAction.Refresh:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    ReloadLogs();
                }
                else
                {
                    ReloadCompleted();
                }

                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                _logs.Close();
                _screen = _logReturnScreen;
                if (_screen == UiScreen.TaskList)
                {
                    ReloadPage(_selection.PageOffset);
                }

                break;

            default:
                break;
        }
    }

    private void ReloadLogs()
    {
        if (_logs.TaskId is not { } taskId)
        {
            return;
        }

        var (response, error) = HostBridge.Send<ListLogsResponse>(
            new ListLogsRequest { TaskId = taskId },
            _pipeName);

        if (error is not null || response is null)
        {
            _logs.SetProblem(error ?? "Host 没有返回日志文件列表。");
            return;
        }

        _logs.ApplyLogFiles(response.Files);
        _logFileScrollTop = 0;
        EnsureLogFileVisible();

        if (_logs.SelectedLogFile is { } file)
        {
            LoadLogTail(file.Name);
        }
    }

    private void ReloadLogTail()
    {
        if (_logs.SelectedLogFile is { } file)
        {
            LoadLogTail(file.Name);
        }
    }

    private void LoadLogTail(string fileName)
    {
        if (_logs.TaskId is not { } taskId)
        {
            return;
        }

        var (response, error) = HostBridge.Send<GetLogTailResponse>(
            new GetLogTailRequest { TaskId = taskId, FileName = fileName, Lines = 200 },
            _pipeName);

        if (error is not null || response is null)
        {
            _logs.SetProblem(error ?? "Host 没有返回日志内容。");
            return;
        }

        _logs.ApplyLogTail(fileName, response.Lines, response.Truncated, response.TotalLines);
    }

    private void ReloadCompleted()
    {
        if (_logs.TaskId is not { } taskId)
        {
            return;
        }

        var (response, error) = HostBridge.Send<ListCompletedItemsResponse>(
            new ListCompletedItemsRequest { TaskId = taskId, Limit = 200 },
            _pipeName);

        if (error is not null || response is null)
        {
            _logs.SetProblem(error ?? "Host 没有返回完成项。");
            return;
        }

        _logs.ApplyCompleted(response.Items, response.TotalCount, response.Truncated, response.Note);
    }

    private void EnsureLogFileVisible()
    {
        var visible = Math.Max(1, _layout.VisibleRows);
        var count = _logs.LogFiles.Count;
        var selected = _logs.LogFileIndex;

        if (selected >= 0)
        {
            if (selected < _logFileScrollTop)
            {
                _logFileScrollTop = selected;
            }
            else if (selected >= _logFileScrollTop + visible)
            {
                _logFileScrollTop = selected - visible + 1;
            }
        }

        _logFileScrollTop = Math.Clamp(_logFileScrollTop, 0, Math.Max(0, count - visible));
    }

    // ------------------------------------------------------------------ 确认 / 关闭

    private void OnConfirmAccepted()
    {
        if (!_confirm.Confirm())
        {
            return;
        }

        switch (_confirm.Kind)
        {
            case UiConfirmKind.DeleteTask:
                DeletePendingTask();
                break;

            case UiConfirmKind.DiscardChanges:
                CloseConfig();
                break;

            default:
                break;
        }
    }

    private void DeletePendingTask()
    {
        var taskId = _pendingDeleteTaskId;
        _pendingDeleteTaskId = null;
        _pendingDeleteTaskName = null;

        if (string.IsNullOrEmpty(taskId))
        {
            return;
        }

        var (response, error) = HostBridge.Send<DeleteTaskResponse>(
            new DeleteTaskRequest { TaskId = taskId },
            _pipeName);

        if (error is not null || response is null)
        {
            _taskProblem = error ?? "Host 没有返回删除结果。";
            return;
        }

        _taskNotice = response.Message ?? $"已删除任务配置「{taskId}」。";
        _taskProblem = null;
        ReloadPage(_selection.PageOffset);
        UpdateScrollBar();
    }

    // ------------------------------------------------------------------ 滚动条

    private void UpdateScrollBar()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        int total;
        int position;
        int page;

        switch (_screen)
        {
            case UiScreen.TaskList:
                total = Math.Max(1, _page.TotalCount);

                // 任务列表的可见行数要扣掉表头那一行（其余画面没有表头）。
                page = Math.Max(1, _layout.TaskDataRows);
                position = Math.Clamp(_selection.PageOffset, 0, Math.Max(0, total - 1));
                break;

            case UiScreen.ConfigDetail:
                total = Math.Max(1, _config.Fields.Count);
                page = Math.Max(1, _layout.VisibleRows);
                position = Math.Clamp(_configScrollTop, 0, Math.Max(0, total - 1));
                break;

            default:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    total = Math.Max(1, _logs.LogLines.Count);
                    page = Math.Max(1, _layout.VisibleRows);
                    position = Math.Clamp(_logs.LogLineOffset, 0, Math.Max(0, total - 1));
                }
                else
                {
                    total = Math.Max(1, _logs.CompletedItems.Count);
                    page = Math.Max(1, _layout.VisibleRows);
                    position = Math.Clamp(_logs.CompletedOffset, 0, Math.Max(0, total - 1));
                }

                break;
        }

        SetScrollRange(_windowHandle, SB_VERT, 0, Math.Max(0, total - 1), true);
        SetScrollPos(_windowHandle, SB_VERT, position, true);
        GC.KeepAlive(page);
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

            DrawPanel(dc, client, ColorBackground);
            DrawTitle(dc);

            switch (_screen)
            {
                case UiScreen.TaskList:
                    DrawTaskSummary(dc);
                    DrawTaskList(dc);
                    DrawTaskDetail(dc);
                    DrawActionBar(
                        dc,
                        _taskProblem ?? _taskNotice ?? (_page.Available ? null : _page.Problem),
                        "↑↓ 选择   Enter 配置   N 新建   D 删除   L 日志/完成项   F5 刷新   F1 帮助   Esc 退出");
                    break;

                case UiScreen.ConfigDetail:
                    DrawConfigSummary(dc);
                    DrawConfigList(dc);
                    DrawConfigDetail(dc);
                    DrawActionBar(
                        dc,
                        _config.Problem ?? _config.Status,
                        "Enter 编辑/切换   A 新增排除规则   Delete 删除规则   S 保存   L 日志   Esc 返回   F1 帮助");
                    break;

                case UiScreen.FilePair:
                    DrawFilePair(dc);
                    break;

                case UiScreen.LogView:
                    DrawLogSummary(dc);
                    DrawLogList(dc);
                    DrawLogDetail(dc);
                    DrawActionBar(
                        dc,
                        _logs.Problem ?? _logs.Status,
                        _logs.Mode == UiLogMode.Logs
                            ? "↑↓ 选日志文件   PgUp/PgDn 滚动   C 完成项   F5 刷新   Esc 返回   F1 帮助"
                            : "↑↓ / PgUp / PgDn 滚动   C 日志   F5 刷新   Esc 返回   F1 帮助");
                    break;
            }

            if (_input.Active)
            {
                DrawInputOverlay(dc);
            }

            if (_confirm.Active)
            {
                DrawConfirmOverlay(dc);
            }

            if (_showHelp)
            {
                DrawHelpOverlay(dc);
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
        var text = _screen switch
        {
            UiScreen.ConfigDetail => $"FileSync — 配置详情  {_config.TaskName}{(string.IsNullOrEmpty(_config.TaskId) ? "（新建）" : string.Empty)}",
            UiScreen.LogView => $"FileSync — 日志与完成项  {_logs.TaskName}  [{(_logs.Mode == UiLogMode.Logs ? "日志" : "完成项")}]",
            _ => _page.Available
                ? $"FileSync — 任务配置  {_page.RangeText}"
                : "FileSync — 任务配置",
        };

        DrawTextBlock(dc, rect, text, ColorText, _fontTitle, DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
    }

    // ------------------------------------------------------------------ 任务列表绘制

    private void DrawTaskSummary(IntPtr dc)
    {
        var area = SummaryArea();
        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            _region == UiRegion.Summary ? "▶ 概览" : "概览",
            ColorText,
            _fontHeading,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += lineHeight;

        var lines = new List<string>
        {
            _page.Available ? $"共 {_page.TotalCount} 条任务" : "未连接 Host",
            _page.Available ? _page.RangeText : (_page.Problem ?? "等待 Host 应答"),
        };

        if (TryGetSelectedTask(out var task))
        {
            lines.Add(string.Empty);
            lines.Add("选中任务");
            lines.Add(task.Name);
            lines.Add($"方向：{DirectionText(task.Direction)}");
            lines.Add($"状态：{StateText(task.State)}");
            lines.Add($"冲突：{task.PendingConflicts}  恢复：{task.PendingRecoveryItems}");
            lines.Add(task.LastCompleteScanAtUtc is { } scan
                ? $"上次扫描：{scan.ToLocalTime():yyyy-MM-dd HH:mm}"
                : "上次扫描：—");
        }
        else if (_page.Available)
        {
            lines.Add(string.Empty);
            lines.Add("按 Enter 打开配置");
            lines.Add("按 N 新建任务配置");
        }

        foreach (var line in lines)
        {
            if (y + _layout.RowHeight > area.Bottom)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                line,
                line.Length == 0 ? ColorMuted : ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }

        if (_page.Available)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = area.Bottom - _layout.RowHeight - 8, Right = area.Right - 8, Bottom = area.Bottom - 8 },
                "只读任务概览（当前页口径）",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    private void DrawTaskList(IntPtr dc)
    {
        var area = DetailArea();
        DrawPanel(dc, area, ColorBackground);

        var rowHeight = _layout.RowHeight;

        if (!_page.Available)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 12, Top = area.Top + 8, Right = area.Right - 12, Bottom = area.Top + 8 + rowHeight },
                _page.Problem ?? "连不上 Host。",
                ColorDanger,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            return;
        }

        if (_page.Items.Count == 0)
        {
            DrawEmptyTaskList(dc, area, rowHeight);
            return;
        }

        // 表头占掉一行（窄到放不下两行时就不画表头）。
        var hasHeader = _layout.HasTaskListHeader;
        var columns = UiTaskColumns.Compute(area.Right - area.Left, DpiToScalePercent(_dpi));
        var rowsTop = hasHeader ? area.Top + rowHeight : area.Top;

        if (hasHeader)
        {
            DrawTaskListHeader(dc, area, columns, rowHeight);
        }

        var visible = _layout.TaskDataRows;

        for (var row = 0; row < visible; row++)
        {
            var index = _taskScrollTop + row;

            if (index >= _page.Items.Count)
            {
                break;
            }

            var item = _page.Items[index];
            var top = rowsTop + row * rowHeight;
            var selected = index == _selection.SelectedIndex;

            if (selected)
            {
                DrawPanel(
                    dc,
                    new Rect { Left = area.Left + 2, Top = top, Right = area.Right - 2, Bottom = top + rowHeight },
                    ColorAccentSoft);

                // 选中行左侧一条强调条：颜色之外再加一个非颜色线索
                // （色觉障碍用户也要能看出选中的是哪一行）。
                var barLeft = area.Left + 2;
                var barWidth = ScaleForDpi(UiTaskColumns.SelectionBarWidthPx);

                DrawPanel(
                    dc,
                    new Rect { Left = barLeft, Top = top, Right = barLeft + barWidth, Bottom = top + rowHeight },
                    ColorAccent);
            }

            DrawTaskRow(dc, item, columns, top, rowHeight, selected);
        }
    }

    /// <summary>按 DPI 缩放一个 96 DPI 基准的像素值。</summary>
    private int ScaleForDpi(int px96) => Math.Max(1, (int)Math.Round(px96 * Math.Max(96, _dpi) / 96.0));

    /// <summary>
    /// DPI → 缩放百分比（96 DPI 对应 100）。
    ///
    /// ★ 两者差一个因子 96：把 <c>_dpi</c>（96/120/144）直接当百分比传进
    /// <see cref="UiTaskColumns.Compute"/> 会在 96 DPI 下抛 <see cref="ArgumentOutOfRangeException"/>，
    /// 而异常从 WM_PAINT 里逸出会让窗口永远不完成一次绘制 —— **整面全黑**。
    /// 真机验收时就是这样发现的（截图全 (0,0,0)）。所以换算只在这里写一次。
    /// </summary>
    private static int DpiToScalePercent(int dpi) => Math.Max(100, (int)Math.Round(Math.Max(96, dpi) * 100 / 96.0));

    /// <summary>
    /// 画任务列表表头：固定在列表区顶部，不随内容滚动。
    ///
    /// 表头用 <c>_fontCaption</c> + <see cref="ColorFaint"/>，
    /// 比数据行弱一档 —— 它是标签，不是内容。
    /// </summary>
    private void DrawTaskListHeader(IntPtr dc, Rect area, UiTaskColumns columns, int rowHeight)
    {
        var top = area.Top;

        // 表头区浅底 + 下边一道线，和数据行分开。
        DrawPanel(
            dc,
            new Rect { Left = area.Left, Top = top, Right = area.Right, Bottom = top + rowHeight },
            ColorPanel);

        var lineTop = top + rowHeight - 1;

        DrawPanel(
            dc,
            new Rect { Left = area.Left, Top = lineTop, Right = area.Right, Bottom = lineTop + 1 },
            ColorBorderStrong);

        foreach (var spec in columns.Specs)
        {
            var format = spec.RightAligned
                ? DT_RIGHT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS
                : DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS;

            DrawTextBlock(
                dc,
                new Rect { Left = spec.Left, Top = top, Right = spec.Right, Bottom = top + rowHeight },
                UiTaskColumns.HeaderOf(spec.Column),
                ColorFaint,
                _fontCaption,
                format);
        }
    }

    /// <summary>
    /// 画一条任务数据行：每列落在自己的列边界里，数字列右对齐，状态列是「色点 + 文字」。
    /// </summary>
    private void DrawTaskRow(
        IntPtr dc,
        TaskSummary item,
        UiTaskColumns columns,
        int top,
        int rowHeight,
        bool selected)
    {
        // 选中行是白字压在橙系浅底上，仍然用正文色（浅底够亮，不需要反色）。
        var textColor = selected ? ColorText : ColorText;
        var font = selected ? _fontBold : _fontUi;

        foreach (var spec in columns.Specs)
        {
            if (spec.Column == UiTaskColumn.State)
            {
                DrawTaskStateCell(dc, item, spec, top, rowHeight, textColor, font);
                continue;
            }

            // 名称列右侧多留一点：它紧跟着方向列，贴太近会误读成同一个词。
            var right = spec.Column == UiTaskColumn.Name ? spec.Right - ScaleForDpi(6) : spec.Right;

            var format = spec.RightAligned
                ? DT_RIGHT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS
                : DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS;

            DrawTextBlock(
                dc,
                new Rect { Left = spec.Left, Top = top, Right = Math.Max(spec.Left + 1, right), Bottom = top + rowHeight },
                UiTaskColumns.CellText(spec.Column, item),
                textColor,
                font,
                format);
        }
    }

    /// <summary>
    /// 画状态列：先一个色点，再状态文字。
    ///
    /// 色点占固定宽度的一小段，文字从它右边开始 —— 这样同一列里
    /// 所有状态文字左边界对齐，扫读时眼睛不用重新找位置。
    /// </summary>
    private void DrawTaskStateCell(
        IntPtr dc,
        TaskSummary item,
        UiTaskColumnSpec spec,
        int top,
        int rowHeight,
        uint textColor,
        IntPtr font)
    {
        var badge = UiTaskColumns.StateBadge(item.State);
        var textLeft = spec.Left;

        if (badge is { } value)
        {
            // 色点用「点」那一列的固定子宽度（约 14px @96DPI），文字紧接其后。
            var badgeWidth = ScaleForDpi(14);

            DrawTextBlock(
                dc,
                new Rect { Left = spec.Left, Top = top, Right = spec.Left + badgeWidth, Bottom = top + rowHeight },
                value.Glyph.ToString(),
                value.Color,
                font,
                DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

            textLeft = spec.Left + badgeWidth;
        }

        DrawTextBlock(
            dc,
            new Rect { Left = textLeft, Top = top, Right = spec.Right, Bottom = top + rowHeight },
            UiTaskColumns.StateText(item.State),
            textColor,
            font,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>
    /// 空状态：不是一行灰字，而是「图标 + 主标题 + 副标题 + 操作提示」居中一块。
    ///
    /// 图标用 GDI 方框和箭头画（不依赖 emoji 字体 —— 那在本机某字体缺字时会变回豆腐块），
    /// 也不引任何外部图片资源。
    /// </summary>
    private void DrawEmptyTaskList(IntPtr dc, Rect area, int rowHeight)
    {
        // 主标题 + 一行说明 + 一行提示 = 3 行，再加图标块；整块在列表区垂直居中。
        var iconSize = ScaleForDpi(36);
        var gap = ScaleForDpi(10);
        var hints = new[]
        {
            "还没有同步任务",
            "创建第一个任务，把两个目录配成对等的两端",
            "按 N 新建任务",
        };

        var blockHeight = iconSize + gap + (rowHeight * hints.Length);
        var top = area.Top + Math.Max(0, ((area.Bottom - area.Top) - blockHeight) / 2);

        // 图标：一个圆角方框 + 里面一个箭头（「两条目录互相同步」的隐喻）。
        var iconLeft = area.Left + ((area.Right - area.Left) - iconSize) / 2;
        var iconRect = new Rect { Left = iconLeft, Top = top, Right = iconLeft + iconSize, Bottom = top + iconSize };

        DrawFrame(dc, iconRect, ColorBorderStrong);

        // 箭头：一条横线 + 两端短撇（用 3 个小矩形拼，不用字符，避免字体依赖）。
        var stroke = Math.Max(1, ScaleForDpi(2));
        var midY = top + (iconSize / 2);
        var pad = ScaleForDpi(8);
        var head = ScaleForDpi(6);

        DrawPanel(
            dc,
            new Rect { Left = iconLeft + pad, Top = midY, Right = iconLeft + iconSize - pad, Bottom = midY + stroke },
            ColorAccent);

        DrawPanel(
            dc,
            new Rect { Left = iconLeft + iconSize - pad - head, Top = midY - head, Right = iconLeft + iconSize - pad, Bottom = midY },
            ColorAccent);

        DrawPanel(
            dc,
            new Rect { Left = iconLeft + iconSize - pad - head, Top = midY + stroke, Right = iconLeft + iconSize - pad, Bottom = midY + stroke + head },
            ColorAccent);

        var y = top + iconSize + gap;

        // 第 1 行：主标题（粗、正文色）。
        DrawCenteredLine(dc, area, y, rowHeight, hints[0], ColorText, _fontBold);
        y += rowHeight;

        // 第 2 行：说明（弱）。
        DrawCenteredLine(dc, area, y, rowHeight, hints[1], ColorMuted, _fontUi);
        y += rowHeight;

        // 第 3 行：操作提示（强调文字色，但不抢主标题）。
        DrawCenteredLine(dc, area, y, rowHeight, hints[2], ColorAccentText, _fontUi);
    }

    /// <summary>在列表区里水平居中画一行文字（左右各留 12px 边距）。</summary>
    private void DrawCenteredLine(IntPtr dc, Rect area, int top, int rowHeight, string text, uint color, IntPtr font)
    {
        var inset = ScaleForDpi(12);

        DrawTextBlock(
            dc,
            new Rect { Left = area.Left + inset, Top = top, Right = area.Right - inset, Bottom = top + rowHeight },
            text,
            color,
            font,
            DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    private void DrawTaskDetail(IntPtr dc)
    {
        var area = DetailInfoArea();
        DrawPanel(dc, area, ColorPanel);

        if (!TryGetSelectedTask(out var task))
        {
            return;
        }

        var x = area.Left + 12;
        var y = area.Top + 6;
        var lines = new[]
        {
            $"任务：{task.Name}  ({task.TaskId})",
            $"A：{task.RootA}",
            $"B：{task.RootB}",
            $"方向：{DirectionText(task.Direction)}   冲突策略：{task.ConflictPolicy}   状态：{StateText(task.State)}",
            task.LastCompleteScanAtUtc is { } scan
                ? $"上次完整扫描：{scan.ToLocalTime():yyyy-MM-dd HH:mm:ss}   完整性：{task.LastScanIntegrity}"
                : "上次完整扫描：—",
            task.LeaseOwner is { Length: > 0 } owner
                ? $"租约：{owner}（到期 {task.LeaseExpiresAtUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss}）"
                : "租约：无",
        };

        foreach (var line in lines)
        {
            if (y + _layout.RowHeight > area.Bottom)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + _layout.RowHeight },
                line,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }
    }

    // ------------------------------------------------------------------ 配置页绘制

    private void DrawConfigSummary(IntPtr dc)
    {
        var area = SummaryArea();
        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;
        var lineHeight = _layout.RowHeight + 4;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            "配置概要",
            ColorText,
            _fontHeading,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += lineHeight;

        var fields = _config.Fields;
        var lines = new List<string>
        {
            _config.IsNew ? "状态：新建（未保存）" : "状态：已保存",
            _config.Dirty ? "有未保存修改" : "没有未保存修改",
            // 排除规则条数要用 UiConfigView.ExcludeCount（不能读 Draft.Exclude ——
            // 那份草稿的排除规则是保存那一刻才拼出来的，平时恒为空）。
            $"字段：{fields.Count - _config.ExcludeCount} 项 + 排除规则 {_config.ExcludeCount} 条",
            string.Empty,
            $"任务名：{(_config.TaskName.Length == 0 ? "（未填）" : _config.TaskName)}",
            $"任务 ID：{(_config.TaskId.Length == 0 ? "（保存时生成）" : _config.TaskId)}",
            $"方向：{_config.Draft.Direction}",
            $"冲突策略：{_config.Draft.ConflictPolicy}",
            $"A 端：{(_config.Draft.RootA.Length == 0 ? "（未填）" : _config.Draft.RootA)}",
            $"B 端：{(_config.Draft.RootB.Length == 0 ? "（未填）" : _config.Draft.RootB)}",
        };

        foreach (var line in lines)
        {
            if (y + _layout.RowHeight > area.Bottom - _layout.RowHeight * 3)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                line,
                line.StartsWith("有未保存", StringComparison.Ordinal) ? ColorWarning : ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }

        var hintY = area.Bottom - _layout.RowHeight * 3;

        if (hintY > area.Top)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = hintY, Right = area.Right - 8, Bottom = hintY + _layout.RowHeight },
                "Enter 编辑 / 切换取值",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = hintY + _layout.RowHeight, Right = area.Right - 8, Bottom = hintY + _layout.RowHeight * 2 },
                "S 保存（Host 校验）",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = hintY + _layout.RowHeight * 2, Right = area.Right - 8, Bottom = hintY + _layout.RowHeight * 3 },
                "Esc 返回（未保存先确认）",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    private void DrawConfigList(IntPtr dc)
    {
        var area = DetailArea();
        DrawPanel(dc, area, ColorBackground);

        var fields = _config.Fields;
        var visible = _layout.VisibleRows;
        var rowHeight = _layout.RowHeight;
        var labelWidth = Math.Min(160, Math.Max(90, area.Right - area.Left) / 3);

        for (var row = 0; row < visible; row++)
        {
            var index = _configScrollTop + row;

            if (index >= fields.Count)
            {
                break;
            }

            var field = fields[index];
            var top = area.Top + row * rowHeight;
            var rect = new Rect { Left = area.Left + 2, Top = top, Right = area.Right - 2, Bottom = top + rowHeight };

            if (index == _config.SelectedIndex)
            {
                DrawPanel(dc, rect, ColorAccentSoft);
            }

            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 10, Top = top, Right = area.Left + 10 + labelWidth, Bottom = top + rowHeight },
                field.Label,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            var marker = field.Kind switch
            {
                UiConfigFieldKind.Enum => "◀ ▶ ",
                UiConfigFieldKind.Bool => "◀ ▶ ",
                UiConfigFieldKind.ExcludeRule => "规则 ",
                _ => string.Empty,
            };

            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 16 + labelWidth, Top = top, Right = area.Right - 10, Bottom = top + rowHeight },
                marker + field.Value,
                index == _config.SelectedIndex ? ColorText : ColorMuted,
                index == _config.SelectedIndex ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    private void DrawConfigDetail(IntPtr dc)
    {
        var area = DetailInfoArea();
        DrawPanel(dc, area, ColorPanel);

        var field = _config.SelectedField;

        if (field is null)
        {
            return;
        }

        var x = area.Left + 12;
        var y = area.Top + 6;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + _layout.RowHeight },
            $"当前字段：{field.Label}",
            ColorText,
            _fontHeading,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += _layout.RowHeight;

        foreach (var line in Wrap(UiConfigView.FieldHint(field), 42))
        {
            if (y + _layout.RowHeight > area.Bottom)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + _layout.RowHeight },
                line,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }
    }

    // ------------------------------------------------------------------ 日志页绘制

    private void DrawLogSummary(IntPtr dc)
    {
        var area = SummaryArea();
        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 8;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
            _logs.Mode == UiLogMode.Logs ? "日志文件" : "完成项",
            ColorText,
            _fontHeading,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        y += _layout.RowHeight + 4;

        if (_logs.Mode == UiLogMode.Logs)
        {
            var visible = _layout.VisibleRows;

            for (var row = 0; row < visible; row++)
            {
                var index = _logFileScrollTop + row;

                if (index >= _logs.LogFiles.Count)
                {
                    break;
                }

                var file = _logs.LogFiles[index];
                var top = y + row * _layout.RowHeight;
                var rect = new Rect { Left = area.Left + 2, Top = top, Right = area.Right - 2, Bottom = top + _layout.RowHeight };

                if (index == _logs.LogFileIndex)
                {
                    DrawPanel(dc, rect, ColorAccentSoft);
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = top, Right = area.Right - 8, Bottom = top + _layout.RowHeight },
                    file.Name,
                    index == _logs.LogFileIndex ? ColorText : ColorMuted,
                    index == _logs.LogFileIndex ? _fontBold : _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            }
        }
        else
        {
            var lines = new[]
            {
                $"共 {_logs.CompletedTotal} 项已完成操作",
                _logs.CompletedTruncated ? "只显示最近一部分（有界）" : "全部显示",
                string.Empty,
                "来源：journal 的 OperationCompleted 记录",
                "只读，不提供撤销 / 重试",
            };

            foreach (var line in lines)
            {
                if (y + _layout.RowHeight > area.Bottom)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = area.Right - 8, Bottom = y + _layout.RowHeight },
                    line,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                y += _layout.RowHeight;
            }
        }
    }

    private void DrawLogList(IntPtr dc)
    {
        var area = DetailArea();
        DrawPanel(dc, area, ColorBackground);

        var visible = _layout.VisibleRows;
        var rowHeight = _layout.RowHeight;

        if (_logs.Mode == UiLogMode.Logs)
        {
            if (_logs.LogLines.Count == 0)
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = area.Left + 12, Top = area.Top + 8, Right = area.Right - 12, Bottom = area.Top + 8 + rowHeight },
                    _logs.LogFiles.Count == 0 ? "没有日志文件。" : "这个日志文件是空的。",
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
                return;
            }

            for (var row = 0; row < visible; row++)
            {
                var index = _logs.LogLineOffset + row;

                if (index >= _logs.LogLines.Count)
                {
                    break;
                }

                var top = area.Top + row * rowHeight;

                DrawTextBlock(
                    dc,
                    new Rect { Left = area.Left + 10, Top = top, Right = area.Right - 10, Bottom = top + rowHeight },
                    _logs.LogLines[index],
                    ColorText,
                    _fontMono,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            }

            return;
        }

        if (_logs.CompletedItems.Count == 0)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 12, Top = area.Top + 8, Right = area.Right - 12, Bottom = area.Top + 8 + rowHeight },
                "还没有完成项。",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            return;
        }

        for (var row = 0; row < visible; row++)
        {
            var index = _logs.CompletedOffset + row;

            if (index >= _logs.CompletedItems.Count)
            {
                break;
            }

            var item = _logs.CompletedItems[index];
            var top = area.Top + row * rowHeight;
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{item.CompletedAtUtc.ToLocalTime():MM-dd HH:mm:ss}  [{item.Side}] {item.Action}  {item.Path}");

            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 10, Top = top, Right = area.Right - 10, Bottom = top + rowHeight },
                line,
                ColorText,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    private void DrawLogDetail(IntPtr dc)
    {
        var area = DetailInfoArea();
        DrawPanel(dc, area, ColorPanel);

        var x = area.Left + 12;
        var y = area.Top + 6;

        var lines = new List<string>();

        if (_logs.Mode == UiLogMode.Logs)
        {
            if (_logs.SelectedLogFile is { } file)
            {
                lines.Add($"文件：{file.Name}");
                lines.Add($"大小：{file.LengthBytes} 字节   修改：{file.LastWriteTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                lines.Add($"显示：第 {_logs.LogLineOffset + 1} 行起 / 共 {_logs.LogLines.Count} 行（尾部）");
            }
            else
            {
                lines.Add("还没有选中日志文件。");
            }
        }
        else
        {
            lines.Add("完成项来自 journal 的 OperationCompleted 记录。");
            lines.Add($"显示：第 {_logs.CompletedOffset + 1} 项起 / 共 {_logs.CompletedItems.Count} 项（最近优先）");
        }

        foreach (var line in lines)
        {
            if (y + _layout.RowHeight > area.Bottom)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = area.Right - 10, Bottom = y + _layout.RowHeight },
                line,
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }
    }

    // ------------------------------------------------------------------ 浮层

    private void DrawActionBar(IntPtr dc, string? message, string hints)
    {
        var area = new Rect
        {
            Left = 0,
            Top = _layout.ActionBarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ClientHeight,
        };

        DrawPanel(dc, area, ColorPanel);
        DrawFrame(dc, area, ColorBorder);

        var isProblem = message is not null
            && (_taskProblem == message || _config.Problem == message || _logs.Problem == message);

        if (!string.IsNullOrEmpty(message))
        {
            // 反馈分级：错误 = 红、其余 = 正文色。
            // ★ 之前只有「错误 / 非错误」两档，成功提示和普通提示长得一样。
            var isSuccess = !isProblem
                && (message == _taskNotice || message == _config.Status || message == _logs.Status);

            DrawTextBlock(
                dc,
                new Rect { Left = 12, Top = area.Top + 6, Right = area.Right - 12, Bottom = area.Top + 6 + _layout.RowHeight },
                message,
                isProblem ? ColorDanger : isSuccess ? ColorSuccess : ColorText,
                isProblem ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }

        DrawTextBlock(
            dc,
            new Rect { Left = 12, Top = area.Top + 10 + _layout.RowHeight, Right = area.Right - 12, Bottom = area.Bottom - 4 },
            hints,
            ColorMuted,
            _fontCaption,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
    }

    private void DrawInputOverlay(IntPtr dc)
    {
        var width = Math.Min(_layout.ClientWidth - 40, 560);
        var height = Math.Min(_layout.ClientHeight - 40, 120);
        var left = (_layout.ClientWidth - width) / 2;
        var top = _layout.ClientHeight - height - 24;

        var area = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };
        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        DrawTextBlock(
            dc,
            new Rect { Left = area.Left + 12, Top = area.Top + 8, Right = area.Right - 12, Bottom = area.Top + 8 + _layout.RowHeight },
            $"编辑：{_inputLabel}（Enter 确认，Esc 取消）",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        var inputRect = new Rect
        {
            Left = area.Left + 12,
            Top = area.Top + 14 + _layout.RowHeight,
            Right = area.Right - 12,
            Bottom = area.Bottom - 10,
        };

        DrawPanel(dc, inputRect, ColorPanel);
        DrawFrame(dc, inputRect, ColorSelection);

        DrawTextBlock(
            dc,
            new Rect { Left = inputRect.Left + 8, Top = inputRect.Top, Right = inputRect.Right - 8, Bottom = inputRect.Bottom },
            _input.Text + "▏",
            ColorText,
            _fontUi,
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
    }

    private void DrawConfirmOverlay(IntPtr dc)
    {
        var width = Math.Min(_layout.ClientWidth - 40, 520);
        var height = Math.Min(_layout.ClientHeight - 40, 180);
        var left = (_layout.ClientWidth - width) / 2;
        var top = (_layout.ClientHeight - height) / 2 - 20;

        var area = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        var lines = new List<string>
        {
            _confirm.Kind switch
            {
                UiConfirmKind.DeleteTask => "确认删除任务配置",
                UiConfirmKind.DiscardChanges => "确认放弃未保存的修改",
                _ => "确认",
            },
            string.Empty,
        };

        foreach (var part in Wrap(_confirm.Text, 44))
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
                line.StartsWith('[') ? ColorAccentText : ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }
    }

    private void DrawHelpOverlay(IntPtr dc)
    {
        var width = Math.Min(_layout.ClientWidth - 40, 520);
        var height = Math.Min(_layout.ClientHeight - 40, 260);
        var left = (_layout.ClientWidth - width) / 2;
        var top = (_layout.ClientHeight - height) / 2 - 20;

        var area = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        var lines = new[]
        {
            "帮助（F1 或 Esc 关闭）",
            string.Empty,
            "任务列表：↑↓ 选择，Enter 打开配置，N 新建，D 删除",
            "配置页：↑↓ 选字段，Enter 编辑文本 / 切换枚举与开关",
            "配置页：A 新增排除规则，Delete 删除选中排除规则",
            "配置页：S 保存（校验在 Host），L 看日志与完成项",
            "日志页：↑↓ 选日志文件，PgUp/PgDn 滚动，C 切完成项",
            "通用：F5 刷新，Esc 返回上一层 / 关闭帮助",
            "确认层：Y 确认，N / Esc 取消",
            string.Empty,
            "本窗口只做两件事：配置同步任务、查看配置的日志与完成项。",
            "所有写入都经 Host 校验；UI 不直接改基线或文件。",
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

    // ------------------------------------------------------------------ 布局辅助

    private Rect SummaryArea() => new()
    {
        Left = _layout.SummaryLeft,
        Top = _layout.SummaryTop + 26,
        Right = _layout.SummaryLeft + _layout.SummaryWidth,
        Bottom = _layout.SummaryTop + _layout.SummaryHeight,
    };

    private Rect DetailArea() => new()
    {
        Left = _layout.DetailLeft,
        Top = _layout.DetailTop + 26,
        Right = _layout.DetailLeft + _layout.DetailWidth,
        Bottom = _layout.DetailTop + _layout.DetailHeight,
    };

    private Rect DetailInfoArea() => new()
    {
        Left = _layout.DetailLeft,
        Top = _layout.DetailInfoTop,
        Right = _layout.DetailLeft + _layout.DetailWidth,
        Bottom = _layout.DetailInfoTop + _layout.DetailInfoHeight,
    };

    // ------------------------------------------------------------------ GDI 辅助

    private void CreateFonts(int dpi)
    {
        var scale = Math.Max(96, dpi) / 96.0;

        // 字号层级：标题 > 区块标题 > 正文 > 说明（见 UiTheme.FontSizes）。
        // ★ 仍然**只在建窗 / DPI 变化时创建**，绝不在 WM_PAINT 里建。
        _fontTitle = CreateUiFont(UiTheme.FontSizes.Title, scale, FW_BOLD);
        _fontHeading = CreateUiFont(UiTheme.FontSizes.Heading, scale, FW_BOLD);
        _fontUi = CreateUiFont(UiTheme.FontSizes.Body, scale, FW_NORMAL);
        _fontBold = CreateUiFont(UiTheme.FontSizes.Body, scale, FW_BOLD);
        _fontCaption = CreateUiFont(UiTheme.FontSizes.Caption, scale, FW_NORMAL);
        _fontMono = CreateMonoFont(UiTheme.FontSizes.Mono, scale);
    }

    /// <summary>建一个 UI 字体（微软雅黑 UI）。</summary>
    /// <param name="points">磅值。</param>
    /// <param name="scale">DPI 缩放系数。</param>
    /// <param name="weight">字重（<see cref="FW_NORMAL"/> / <see cref="FW_BOLD"/>）。</param>
    private static IntPtr CreateUiFont(double points, double scale, int weight)
    {
        var height = -(int)Math.Round(points * 96 / 72.0 * scale);

        return CreateFontW(height, 0, 0, 0, weight, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
    }

    /// <summary>建一个等宽字体（路径、日志、ID 用）。</summary>
    /// <param name="points">磅值。</param>
    /// <param name="scale">DPI 缩放系数。</param>
    private static IntPtr CreateMonoFont(double points, double scale)
    {
        var height = -(int)Math.Round(points * 96 / 72.0 * scale);

        return CreateFontW(height, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Consolas");
    }

    private void ReleaseFonts()
    {
        foreach (var font in new[] { _fontUi, _fontBold, _fontMono, _fontTitle, _fontHeading, _fontCaption })
        {
            if (font != IntPtr.Zero)
            {
                DeleteObject(font);
            }
        }

        _fontUi = IntPtr.Zero;
        _fontBold = IntPtr.Zero;
        _fontMono = IntPtr.Zero;
        _fontTitle = IntPtr.Zero;
        _fontHeading = IntPtr.Zero;
        _fontCaption = IntPtr.Zero;
    }

    private static void DrawPanel(IntPtr dc, Rect rect, uint color)
    {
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

    private static Point UnpackPoint(IntPtr lParam)
    {
        var value = (long)lParam;

        return new Point
        {
            X = (short)(value & 0xFFFF),
            Y = (short)((value >> 16) & 0xFFFF),
        };
    }

    private static IEnumerable<string> Wrap(string text, int chunk)
    {
        var size = Math.Max(4, chunk);

        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    /// <summary>
    /// 方向/状态的人话走 <see cref="UiTaskColumns"/> 的**单一实现**。
    ///
    /// 之前这里和列表行各有一份，且宽度不一致（详情区「A → B」带空格、列表行「A → B」），
    /// 现在只有一份 —— 否则改措辞时总会漏一处。
    /// </summary>
    private static string DirectionText(SyncDirection direction) => UiTaskColumns.DirectionText(direction);

    private static string StateText(TaskRunState state) => UiTaskColumns.StateText(state);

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
    /// 必须与 Win32 声明逐字节一致（72 字节）。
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

    /// <summary><c>MINMAXINFO</c> —— 五个 POINT，40 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    /// <summary><c>WNDCLASSEX</c>（12 个字段 / 80 字节），配 <c>RegisterClassExW</c>。</summary>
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

    // ★ 下面每个带 A/W 双版本（GetModuleHandleW / RegisterClassExW / CreateWindowExW /
    //   GetMessageW / DispatchMessageW / DefWindowProcW /
    //   DrawTextW / CreateFontW / MessageBoxW / LoadIconW / LoadCursorW）的声明，
    //   都**显式写死 W 入口**（EntryPoint + ExactSpelling = true）。
    //
    //   原因（真实踩过）：**不写 CharSet 时，默认是 CharSet.Ansi**。
    //   CLR 的探测顺序是「先找 <名字>A，找不到再找 <名字>（无后缀）」——
    //   user32.dll 里 `DefWindowProcA` 存在、`DefWindowProc`（无后缀）**不存在**，
    //   所以它就绑上了 A 版本。
    //
    //   于是：窗口是 Unicode 创建的，默认消息处理却走 ANSI 路径，
    //   UTF-16 标题按 ANSI 字节读，在第一个零字节处截断 ——
    //   症状是「原生标题栏只显示第一个字母 F」。
    //   （实测反证：把 DefWindowProcW 改回 DefWindowProcA，标题立刻退回 1 个字符；
    //   改成 DefWindowProcW 就恢复完整 15 个字符。）
    //   详见 WORKLOG §77 与 docs/experiments/20-UI真机验收-Win32互操作与排除规则.md。
    //
    // ★ 反例（同样实测踩过）：**TranslateMessage 没有 A/W 双版本**。
    //   user32.dll 只导出无后缀的 TranslateMessage；
    //   GetProcAddress("TranslateMessageW") 与 ("TranslateMessageA") 都返回 0。
    //   写成 TranslateMessageW 会在运行时抛 EntryPointNotFoundException
    //   （进程以 0xE0434352 退出，窗口一闪就没）。
    //   所以「有 A/W 双版本」这个前提必须**实测**过，不能想当然 ——
    //   下面每条都用 GetProcAddress 当场验（见 tests/FileSync.Tests/Win32UnicodeInteropTests.cs）。

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW", ExactSpelling = true, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW", ExactSpelling = true, SetLastError = true)]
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

    [DllImport("user32.dll", EntryPoint = "DestroyWindow", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "ShowWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll", EntryPoint = "UpdateWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(IntPtr hwnd);

    // ★ 下面这几个必须**显式指向 W 变体**（见类注释「A/W 变体陷阱」）。
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMessageW", ExactSpelling = true)]
    private static extern int GetMessage(ref NativeMessage message, IntPtr hwnd, int minFilter, int maxFilter);

    // ★ TranslateMessage **没有 A/W 双版本**：user32.dll 里只导出无后缀的 TranslateMessage
    //   （实测 GetProcAddress("TranslateMessageW") 与 ("TranslateMessageA") 都查不到）。
    //   所以这里必须写无后缀名；写成 TranslateMessageW 会在运行时抛
    //   EntryPointNotFoundException（实测踩过：窗口一闪就没、进程以 0xE0434352 退出）。
    [DllImport("user32.dll", EntryPoint = "TranslateMessage", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    // DispatchMessageW 返回 LRESULT（IntPtr），**不是 BOOL**。
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DispatchMessageW", ExactSpelling = true)]
    private static extern IntPtr DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", EntryPoint = "PostQuitMessage", ExactSpelling = true)]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DefWindowProcW", ExactSpelling = true)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "BeginPaint", ExactSpelling = true)]
    private static extern IntPtr BeginPaint(IntPtr hwnd, ref PaintStruct paint);

    [DllImport("user32.dll", EntryPoint = "EndPaint", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hwnd, ref PaintStruct paint);

    [DllImport("user32.dll", EntryPoint = "InvalidateRect", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll", EntryPoint = "GetClientRect", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, ref Rect rect);

    [DllImport("user32.dll", EntryPoint = "SetScrollRange", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetScrollRange(IntPtr hwnd, int bar, int min, int max, bool redraw);

    [DllImport("user32.dll", EntryPoint = "SetScrollPos", ExactSpelling = true, SetLastError = true)]
    private static extern int SetScrollPos(IntPtr hwnd, int bar, int position, bool redraw);

    [DllImport("user32.dll", EntryPoint = "GetKeyState", ExactSpelling = true)]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DrawTextW", ExactSpelling = true)]
    private static extern int DrawTextW(IntPtr deviceContext, string text, int length, ref Rect rect, uint format);

    // FrameRect / FillRect 等没有 A/W 双版本，直接写死入口名（不靠 CLR 探测）。
    [DllImport("user32.dll", EntryPoint = "FrameRect", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FrameRectNative(IntPtr deviceContext, ref Rect rect, IntPtr brush);

    [DllImport("user32.dll", EntryPoint = "FillRect", ExactSpelling = true)]
    private static extern int FillRect(IntPtr deviceContext, ref Rect rect, IntPtr brush);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("gdi32.dll", EntryPoint = "SetBkMode", ExactSpelling = true)]
    private static extern int SetBkMode(IntPtr deviceContext, int mode);

    [DllImport("gdi32.dll", EntryPoint = "SetTextColor", ExactSpelling = true)]
    private static extern uint SetTextColor(IntPtr deviceContext, uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFontW", ExactSpelling = true)]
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

    [DllImport("gdi32.dll", EntryPoint = "CreateSolidBrush", ExactSpelling = true)]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll", EntryPoint = "DeleteObject", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr @object);

    [DllImport("gdi32.dll", EntryPoint = "SelectObject", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr @object);

    // LoadIconW / LoadCursorW 的第二个参数是 LPCWSTR，但资源 id 要用 MAKEINTRESOURCE
    // （把 id 放进指针低位）—— 所以类型是 IntPtr，调用方传 (IntPtr)32512。
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadIconW", ExactSpelling = true)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadCursorW", ExactSpelling = true)]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW", ExactSpelling = true)]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
