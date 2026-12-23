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

    /// <summary>窗口最小化时恢复用。</summary>
    private const int SW_RESTORE = 9;
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);
    private const int COLOR_WINDOW_BRUSH = 5;
    private const int TRANSPARENT_BKMODE = 1;

    // 消息

    private const uint WM_PAINT = 0x000F;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_SHOWWINDOW = 0x0018;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private const uint WM_VSCROLL = 0x0115;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_SETFOCUS = 0x0007;
    private const uint WM_KILLFOCUS = 0x0008;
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

    /// <summary>
    /// 路径式省略（<c>DrawTextW</c> 标志）：在目录分隔符处省略。
    ///
    /// ★ 只从**末尾**往回丢路径段（<c>\\server\…\tail</c>）。用户要的是「中间截断」
    /// （开头分段 + <c>…</c> + 末尾几个分段），而 Win32 的 <c>DT_*_ELLIPSIS</c> 全家都没有这种语义：
    /// <c>DT_END_ELLIPSIS</c> 砍尾、<c>DT_PATH_ELLIPSIS</c> 砍头、<c>DT_WORD_ELLIPSIS</c> 按词砍尾。
    /// 所以中间截断由 <see cref="UiTaskColumns.MiddleEllipsis"/> 在**算文字**时做，
    /// 这里保留本常量只为标明可用性（目前目录列改走 <see cref="DT_END_ELLIPSIS"/> 兜底）。
    /// </summary>
    private const uint DT_PATH_ELLIPSIS = 0x00004000;

    private const uint DT_NOPREFIX = 0x0800;

    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;

    /// <summary>窗口类要 CS_DBLCLKS 才会收到 <c>WM_LBUTTONDBLCLK</c>（双击行打开）。</summary>
    private const uint CS_DBLCLKS = 0x0008;

    /// <summary>光标资源 id：箭头 / 手型（<c>MAKEINTRESOURCE</c>）。</summary>
    private const int IDC_HAND = 32649;

    /// <summary><c>WM_SETCURSOR</c> 的命中码 <c>HTCLIENT</c>。</summary>
    private const int HTCLIENT = 1;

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
    private static readonly uint ColorSunken = UiTheme.Sunken;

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

    // 新建任务快速对话框（只收 A / B 目录 + 自动任务名）
    private readonly UiNewTaskView _newTask = new();

    // 日志与完成项
    private readonly UiLogView _logs = new();
    private UiScreen _logReturnScreen = UiScreen.TaskList;
    private int _logFileScrollTop;

    // 输入 / 确认
    private readonly UiTextInput _input = new();
    private string _inputLabel = string.Empty;

    /// <summary>输入框现在是给谁在用（配置页字段 / 文件双列抽屉）。</summary>
    private InputOwner _inputOwner = InputOwner.Config;

    /// <summary>抽屉输入框正在改哪一项（提交时据此分派）。</summary>
    private DrawerInputTarget _drawerInputTarget = DrawerInputTarget.None;

    /// <summary>抽屉里「编辑规则」时的规则下标。</summary>
    private int _drawerInputRuleIndex = -1;

    private readonly UiConfirm _confirm = new();
    private string? _pendingDeleteTaskId;
    private string? _pendingDeleteTaskName;

    // 当前画面
    private UiScreen _screen = UiScreen.TaskList;

    // 底栏按钮 + 说明板块
    /// <summary>最近一次执行的操作（右侧说明板块展示它的说明）。</summary>
    private UiCommand? _lastCommand;

    /// <summary>最近一次操作发生在哪个画面（<see cref="UiCommandBar.IsCurrent"/> 用来防跨画面串高亮）。</summary>
    private UiScreen? _lastCommandScreen;

    /// <summary>
    /// 动作栏是否**持有焦点**（决定按钮要不要描强调色）。
    ///
    /// 「最近一次操作」与「当前焦点」是两件事，以前混成了一个：
    /// 点一下「立即同步」就永远亮着橙黄，切到列表、切到别的窗口也不掉，
    /// 看起来就像「失焦后颜色没清」。现在只有下面两种情形才亮：
    /// <list type="bullet">
    /// <item>用 Tab / 方向键把焦点切进底栏（区域 = <see cref="UiRegion.ActionBar"/>）；</item>
    /// <item>刚刚点了一个底栏按钮（鼠标点击也是给这个按钮焦点）。</item>
    /// </list>
    /// 任何把注意力移开的动作（Tab 离开、点列表、窗口失焦）都清掉它。
    /// </summary>
    private bool _commandFocused;

    /// <summary>
    /// 界面在眼前时，多久回 Host 取一次任务状态。
    ///
    /// ### 为什么这里可以有定时器（而规范里写着「无定时器」）
    ///
    /// 规范禁的是「**空闲**时也空转」。用户对这件事的口径说得很清楚：
    /// **「打开 UI 界面就是操作，退出 UI、只剩后台跑的时候才叫不操作」**。
    /// 所以判据不是「鼠标多久没动」，而是**窗口在不在眼前**：
    /// 最小化 / 隐藏 / 关掉 → 立刻 KillTimer，一个 tick 都不跑；
    /// 只有窗口真的可见时才每 <see cref="StatusRefreshIntervalMs"/> 取一次。
    ///
    /// 10 秒的依据：这一列要说的是「NAS 断了没」这种事，
    /// 比它更细的精度对用户没有意义，而更稀又会让人以为卡住了。
    /// 每次只发一条 ListTasks（一页），Host 侧不碰端点、不扫盘。
    /// </summary>
    private const uint StatusRefreshIntervalMs = 10_000;

    /// <summary>状态刷新定时器的 id（窗口级唯一）。</summary>
    private const nuint StatusRefreshTimerId = 1;

    /// <summary>状态刷新定时器当前是否装着（避免重复 SetTimer / KillTimer）。</summary>
    private bool _statusRefreshTimerArmed;

    /// <summary>最近一次算出的按钮落位（画和点用同一份）。</summary>
    private IReadOnlyList<UiCommandPlacement> _commandBar = [];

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

    /// <summary>新建任务对话框状态（测试与诊断用）。</summary>
    public UiNewTaskView NewTaskView => _newTask;

    /// <summary>日志与完成项状态（测试与诊断用）。</summary>
    public UiLogView LogView => _logs;

    /// <summary>二次确认状态（测试与诊断用）。</summary>
    public UiConfirm Confirm => _confirm;

    public void Dispose()
    {
        CancelFilePairWork();
        CancelSyncNowWork();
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
            Style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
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
        _layout = UiLayout.Compute(
            ClientWidth(_windowHandle),
            ClientHeight(_windowHandle),
            _dpi);

        // ★ 先把窗口显示出来，再异步取第一页。
        //   之前在这里同步 ReloadPage(0)：Host 不在时窗口要等 3 秒连接超时，
        //   再叠加 WM_SIZE 里的同步取页，真机实测 6 秒才可见、12 秒才响应。
        ShowWindow(_windowHandle, SW_SHOW);
        UpdateWindow(_windowHandle);

        // 窗口一显示出来就算「在操作」：立刻装上状态刷新定时器
        //（用户口径：打开 UI 就是操作，只剩后台跑才叫不操作）。
        SyncStatusRefreshTimer(_windowHandle);

        UpdateScrollBar();
        RequestTaskPageReload(0);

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

    /// <summary>
    /// 把窗口叫到前台（双击两次图标时，第二个实例广播激活消息）。
    ///
    /// 最小化时先恢复再置前：只调 <c>SetForegroundWindow</c> 的话，
    /// 最小化的窗口不会「弹出来」，用户看起来像「点了没反应」。
    /// </summary>
    private void BringToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        SetForegroundWindow(hwnd);
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // 「把已有界面叫到前台」：第二个实例（双击两次图标）会广播这条消息。
        // 必须在 switch 之前判：它不是 WM_APP 段的固定消息，号是注册来的。
        if (UiActivation.MessageId != 0 && message == UiActivation.MessageId)
        {
            BringToFront(hwnd);
            return IntPtr.Zero;
        }

        switch (message)
        {
            case WM_PAINT:
                Paint(hwnd);
                return IntPtr.Zero;

            case WM_ERASEBKGND:
                // 返回 1 = 已处理。自绘窗口自己擦背景，避免系统刷一遍再被盖掉。
                return 1;

            case WM_APP_UI:
                DrainUiQueue();
                return IntPtr.Zero;

            case WM_TIMER:
                // 只有状态刷新这一个定时器（id 对不上就不认，免得将来加了别的也往这里走）。
                if ((nuint)wParam == StatusRefreshTimerId)
                {
                    OnStatusRefreshTick(hwnd);
                    return IntPtr.Zero;
                }

                // 不是我们的定时器：交回默认处理（其它 id 将来可能有人用）。
                return DefWindowProc(hwnd, message, wParam, lParam);

            case WM_SIZE:
                OnSize(hwnd);

                // 最小化 / 还原都经由 WM_SIZE：这里决定要不要继续刷新。
                SyncStatusRefreshTimer(hwnd);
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

            case WM_LBUTTONDBLCLK:
                OnLeftButtonDown(lParam, doubleClick: true);
                return IntPtr.Zero;

            case WM_SETCURSOR:
                return OnSetCursor(lParam) ? (IntPtr)1 : DefWindowProc(hwnd, message, wParam, lParam);

            case WM_MOUSEWHEEL:
                OnMouseWheel(hwnd, wParam);
                return IntPtr.Zero;

            case WM_VSCROLL:
                OnScroll(hwnd, wParam);
                return IntPtr.Zero;

            case WM_SHOWWINDOW:
                SyncStatusRefreshTimer(hwnd);
                return IntPtr.Zero;

            case WM_KILLFOCUS:
                // 窗口失去键盘焦点：不要把「上次点的按钮」继续描成当前操作。
                if (_commandFocused)
                {
                    _commandFocused = false;
                    InvalidateRect(hwnd, IntPtr.Zero, false);
                }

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
                // 窗口没了必须先拆定时器：否则消息会打到一个已销毁的 hwnd 上。
                DisarmStatusRefreshTimer(hwnd);
                CancelFilePairWork();
                ReleaseFonts();
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProc(hwnd, message, wParam, lParam);
        }
    }

    /// <summary>
    /// 切画面时重算布局：右侧「快捷键与操作说明」板块**只在非任务列表**上占宽度，
    /// 画面一变就得重算 —— 否则从任务列表进配置页会出现「说明板块没地方画」，
    /// 而退回任务列表又会留一条 260px 的黑边。
    ///
    /// ★ 不动 <c>_screen</c>，只按**当前** <c>_screen</c> 重算；调用方先设完再看这里。
    /// </summary>
    private void RefreshLayoutForScreen()
    {
        var width = _windowHandle != IntPtr.Zero ? ClientWidth(_windowHandle) : _layout.ClientWidth;
        var height = _windowHandle != IntPtr.Zero ? ClientHeight(_windowHandle) : _layout.ClientHeight;

        _layout = UiLayout.Compute(width, height, _dpi);
    }

    /// <summary>
    /// 按「窗口在不在眼前」装 / 拆状态刷新定时器。
    ///
    /// ### 这就是「操作」与「不操作」的分界线
    ///
    /// 用户的口径：**打开 UI 界面就算在操作；退出 UI、只剩后台跑，才叫不操作**。
    /// 所以判据不是「鼠标多久没动」——人盯着窗口看却不动手，仍然算在操作，
    /// 界面上的「B 端可达性」必须跟着变。
    ///
    /// 只在这三种情形**不**刷新（一个 tick 都不跑）：
    /// <list type="bullet">
    /// <item>窗口最小化（<see cref="IsIconic"/>）—— 用户看不见，刷新毫无意义；</item>
    /// <item>窗口隐藏（还没显示 / 已隐藏）；</item>
    /// <item>窗口已销毁（消息循环退出，只剩 Host 后台跑）。</item>
    /// </list>
    ///
    /// ★ 用窗口定时器（<c>SetTimer</c>）而不是后台线程/`Task.Delay` 循环：
    /// 定时器由消息循环驱动，窗口不可见时**根本没装**，所以空闲时 CPU 仍然是 0；
    /// 而且它天然活在 UI 线程上，不需要跨线程同步。
    /// </summary>
    /// <param name="hwnd">窗口句柄。</param>
    private void SyncStatusRefreshTimer(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _windowHandle != hwnd)
        {
            return;
        }

        if (!UiStatusRefresh.ShouldRefresh(IsWindowVisible(hwnd), IsIconic(hwnd)))
        {
            DisarmStatusRefreshTimer(hwnd);
            return;
        }

        if (_statusRefreshTimerArmed)
        {
            // 已经装着：不要重复 SetTimer（会新建一个，旧的永远拆不掉）。
            return;
        }

        var id = SetTimer(hwnd, StatusRefreshTimerId, StatusRefreshIntervalMs, IntPtr.Zero);

        // 装不上（极罕见）就当没有这个功能：界面照常可用，只是不会自动刷新。
        _statusRefreshTimerArmed = id != 0;
    }

    /// <summary>拆掉状态刷新定时器（幂等）。</summary>
    /// <param name="hwnd">窗口句柄。</param>
    private void DisarmStatusRefreshTimer(IntPtr hwnd)
    {
        if (!_statusRefreshTimerArmed)
        {
            return;
        }

        _statusRefreshTimerArmed = false;

        if (hwnd != IntPtr.Zero)
        {
            KillTimer(hwnd, StatusRefreshTimerId);
        }
    }

    /// <summary>
    /// 定时到了：只重取**当前这一页**任务，别的一律不动。
    ///
    /// 刻意做得很轻：
    /// <list type="bullet">
    /// <item>只发一条 <c>ListTasks</c>（一页），Host 侧不碰端点、不扫盘；</item>
    /// <item>保留当前页起点与选中项（绝对下标），不会把用户正在看的那一行刷掉；</item>
    /// <item>其它画面（配置页 / 日志 / 文件对）不动 —— 那些页面上的编辑不能被后台刷新打断。</item>
    /// </list>
    /// </summary>
    /// <param name="hwnd">窗口句柄。</param>
    private void OnStatusRefreshTick(IntPtr hwnd)
    {
        // 定时器可能与「窗口刚被隐藏」擦肩而过：每次 tick 都再确认一次。
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            DisarmStatusRefreshTimer(hwnd);
            return;
        }

        if (_screen != UiScreen.TaskList)
        {
            return;
        }

        // 正在输入 / 确认层 / 帮助浮层 / 只读提示：不要在这时候换数据（会让人输一半的内容对不上新页）。
        if (_input.Active || _confirm.Active || _showHelp || _readOnlyNotice.Active)
        {
            return;
        }

        RequestTaskPageReload(
            _selection.PageOffset,
            keepAbsolute: _selection.AbsoluteIndex);
    }

    private void OnSize(IntPtr hwnd)
    {
        _layout = UiLayout.Compute(
            ClientWidth(hwnd),
            ClientHeight(hwnd),
            _dpi);

        if (_screen == UiScreen.TaskList && _page.Available && _windowHandle == hwnd)
        {
            // 可见行数变了 → 异步按同样起点取一页（不预取、不缓存旧页）。
            // Host 不可达时页面本来就不是 Available：这里不再触发 IPC，拖窗口不会再每次卡 3 秒。
            // 选中项用绝对下标保留，窗口缩放不会跳回第一行。
            RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
        }

        if (_screen == UiScreen.FilePair)
        {
            RefreshPairLayout();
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
        _layout = UiLayout.Compute(
            ClientWidth(hwnd),
            ClientHeight(hwnd),
            _dpi);

        if (_screen == UiScreen.FilePair)
        {
            RefreshPairLayout();
        }

        if (_screen == UiScreen.TaskList && _page.Available && _windowHandle == hwnd)
        {
            RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
        }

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

        // 输入框最优先：Enter 提交、Esc 取消、左右/Home/End 移光标、Delete 删后字符、Ctrl+V 粘贴。
        if (_input.Active)
        {
            var ctrl = (GetKeyState(0x11) & 0x8000) != 0;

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

                case UiKeyMap.VkHome:
                    _input.Home();
                    break;

                case UiKeyMap.VkEnd:
                    _input.End();
                    break;

                case UiKeyMap.VkDelete:
                    _input.DeleteForward();
                    break;

                case 0x56 when ctrl:
                    if (TryReadClipboardText() is { } pasted)
                    {
                        _input.Insert(pasted);
                    }

                    break;

                default:
                    break;
            }

            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        // 新建任务对话框独占键盘（↑↓ 选行，Enter 浏览目录 / 创建，Esc 取消）。
        if (_newTask.Active)
        {
            switch (virtualKey)
            {
                case UiKeyMap.VkUp:
                    _newTask.Move(-1);
                    break;

                case UiKeyMap.VkDown:
                case UiKeyMap.VkTab:
                    _newTask.Move(1);
                    break;

                case UiKeyMap.VkReturn:
                    if (_newTask.SelectedRow == UiNewTaskRow.Create)
                    {
                        SubmitNewTask();
                    }
                    else
                    {
                        PickNewTaskRoot(_newTask.SelectedRow);
                    }

                    break;

                case UiKeyMap.VkEscape:
                    _newTask.Close();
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

        // 只读提示浮层独占键盘（↑↓ / PgUp PgDn 滚动，Enter / Esc 关闭）。
        if (_readOnlyNotice.Active)
        {
            var page = ReadOnlyVisibleRows();

            switch (virtualKey)
            {
                case UiKeyMap.VkUp:
                    _readOnlyNotice.ScrollBy(-1, page);
                    break;

                case UiKeyMap.VkDown:
                    _readOnlyNotice.ScrollBy(1, page);
                    break;

                case UiKeyMap.VkPageUp:
                    _readOnlyNotice.ScrollBy(-page, page);
                    break;

                case UiKeyMap.VkPageDown:
                    _readOnlyNotice.ScrollBy(page, page);
                    break;

                case UiKeyMap.VkHome:
                    _readOnlyNotice.ScrollToStart();
                    break;

                case UiKeyMap.VkEnd:
                    _readOnlyNotice.ScrollToEnd(page);
                    break;

                case UiKeyMap.VkEscape:
                case UiKeyMap.VkReturn:
                    _readOnlyNotice.Close();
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

        // Ctrl+Enter = 「立即同步」（任务列表 / 文件双列）。
        // 先于普通 Translate 判：Enter 单按是「打开」，带 Ctrl 才是写盘操作 ——
        // 两种意图差别很大，不能靠上下文猜，所以用显式修饰键分开。
        if ((GetKeyState(0x11) & 0x8000) != 0 && virtualKey == UiKeyMap.VkReturn)
        {
            Dispatch(virtualKey, UiAction.SyncNow);
            UpdateScrollBar();
            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        var action = UiKeyMap.Translate(virtualKey, shift);

        Dispatch(virtualKey, action);

        UpdateScrollBar();
        InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    private void OnChar(IntPtr wParam)
    {
        if (_screen == UiScreen.FilePair && _fileSearchActive)
        {
            var typed = (char)(wParam.ToInt64() & 0xFFFF);

            // 只追加可打印字符；退格 / 回车 / Esc 走 WM_KEYDOWN，那一条已经处理了。
            if (typed >= 0x20 && typed != 0x7F)
            {
                _fileSearchBuffer += typed;
                InvalidateRect(_windowHandle, IntPtr.Zero, false);
            }

            return;
        }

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

    private void OnLeftButtonDown(IntPtr lParam, bool doubleClick = false)
    {
        var point = UnpackPoint(lParam);

        // 浮层优先（模态），其次是底栏按钮，最后才是列表行。
        if (HandleOverlayClick(point.X, point.Y))
        {
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        RefreshCommandBar();

        var command = UiCommandBar.Hit(_commandBar, point.X, point.Y);

        if (command is not null)
        {
            // 点底栏按钮 = 把焦点交给动作栏（鼠标点击也是「聚焦」，与键盘 Tab 同一语义）。
            _commandFocused = true;

            Dispatch(0, command.Action);
            UpdateScrollBar();
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        // 点到禁用按钮：不执行，但把它的说明显示到右侧板块 ——
        // 否则灰按钮「点不动又不知道为什么」。
        if (UiCommandBar.HitAny(_commandBar, point.X, point.Y) is { } disabled)
        {
            _commandFocused = true;
            RecordCommand(disabled.Action);
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        if (_input.Active || _confirm.Active || _showHelp || _readOnlyNotice.Active)
        {
            return;
        }

        // 点到按钮以外的地方：焦点离开动作栏，橙黄高亮必须掉。
        // 放在这里（而不是每个分支里各写一遍）：底栏之下全是「别处」，一处收口不会漏。
        if (_commandFocused)
        {
            _commandFocused = false;
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
        }

        // 文件双列：自己一套几何（工具条控件 / 抽屉盖层 / 双列行）。
        if (_screen == UiScreen.FilePair)
        {
            HandleFilePairClick(point.X, point.Y);
            UpdateScrollBar();
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        // 日志页：可点的都在左侧面板（标签页 + 日志文件列表），右侧正文不可点。
        if (_screen == UiScreen.LogView)
        {
            HandleLogClick(point.X, point.Y);
            UpdateScrollBar();
            InvalidateRect(_windowHandle, IntPtr.Zero, false);
            return;
        }

        // 列表区行命中：用绘制时的同一个区域（DetailArea，已扣掉顶部标题条），
        // 否则点第 N 行会跑到第 N+1 行。
        var area = ToUiRect(DetailArea());
        var rowHeight = Math.Max(1, _layout.RowHeight);

        switch (_screen)
        {
            case UiScreen.TaskList:
                {
                    var headerRows = _layout.HasTaskListHeader ? 1 : 0;

                    // 表头占一行：点在表头上只换焦点，不选任务。
                    if (UiRowHits.OnHeader(area, rowHeight, headerRows, point.X, point.Y))
                    {
                        _region = UiRegion.Detail;
                        break;
                    }

                    var index = UiRowHits.RowAt(
                        area,
                        rowHeight,
                        headerRows,
                        _taskScrollTop,
                        _page.Items.Count,
                        point.X,
                        point.Y);

                    if (index < 0)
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

                    // 双击行 = 打开（与 Enter 同一个动作，不另开逻辑）。
                    if (doubleClick)
                    {
                        Dispatch(0, UiAction.Confirm);
                    }

                    break;
                }

            case UiScreen.ConfigDetail:
                {
                    var index = UiRowHits.RowAt(
                        area,
                        rowHeight,
                        headerRows: 0,
                        _configScrollTop,
                        _config.Fields.Count,
                        point.X,
                        point.Y);

                    if (index < 0)
                    {
                        return;
                    }

                    _config.Select(index);
                    EnsureConfigSelectionVisible();

                    // 单击字段行即「选中 + 执行」：枚举 / 开关直接循环取值，
                    // 文本与排除规则打开输入框，只读字段给提示（与 Enter 同一个动作）。
                    // 第二下（双击消息）不再重复触发，否则枚举会被连翻两步。
                    if (doubleClick)
                    {
                        break;
                    }

                    Dispatch(0, UiAction.Confirm);
                    break;
                }
        }

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>浮层上的点击（确认 / 取消 / 确定 / 关闭）。返回 true 表示这次点击已被浮层吃掉。</summary>
    private bool HandleOverlayClick(int x, int y)
    {
        if (_newTask.Active)
        {
            HandleNewTaskClick(x, y);
            return true;
        }

        if (_confirm.Active)
        {
            var area = UiOverlays.ConfirmArea(_layout.ClientWidth, _layout.ClientHeight);
            var (ok, cancel) = UiOverlays.ConfirmButtons(area, _dpi);

            if (ok.Contains(x, y))
            {
                OnConfirmAccepted();
            }
            else if (cancel.Contains(x, y))
            {
                _confirm.Cancel();
            }

            return true;
        }

        if (_input.Active)
        {
            var area = UiOverlays.InputArea(_layout.ClientWidth, _layout.ClientHeight);
            var (ok, cancel) = UiOverlays.InputButtons(area, _dpi);

            if (ok.Contains(x, y))
            {
                SubmitInput();
            }
            else if (cancel.Contains(x, y))
            {
                CancelInput();
            }

            return true;
        }

        if (_readOnlyNotice.Active)
        {
            var area = UiOverlays.ReadOnlyArea(_layout.ClientWidth, _layout.ClientHeight);

            if (UiOverlays.ReadOnlyCloseButton(area, _dpi).Contains(x, y))
            {
                _readOnlyNotice.Close();
            }

            return true;
        }

        if (_showHelp)
        {
            var area = UiOverlays.HelpArea(_layout.ClientWidth, _layout.ClientHeight);

            if (UiOverlays.HelpCloseButton(area, _dpi).Contains(x, y))
            {
                _showHelp = false;
            }

            return true;
        }

        return false;
    }

    private void OnMouseWheel(IntPtr hwnd, IntPtr wParam)
    {
        // 只读提示浮层开着：滚轮滚动浮层内容（其它模态层直接吞掉滚轮）。
        if (_readOnlyNotice.Active && !_input.Active && !_confirm.Active && !_showHelp && !_newTask.Active)
        {
            var noticeDelta = (short)(((long)wParam >> 16) & 0xFFFF);
            _readOnlyNotice.ScrollBy(noticeDelta > 0 ? -1 : 1, ReadOnlyVisibleRows());
            InvalidateRect(hwnd, IntPtr.Zero, false);
            return;
        }

        // 浮层开着时（模态）滚轮不该改背后的选中项 / 滚动位置。
        if (_input.Active || _confirm.Active || _showHelp || _newTask.Active || _readOnlyNotice.Active)
        {
            return;
        }

        // 文件双列的筛选输入态：滚轮不抢输入焦点。
        if (_screen == UiScreen.FilePair && _fileSearchActive)
        {
            return;
        }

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

            case UiScreen.FilePair:
                MoveFileSelection(step);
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

    /// <summary>
    /// 鼠标在可点控件上时换成手型光标（静默提示「这里可以点」）。
    ///
    /// 只靠 <c>WM_SETCURSOR</c> 事件，不装定时器、不做 hover 重绘 —— 空闲 CPU 仍然为 0。
    /// 返回 true 表示已处理（调了 <c>SetCursor</c>）。
    /// </summary>
    private bool OnSetCursor(IntPtr lParam)
    {
        if (((long)lParam & 0xFFFF) != HTCLIENT)
        {
            return false;
        }

        var position = default(Point);

        if (!GetCursorPos(out position) || !ScreenToClient(_windowHandle, ref position))
        {
            return false;
        }

        if (!IsClickableAt(position.X, position.Y))
        {
            return false;
        }

        SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND));
        return true;
    }

    /// <summary>客户区坐标是否落在可点的控件上（浮层按钮 / 文件双列工具条控件 / 底栏按钮）。</summary>
    private bool IsClickableAt(int x, int y)
    {
        if (_newTask.Active)
        {
            var geometry = UiNewTaskLayout.Compute(
                _layout.ClientWidth,
                _layout.ClientHeight,
                _layout.RowHeight,
                _dpi);

            return UiNewTaskLayout.Hit(geometry, x, y) != UiNewTaskHit.None
                || UiNewTaskLayout.IsBrowseAt(geometry, x, y);
        }

        if (_confirm.Active)
        {
            var area = UiOverlays.ConfirmArea(_layout.ClientWidth, _layout.ClientHeight);
            var (ok, cancel) = UiOverlays.ConfirmButtons(area, _dpi);

            return ok.Contains(x, y) || cancel.Contains(x, y);
        }

        if (_input.Active)
        {
            var area = UiOverlays.InputArea(_layout.ClientWidth, _layout.ClientHeight);
            var (ok, cancel) = UiOverlays.InputButtons(area, _dpi);

            return ok.Contains(x, y) || cancel.Contains(x, y);
        }

        if (_readOnlyNotice.Active)
        {
            var area = UiOverlays.ReadOnlyArea(_layout.ClientWidth, _layout.ClientHeight);

            return UiOverlays.ReadOnlyCloseButton(area, _dpi).Contains(x, y);
        }

        if (_showHelp)
        {
            var area = UiOverlays.HelpArea(_layout.ClientWidth, _layout.ClientHeight);

            return UiOverlays.HelpCloseButton(area, _dpi).Contains(x, y);
        }

        if (_screen == UiScreen.FilePair)
        {
            RefreshPairLayout();

            if (UiPairToolbar.Hit(PairChips(), x, y) is not null)
            {
                return true;
            }

            // 抽屉里的控件（并发数 / 冲突策略 / 排除规则）也是可点的。
            if (_drawerOpen
                && UiPairHits.InDrawer(_pairLayout, _layout.ClientWidth, _layout.ActionBarTop, x, y)
                && UiDrawerPanel.Hit(DrawerRows(), DrawerContent(), x, y) is { Control: not UiDrawerControl.None })
            {
                return true;
            }
        }

        // 日志页：两个标签页 + （日志模式下）文件列表行都可点。
        if (_screen == UiScreen.LogView)
        {
            var panel = LogPanel();

            if (UiLogPanel.HitTab(panel, x, y) is not null)
            {
                return true;
            }

            if (_logs.Mode == UiLogMode.Logs
                && UiLogPanel.FileRowAt(panel, _logFileScrollTop, _logs.LogFiles.Count, x, y) >= 0)
            {
                return true;
            }
        }

        // 配置页：字段行单击即执行（编辑 / 切换取值）。
        if (_screen == UiScreen.ConfigDetail
            && UiRowHits.RowAt(
                ToUiRect(DetailArea()),
                _layout.RowHeight,
                headerRows: 0,
                _configScrollTop,
                _config.Fields.Count,
                x,
                y) >= 0)
        {
            return true;
        }

        RefreshCommandBar();

        return UiCommandBar.Hit(_commandBar, x, y) is not null;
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

                case UiScreen.FilePair:
                    ScrollFileRows(position, absolute: true);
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

            case UiScreen.FilePair:
                ScrollFileRows(delta, absolute: false);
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
                MoveSelection(-TaskFitRows());
                break;

            case UiAction.PageDown:
                MoveSelection(TaskFitRows());
                break;

            case UiAction.Home:
                JumpTo(0);
                break;

            case UiAction.End:
                JumpTo(int.MaxValue);
                break;

            case UiAction.FocusNext:
                _region = UiKeyMap.NextRegion(_region);
                _commandFocused = _region == UiRegion.ActionBar;
                break;

            case UiAction.FocusPrevious:
                _region = UiKeyMap.NextRegion(_region, backwards: true);
                _commandFocused = _region == UiRegion.ActionBar;
                break;

            case UiAction.Refresh:
                RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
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

            case UiAction.SyncNow:
                if (TryGetSelectedTask(out var syncTask))
                {
                    StartSyncNow(syncTask.TaskId, syncTask.Name);
                }
                else
                {
                    _taskProblem = "先选中一个任务再同步。";
                }

                break;

            case UiAction.NewTask:
                // 新建任务只弹一个轻量对话框（选 A/B 两个目录，任务名自动生成），
                // 17 个高级字段等建完再进配置页改。
                _newTask.Open();
                _taskProblem = null;
                break;

            case UiAction.DeleteTask:
                if (TryGetSelectedTask(out var task))
                {
                    _pendingDeleteTaskId = task.TaskId;
                    _pendingDeleteTaskName = task.Name;
                    _confirm.Open(
                        UiConfirmKind.DeleteTask,
                        $"删除任务配置「{task.Name}」？只删配置，不删同步目录与任务状态数据。点「确认」执行，点「取消」返回。");
                }
                else
                {
                    _taskProblem = "先选中一个任务。";
                }

                break;

            case UiAction.OpenLogs:
                if (TryGetSelectedTask(out var logTask))
                {
                    OpenLogs(logTask.TaskId, logTask.Name, UiScreen.TaskList);
                }
                else
                {
                    _taskProblem = "先选中一个任务。";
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
            _taskProblem = "先选中一个任务。";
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
        RefreshLayoutForScreen();
        _configScrollTop = 0;
        _taskProblem = null;
        _taskNotice = null;
    }

    private void OpenLogs(string taskId, string taskName, UiScreen returnScreen)
    {
        _logs.Open(taskId, taskName);
        _logReturnScreen = returnScreen;
        _screen = UiScreen.LogView;
        RefreshLayoutForScreen();
        _logFileScrollTop = 0;
        RequestLogsReload();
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

            RequestTaskPageReload(nextOffset, followDirection: direction);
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

        RequestTaskPageReload(pageStart, keepAbsolute: target);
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

                RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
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

                RequestConfigReload();
                break;

            case UiScreen.FilePair:
                // 已经有运行号且只是缺页时只补取一页；预览失败 / 没拿到运行号才重新发起。
                // 全部走后台线程，焦点切换不会卡在 3 秒连接超时上。
                if (_filesTaskId is not null && (_previewRunId is null || _filePreviewFailed))
                {
                    StartFilePreview(_filesTaskId);
                }
                else if (_previewRunId is not null && !_files.Available)
                {
                    RequestFilePage(_files.Offset, FilePageSelect.Keep);
                }

                break;

            case UiScreen.LogView:
                // 只有真的出过错才重读（连上了就不该每次切窗口都多一轮 IPC）。
                if (_logs.Problem is null)
                {
                    return;
                }

                if (_logs.Mode == UiLogMode.Logs)
                {
                    RequestLogsReload();
                }
                else
                {
                    RequestCompletedReload();
                }

                break;

            default:
                return;
        }
    }

    private void EnsureTaskSelectionVisible()
    {
        // ★ 用 TaskFitRows 而不是 VisibleRows：表头与顶部标题条吃掉高度，
        // 否则最后一条任务会被滚出可视区（能选中但看不见）。
        var visible = Math.Max(1, TaskFitRows());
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
                _config.Page(-1, DetailFitRows());
                EnsureConfigSelectionVisible();
                break;

            case UiAction.PageDown:
                _config.Page(1, DetailFitRows());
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
                    _config.SetStatus("当前行不是排除规则：先把光标移到排除规则上。");
                }

                EnsureConfigSelectionVisible();
                break;

            case UiAction.SaveConfig:
                SaveConfig();
                break;

            case UiAction.OpenLogs:
                if (string.IsNullOrEmpty(_config.TaskId))
                {
                    _config.SetStatus("先保存配置，再看日志与完成项。");
                }
                else
                {
                    OpenLogs(_config.TaskId, _config.TaskName, UiScreen.ConfigDetail);
                }

                break;

            case UiAction.Refresh:
                RequestConfigReload();
                break;

            case UiAction.Help:
                _showHelp = !_showHelp;
                break;

            case UiAction.Escape:
                if (_config.Dirty)
                {
                    _confirm.Open(
                        UiConfirmKind.DiscardChanges,
                        "放弃未保存的配置修改并返回任务列表？点「确认」放弃，点「取消」返回。");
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

        if (UiConfigView.IsSyncRootField(field.Key))
        {
            PickConfigRoot(field);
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

    /// <summary>配置页的同步目录字段：打开系统文件夹选择框（只允许目录）。</summary>
    /// <param name="field">当前选中的字段（必须是 rootA / rootB）。</param>
    private void PickConfigRoot(UiConfigField field)
    {
        var current = _config.CurrentRoot(field.Key);
        var picked = Win32FolderPicker.Pick(_windowHandle, $"选择{field.Label}", current);

        if (picked is null)
        {
            return;
        }

        if (_config.ApplyPickedDirectory(field.Key, picked))
        {
            EnsureConfigSelectionVisible();
        }

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>输入框的归属（同一个输入框被配置页与抽屉共用）。</summary>
    private enum InputOwner
    {
        /// <summary>配置页字段编辑。</summary>
        Config = 0,

        /// <summary>文件双列抽屉（并发数 / 排除规则）。</summary>
        Drawer,
    }

    /// <summary>抽屉输入框提交时的目标。</summary>
    private enum DrawerInputTarget
    {
        /// <summary>不在抽屉输入态。</summary>
        None = 0,

        /// <summary>并发数（文本）。</summary>
        Concurrency,

        /// <summary>新增排除规则。</summary>
        AddRule,

        /// <summary>编辑已有排除规则（下标在 <c>_drawerInputRuleIndex</c>）。</summary>
        EditRule,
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
        _inputOwner = InputOwner.Config;
        _input.Open(initial, triggerChar, selectAll);
    }

    /// <summary>提交输入框（发给它当时的主人：配置草稿 / 抽屉）。</summary>
    private void SubmitInput()
    {
        if (_inputOwner == InputOwner.Drawer)
        {
            var text = _input.Text;
            _input.Close();
            _inputLabel = string.Empty;
            _inputOwner = InputOwner.Config;
            SubmitDrawerInput(text);
            return;
        }

        _config.ApplyEditText(_input.Text);
        _input.Close();
        _inputLabel = string.Empty;
        EnsureConfigSelectionVisible();
    }

    private void CancelInput()
    {
        if (_inputOwner == InputOwner.Drawer)
        {
            _drawerInputTarget = DrawerInputTarget.None;
            _drawerInputRuleIndex = -1;
        }

        _config.CancelEdit();
        _input.Close();
        _inputLabel = string.Empty;
        _inputOwner = InputOwner.Config;
    }

    // ------------------------------------------------------------------ 新建任务对话框

    /// <summary>在新建任务框里为 A / B 的一端打开文件夹选择框。</summary>
    /// <param name="row">目标行。</param>
    private void PickNewTaskRoot(UiNewTaskRow row)
    {
        if (row == UiNewTaskRow.Create)
        {
            return;
        }

        _newTask.Select(row);

        var title = row == UiNewTaskRow.RootA ? "选择 A 端目录" : "选择 B 端目录";
        var picked = Win32FolderPicker.Pick(_windowHandle, title, _newTask.CurrentRoot(row));

        if (picked is not null)
        {
            _newTask.SetRoot(row, picked);
        }

        InvalidateRect(_windowHandle, IntPtr.Zero, false);
    }

    /// <summary>提交新建任务（只发 SaveTaskConfig，校验全在 Host）。</summary>
    private void SubmitNewTask()
    {
        if (!_newTask.TryBuildConfig(out var config, out var error))
        {
            _newTask.SetProblem(error!);
            return;
        }

        var (response, sendError) = HostBridge.Send<SaveTaskConfigResponse>(
            new SaveTaskConfigRequest { Config = config },
            _pipeName);

        if (sendError is not null || response?.Config is null)
        {
            _newTask.SetProblem(sendError ?? "Host 没有返回保存后的配置。");
            return;
        }

        var saved = response.Config;
        _newTask.Close();
        _taskProblem = null;

        // ★ 首次配置完成 → 直接开同步（用户点「创建」就是想把 A 的内容弄到 B）。
        //
        // 之前只显示「已新建任务配置」就结束，用户以为程序会自动同步，结果什么都没发生
        // （WORKLOG §111 / 待办 #36）。现在建完立即跑一轮：先只读预览算差异，再提交执行。
        //
        // 代价说清楚：这一步会**写文件**（不是预览）—— 但它是新建任务后唯一符合意图的动作，
        // 且默认策略是 KeepBoth + 删除进回收区，不会静默丢东西。
        _syncNowResult = null;
        StartSyncNow(saved.TaskId, saved.Name);

        RequestTaskPageReload(0);
        UpdateScrollBar();
    }

    private void HandleNewTaskClick(int x, int y)
    {
        var geometry = UiNewTaskLayout.Compute(
            _layout.ClientWidth,
            _layout.ClientHeight,
            _layout.RowHeight,
            _dpi);

        switch (UiNewTaskLayout.Hit(geometry, x, y))
        {
            case UiNewTaskHit.RowA:
                PickNewTaskRoot(UiNewTaskRow.RootA);
                break;

            case UiNewTaskHit.RowB:
                PickNewTaskRoot(UiNewTaskRow.RootB);
                break;

            case UiNewTaskHit.Primary:
                SubmitNewTask();
                break;

            case UiNewTaskHit.Secondary:
                _newTask.Close();
                break;
        }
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

    private void ReloadConfig() => RequestConfigReload();

    private void CloseConfig()
    {
        _config.Close();
        _screen = UiScreen.TaskList;
        RefreshLayoutForScreen();
        RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
        UpdateScrollBar();
    }

    private void EnsureConfigSelectionVisible()
    {
        var visible = Math.Max(1, DetailFitRows());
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
                    RequestCompletedReload();
                }
                else if (_logs.LogFiles.Count == 0)
                {
                    RequestLogsReload();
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
                    _logs.ScrollLogLines(-1, DetailFitRows());
                }
                else
                {
                    _logs.ScrollCompleted(-1, DetailFitRows());
                }

                break;

            case UiAction.PageDown:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    _logs.ScrollLogLines(1, DetailFitRows());
                }
                else
                {
                    _logs.ScrollCompleted(1, DetailFitRows());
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
                    RequestLogsReload();
                }
                else
                {
                    RequestCompletedReload();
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
                    RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
                }

                break;

            default:
                break;
        }
    }

    private void ReloadLogs() => RequestLogsReload();

    private void ReloadLogTail()
    {
        if (_logs.SelectedLogFile is { } file)
        {
            RequestLogTail(file.Name);
        }
    }

    private void LoadLogTail(string fileName) => RequestLogTail(fileName);

    private void ReloadCompleted() => RequestCompletedReload();

    /// <summary>当前左侧面板几何（日志页的标签页与文件列表；画和点用同一份）。</summary>
    private UiLogPanelLayout LogPanel() =>
        UiLogPanel.Compute(ToUiRect(SummaryArea()), _layout.RowHeight, _dpi);

    /// <summary>日志页的鼠标点击：顶部两个标签页 → 日志文件列表行。</summary>
    private void HandleLogClick(int x, int y)
    {
        var panel = LogPanel();

        // 点非当前标签才切换（点当前标签什么也不做）。
        if (UiLogPanel.HitTab(panel, x, y) is { } tab && tab != _logs.Mode)
        {
            Dispatch(0, UiAction.ToggleCompleted);
            return;
        }

        if (_logs.Mode != UiLogMode.Logs)
        {
            return;
        }

        var index = UiLogPanel.FileRowAt(panel, _logFileScrollTop, _logs.LogFiles.Count, x, y);

        if (index >= 0 && _logs.SelectLogFile(index))
        {
            EnsureLogFileVisible();
            ReloadLogTail();
        }
    }

    private void EnsureLogFileVisible()
    {
        var visible = Math.Max(1, LogPanel().VisibleRows);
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
        RequestTaskPageReload(_selection.PageOffset, keepAbsolute: _selection.AbsoluteIndex);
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

                // 任务列表的可见行数要扣掉表头与标题条（其余画面没有表头）。
                page = Math.Max(1, TaskFitRows());
                position = Math.Clamp(_selection.PageOffset, 0, Math.Max(0, total - 1));
                break;

            case UiScreen.ConfigDetail:
                total = Math.Max(1, _config.Fields.Count);
                page = Math.Max(1, DetailFitRows());
                position = Math.Clamp(_configScrollTop, 0, Math.Max(0, total - 1));
                break;

            case UiScreen.FilePair:
                // 文件双列以前落进 default，滚动条接的是日志行数、OnScroll 也没有分支 ——
                // 现在接当前页筛选后的行数（翻页用 PgUp/PgDn/Home/End，由 Host 分页）。
                total = Math.Max(1, VisibleFileRows().Count);
                page = Math.Max(1, _pairLayout.VisibleRows);
                position = Math.Clamp(_fileScrollTop, 0, Math.Max(0, total - page));
                break;

            case UiScreen.LogView:
                if (_logs.Mode == UiLogMode.Logs)
                {
                    total = Math.Max(1, _logs.LogLines.Count);
                    page = Math.Max(1, DetailFitRows());
                    position = Math.Clamp(_logs.LogLineOffset, 0, Math.Max(0, total - 1));
                }
                else
                {
                    total = Math.Max(1, _logs.CompletedItems.Count);
                    page = Math.Max(1, DetailFitRows());
                    position = Math.Clamp(_logs.CompletedOffset, 0, Math.Max(0, total - 1));
                }

                break;

            default:
                total = 1;
                page = 1;
                position = 0;
                break;
        }

        var maxPosition = _screen == UiScreen.FilePair
            ? Math.Max(0, total - page)
            : Math.Max(0, total - 1);

        // 内容不足一页时隐藏滚动条（之前 3 条任务也常驻一条滚动条）。
        ShowScrollBar(_windowHandle, SB_VERT, total > page);
        SetScrollRange(_windowHandle, SB_VERT, 0, maxPosition, true);
        SetScrollPos(_windowHandle, SB_VERT, Math.Clamp(position, 0, maxPosition), true);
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
            DrawToolbar(dc);

            switch (_screen)
            {
                case UiScreen.TaskList:
                    DrawTaskSummary(dc);
                    DrawTaskList(dc);
                    DrawTaskDetail(dc);
                    DrawActionBar(
                        dc,
                        _taskProblem ?? _taskNotice ?? _syncNowProgress ?? _syncNowResult
                            ?? (_page.Available ? null : _page.Problem));
                    break;

                case UiScreen.ConfigDetail:
                    DrawConfigSummary(dc);
                    DrawConfigList(dc);
                    DrawConfigDetail(dc);
                    DrawActionBar(
                        dc,
                        _config.Problem ?? _config.Status);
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
                        _logs.Problem ?? _logs.Status);
                    break;
            }

            // 右侧「快捷键与操作说明」板块只在**配置 / 日志 / 文件双列**上常驻；
            // 任务列表不显示它 —— 任务列表的 F1 帮助浮层已经有完整键位表（用户要求去掉这块）。
            DrawHelpPanel(dc);

            // 抽屉是覆盖层：必须画在常驻说明板块之后，否则会被说明板块盖住（只剩一列标签可见）。
            if (_screen == UiScreen.FilePair && _drawerOpen)
            {
                DrawFileDrawer(dc);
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

            if (_newTask.Active)
            {
                DrawNewTaskOverlay(dc);
            }

            if (_readOnlyNotice.Active)
            {
                DrawReadOnlyNoticeOverlay(dc);
            }
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

    /// <summary>
    /// 顶部工具条：第一行标题，第二行操作按钮。
    ///
    /// 旧版把按钮排在窗口最底部的底栏里（鼠标要跨整屏）；现在按钮贴在内容上方，
    /// 底部只留一行状态 / 错误提示。
    /// </summary>
    private void DrawToolbar(IntPtr dc)
    {
        if (_layout.ToolbarHeight <= 0)
        {
            return;
        }

        var area = new Rect
        {
            Left = 0,
            Top = _layout.ToolbarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ToolbarTop + _layout.ToolbarHeight,
        };

        DrawPanel(dc, area, ColorPanel);
        DrawPanel(dc, new Rect { Left = area.Left, Top = area.Bottom - 1, Right = area.Right, Bottom = area.Bottom }, ColorBorder);

        DrawTitle(dc);

        RefreshCommandBar();

        foreach (var placement in _commandBar)
        {
            DrawCommandButton(dc, placement);
        }
    }

    private void DrawTitle(IntPtr dc)
    {
        var top = _layout.ToolbarTop + 1;
        var rect = new Rect { Left = 12, Top = top, Right = _layout.ClientWidth - 12, Bottom = top + _layout.RowHeight };
        var text = _screen switch
        {
            UiScreen.ConfigDetail => $"FileSync — 配置详情  {_config.TaskName}{(string.IsNullOrEmpty(_config.TaskId) ? "（新建）" : string.Empty)}",
            UiScreen.LogView => $"FileSync — 日志与完成项  {_logs.TaskName}  [{(_logs.Mode == UiLogMode.Logs ? "日志" : "完成项")}]",
            _ => _page.Available
                ? $"FileSync — 任务配置  {_page.RangeText}"
                : "FileSync — 任务配置",
        };

        DrawTextBlock(dc, rect, text, ColorText, _fontTitle, DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    // ------------------------------------------------------------------ 任务列表绘制

    private void DrawTaskSummary(IntPtr dc)
    {
        var area = SummaryArea();
        DrawPanel(dc, area, ColorPanel);

        // 焦点区（Tab 切到左侧概览时）：整个抽屉套一圈强调色框，
        // 与标题里的「▶」双保险（不看颜色也看得出来）。
        if (_region == UiRegion.Summary)
        {
            DrawFrame(dc, area, ColorAccent);
        }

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
            lines.Add(AutoSyncText(task));
            lines.Add($"冲突：{task.PendingConflicts}  恢复：{task.PendingRecoveryItems}");
            lines.Add(task.LastCompleteScanAtUtc is { } scan
                ? $"上次扫描：{scan.ToLocalTime():yyyy-MM-dd HH:mm}"
                : "上次扫描：—");
        }
        else if (_page.Available)
        {
            lines.Add(string.Empty);
            lines.Add("选中一条任务查看详情");
        }

        // 底部提示固定占一行；正文必须给它让出空间，否则小窗口下最后一行会与提示重叠。
        var contentBottom = _page.Available
            ? area.Bottom - _layout.RowHeight - 8
            : area.Bottom;

        foreach (var line in lines)
        {
            if (y + _layout.RowHeight > contentBottom)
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
            var problem = _page.Problem ?? "连不上 Host。";
            var loading = problem.StartsWith("正在", StringComparison.Ordinal);
            var unitPx = UiCommandBar.UnitWidthPx * (Math.Max(96, _dpi) / 96.0);
            var maxUnits = Math.Max(8, (int)((area.Right - area.Left - 24) / Math.Max(1, unitPx)));
            var lineTop = area.Top + 8;

            foreach (var line in UiShortcuts.WrapByUnits(problem, maxUnits))
            {
                if (lineTop + rowHeight > area.Bottom - 4)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = area.Left + 12, Top = lineTop, Right = area.Right - 12, Bottom = lineTop + rowHeight },
                    line,
                    loading ? ColorMuted : ColorDanger,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE);

                lineTop += rowHeight;
            }

            return;
        }

        if (_page.Items.Count == 0)
        {
            DrawEmptyTaskList(dc, area, rowHeight);
            return;
        }

        // 表头占掉一行（窄到放不下两行时就不画表头）。
        var hasHeader = _layout.HasTaskListHeader;

        // ★ Compute 返回相对列表区的坐标；必须平移到客户区（加 area.Left），
        //   否则表格会画到左侧概要栏上，而点击命中仍按 DetailArea 算 —— 画和点两套坐标。
        var columns = UiTaskColumns.Compute(area.Right - area.Left, DpiToScalePercent(_dpi)).Shift(area.Left);
        var rowsTop = hasHeader ? area.Top + rowHeight : area.Top;

        if (hasHeader)
        {
            DrawTaskListHeader(dc, area, columns, rowHeight);
        }

        var visible = TaskFitRows();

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

            // 名称列已下线，不再给某一列单独减右边距。
            var right = spec.Right;

            // ★ 目录列的省略**已在 CellText 里做成中间截断**（开头留给服务器/盘符、
            //   末尾留给真正的目标目录）；这里统一用 DT_END_ELLIPSIS 只做「宽高估了一点」的兜底，
            //   真触发时砍的是我们自己拼的尾巴，视觉上仍然是中间截断。
            var ellipsis = DT_END_ELLIPSIS;

            var format = spec.RightAligned
                ? DT_RIGHT | DT_SINGLELINE | DT_VCENTER | ellipsis
                : DT_LEFT | DT_SINGLELINE | DT_VCENTER | ellipsis;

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
            "点顶部工具条的「新建」创建第一个任务",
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
                "单击字段行即可编辑 / 切换；A/B 端目录单击打开文件夹选择框",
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
        var visible = DetailFitRows();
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

            var pickDirectory = UiConfigView.IsSyncRootField(field.Key);
            var browseWidth = pickDirectory ? ScaleForDpi(58) : 0;
            var valueRight = area.Right - 10 - browseWidth;

            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 16 + labelWidth, Top = top, Right = valueRight, Bottom = top + rowHeight },
                marker + field.Value,
                index == _config.SelectedIndex ? ColorText : ColorMuted,
                index == _config.SelectedIndex ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            if (pickDirectory)
            {
                DrawTextBlock(
                    dc,
                    new Rect { Left = valueRight + 4, Top = top, Right = area.Right - 10, Bottom = top + rowHeight },
                    "浏览…",
                    ColorAccentText,
                    _fontUi,
                    DT_RIGHT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
            }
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

        var unitPx = UiCommandBar.UnitWidthPx * (Math.Max(96, _dpi) / 96.0);
        var maxUnits = Math.Max(8, (int)((area.Right - 10 - x) / Math.Max(1, unitPx)));

        foreach (var line in UiShortcuts.WrapByUnits(UiConfigView.FieldHint(field), maxUnits))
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

        var panel = LogPanel();

        // 顶部两个可点标签页（与 C 键同一个动作）。
        DrawLogTab(dc, panel.LogsTab, "日志文件", _logs.Mode == UiLogMode.Logs);
        DrawLogTab(dc, panel.CompletedTab, "完成项", _logs.Mode == UiLogMode.Completed);

        var x = panel.Content.Left + 4;
        var y = panel.Content.Top;

        if (_logs.Mode == UiLogMode.Logs)
        {
            if (_logs.LogFiles.Count == 0)
            {
                var hint = _logs.Problem is not null
                    ? "读取失败"
                    : _logs.Status?.StartsWith("这个任务还没有日志文件", StringComparison.Ordinal) == true
                        ? "没有日志文件"
                        : "正在读取…";

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = panel.Content.Top, Right = panel.Content.Right, Bottom = panel.Content.Top + panel.RowHeight },
                    hint,
                    ColorFaint,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            }

            for (var row = 0; row < panel.VisibleRows; row++)
            {
                var index = _logFileScrollTop + row;

                if (index >= _logs.LogFiles.Count)
                {
                    break;
                }

                var file = _logs.LogFiles[index];
                var top = panel.Content.Top + row * panel.RowHeight;
                var rect = new Rect { Left = panel.Content.Left, Top = top, Right = panel.Content.Right, Bottom = top + panel.RowHeight };

                if (index == _logs.LogFileIndex)
                {
                    DrawPanel(dc, rect, ColorAccentSoft);
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = top, Right = panel.Content.Right, Bottom = top + panel.RowHeight },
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
                if (y + panel.RowHeight > panel.Content.Bottom)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = panel.Content.Right, Bottom = y + panel.RowHeight },
                    line,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

                y += panel.RowHeight;
            }
        }
    }

    /// <summary>日志页顶部标签页（选中 = 强调色底 + 强调色边框 + 粗体）。</summary>
    private void DrawLogTab(IntPtr dc, UiRect tab, string label, bool active)
    {
        var rect = ToRect(tab);

        DrawPanel(dc, rect, active ? ColorAccentSoft : ColorBackground);
        DrawFrame(dc, rect, active ? ColorAccent : ColorBorderStrong);
        DrawTextBlock(
            dc,
            rect,
            label,
            active ? ColorAccentText : ColorMuted,
            active ? _fontBold : _fontUi,
            DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    private void DrawLogList(IntPtr dc)
    {
        var area = DetailArea();
        DrawPanel(dc, area, ColorBackground);

        var visible = DetailFitRows();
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

    private void DrawActionBar(IntPtr dc, string? message)
    {
        if (_layout.ActionBarHeight <= 0)
        {
            return;
        }

        var area = new Rect
        {
            Left = 0,
            Top = _layout.ActionBarTop,
            Right = _layout.ClientWidth,
            Bottom = _layout.ClientHeight,
        };

        DrawPanel(dc, area, ColorPanel);
        DrawPanel(dc, new Rect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Top + 1 }, ColorBorder);

        if (string.IsNullOrEmpty(message))
        {
            DrawTextBlock(
                dc,
                new Rect { Left = 12, Top = area.Top + 1, Right = area.Right - 12, Bottom = area.Bottom },
                "就绪",
                ColorMuted,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
            return;
        }

        var isProblem = message is not null
            && (_taskProblem == message
                || _config.Problem == message
                || _logs.Problem == message
                || (_screen == UiScreen.FilePair && (message == _filePreviewError || message == _fileNotice)));

        // 反馈分级：错误 = 红、成功 = 绿、普通提示 = 正文色。
        // 日志页的 Status 大多是提示（「没有日志文件」等），不能一律染成成功绿。
        var isSuccess = !isProblem
            && (message == _taskNotice || message == _config.Status);

        DrawTextBlock(
            dc,
            new Rect { Left = 12, Top = area.Top + 1, Right = area.Right - 12, Bottom = area.Bottom },
            message!,
            isProblem ? ColorDanger : isSuccess ? ColorSuccess : ColorText,
            isProblem ? _fontBold : _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>重算顶部工具条按钮落位（绘制与命中共用同一份结果）。</summary>
    private void RefreshCommandBar()
    {
        _commandBar = UiCommandBar.Place(
            UiCommandBar.For(_screen, CommandState()),
            _layout.CommandBarArea,
            _layout.RowHeight,
            _dpi);
    }

    /// <summary>按钮可用性依赖的当前状态。</summary>
    private UiCommandState CommandState() => _screen switch
    {
        UiScreen.TaskList => new UiCommandState(HasSelection: TryGetSelectedTask(out _)),
        UiScreen.ConfigDetail => new UiCommandState(
            HasTaskId: !string.IsNullOrEmpty(_config.TaskId),
            OnExcludeRule: _config.SelectedField?.Kind == UiConfigFieldKind.ExcludeRule),
        UiScreen.LogView => new UiCommandState(LogsShowCompleted: _logs.Mode == UiLogMode.Completed),
        UiScreen.FilePair => new UiCommandState(DrawerOpen: _drawerOpen, HideExcluded: _fileFilter.HideExcluded),
        _ => default,
    };

    /// <summary>画一个可点按钮。</summary>
    private void DrawCommandButton(IntPtr dc, UiCommandPlacement placement)
    {
        var rect = ToRect(placement.Rect);
        var command = placement.Command;
        // 只有动作栏**正在持有焦点**时才高亮那个按钮。
        // 「最近点过哪个」不等于「现在焦点在哪」—— 后者才是用户看到的「当前」。
        var focused = _commandFocused
            && UiCommandBar.IsCurrent(_screen, command, _lastCommandScreen, _lastCommand);

        var fill = !command.Enabled
            ? ColorPanel
            : focused || command.Primary ? ColorAccentSoft : ColorBackground;
        var border = !command.Enabled
            ? ColorBorder
            : focused || command.Primary ? ColorAccent : ColorBorderStrong;
        var text = !command.Enabled
            ? ColorFaint
            : command.Destructive ? ColorDanger : focused || command.Primary ? ColorAccentText : ColorText;

        DrawPanel(dc, rect, fill);
        DrawFrame(dc, rect, border);

        // 焦点环：最近一次操作的按钮再套一圈内框。
        // 不只靠底色 / 字色深淡 —— 不看颜色也能看出「现在是哪个操作」。
        if (focused && command.Enabled)
        {
            DrawFrame(
                dc,
                new Rect { Left = rect.Left + 2, Top = rect.Top + 2, Right = rect.Right - 2, Bottom = rect.Bottom - 2 },
                ColorAccent);
        }
        DrawTextBlock(
            dc,
            new Rect { Left = rect.Left + 4, Top = rect.Top, Right = rect.Right - 4, Bottom = rect.Bottom },
            command.Label,
            text,
            _fontUi,
            DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>
    /// 右侧「快捷键与操作说明」板块：上半是最近一次操作的说明，下半是本画面的快捷键目录。
    ///
    /// 面上不写快捷键说明，全部集中到这里 —— 点哪个按钮，上面就显示那个操作的说明。
    /// </summary>
    private void DrawHelpPanel(IntPtr dc)
    {
        if (_layout.HelpWidth <= 0)
        {
            return;
        }

        // ★ 右侧「快捷键与操作说明」板块已整体下线（用户：「这个 UI 都不需要这个右边侧栏，
        //   有了主页面帮助页面就足够了」）。是**所有画面**都不画，不只任务列表——
        //   配置页 / 日志 / 双列也曾占着这块地方。F1 帮助浮层仍是唯一入口。
        return;
    }

    /// <summary>
    /// 旧的右侧说明板块绘制主体（现已被 <see cref="DrawHelpPanel"/> 的早退屏蔽）。
    ///
    /// 保留代码而不是连根删掉，是因为里面有已经验证过的排版逻辑（分段标题、
    /// 快捷键列对齐、按宽度折行），将来要把它做成可召回的侧栏时不用重写。
    /// 编译器会因为不可达而报警告，所以用 <c>#pragma</c> 显式压掉——
    /// 这是**有意的**不可达，不是遗漏。
    /// </summary>
#pragma warning disable CS0162 // 不可达代码：见上面注释
    private void DrawHelpPanelBody(IntPtr dc)
    {
        var top = _screen == UiScreen.FilePair
            ? _pairLayout.ToolbarTop + _pairLayout.ToolbarHeight
            : _layout.DetailTop;
        var bottom = _layout.ActionBarTop;
        var left = _layout.HelpLeft;
        var right = left + _layout.HelpWidth;

        if (bottom <= top || right <= left)
        {
            return;
        }

        var area = new Rect { Left = left, Top = top, Right = right, Bottom = bottom };

        DrawPanel(dc, area, ColorPanel);

        // 左边框：说明板块是常驻区，没有边界会与列表糊在一起。
        DrawPanel(dc, new Rect { Left = area.Left, Top = area.Top, Right = area.Left + 1, Bottom = area.Bottom }, ColorBorder);

        var pad = 10;
        var x = area.Left + pad;
        var textRight = area.Right - pad;
        var y = area.Top + 8;
        var rowHeight = _layout.RowHeight;

        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = textRight, Bottom = y + rowHeight },
            "快捷键与操作说明",
            ColorText,
            _fontHeading,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight + 4;

        // ① 当前操作说明
        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = textRight, Bottom = y + rowHeight },
            "当前操作",
            ColorMuted,
            _fontCaption,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight;

        var unitPx = UiCommandBar.UnitWidthPx * (Math.Max(96, _dpi) / 96.0);
        var descriptionUnits = Math.Max(4, (int)((textRight - x) / Math.Max(1, unitPx)));

        if (_lastCommand is { } command)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = textRight, Bottom = y + rowHeight },
                command.Label,
                ColorAccentText,
                _fontBold,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            y += rowHeight;

            foreach (var line in UiShortcuts.WrapByUnits(command.Description, descriptionUnits))
            {
                if (y + rowHeight > area.Bottom - rowHeight)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = textRight, Bottom = y + rowHeight },
                    line,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE);

                y += rowHeight;
            }
        }
        else
        {
            foreach (var line in UiShortcuts.WrapByUnits("点击上方工具条的按钮，这里显示该操作的说明。", descriptionUnits))
            {
                if (y + rowHeight > area.Bottom - rowHeight)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x, Top = y, Right = textRight, Bottom = y + rowHeight },
                    line,
                    ColorFaint,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE);

                y += rowHeight;
            }
        }

        y += 4;
        DrawPanel(dc, new Rect { Left = x, Top = y, Right = textRight, Bottom = y + 1 }, ColorBorder);
        y += 6;

        // ② 本画面的快捷键目录
        DrawTextBlock(
            dc,
            new Rect { Left = x, Top = y, Right = textRight, Bottom = y + rowHeight },
            $"快捷键 · {UiShortcuts.ScreenName(_screen)}",
            ColorMuted,
            _fontCaption,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight;

        var shortcuts = UiShortcuts.For(_screen);
        var maxKeyUnits = shortcuts.Count == 0 ? 4 : shortcuts.Max(s => UiShortcuts.EstimateUnits(s.Key));
        var keyWidth = Math.Min(
            Math.Max(56, (int)Math.Round(maxKeyUnits * Math.Max(1, unitPx)) + 6),
            Math.Max(32, textRight - x - 56));
        var shortcutDescriptionUnits = Math.Max(4, (int)((textRight - (x + keyWidth)) / Math.Max(1, unitPx)));

        foreach (var shortcut in shortcuts)
        {
            if (y + rowHeight > area.Bottom - 4)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = x, Top = y, Right = x + keyWidth, Bottom = y + rowHeight },
                shortcut.Key,
                ColorAccentText,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            var first = true;

            foreach (var line in UiShortcuts.WrapByUnits(shortcut.Description, shortcutDescriptionUnits))
            {
                if (y + rowHeight > area.Bottom - 4)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = x + keyWidth, Top = y, Right = textRight, Bottom = y + rowHeight },
                    line,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE);

                first = false;
                y += rowHeight;
            }

            if (first)
            {
                y += rowHeight;
            }
        }
    }
#pragma warning restore CS0162

    /// <summary>
    /// 统一的动作入口：键盘、底栏按钮、浮层按钮全部走这里。
    ///
    /// 先记下「当前操作」（右侧板块据此显示说明），再交给对应画面的既有处理器
    /// —— 不新开第二条逻辑，确认层 / Host 校验 / 副作用全部照旧。
    /// </summary>
    private void Dispatch(int virtualKey, UiAction action)
    {
        if (action == UiAction.None)
        {
            return;
        }

        RecordCommand(action);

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
                // 筛选输入态下点按钮：先把输入态收了，否则输入态会吃掉按钮动作。
                if (virtualKey == 0 && _fileSearchActive)
                {
                    _fileSearchActive = false;
                    _fileSearchBuffer = _fileFilter.PathContains;
                }

                HandleFilePairKey(virtualKey, action);
                break;
        }
    }

    /// <summary>记下最近一次操作（供右侧说明板块展示）。</summary>
    private void RecordCommand(UiAction action)
    {
        var command = UiCommandBar.Find(_screen, CommandState(), action);

        if (command is not null)
        {
            _lastCommand = command;
            _lastCommandScreen = _screen;
        }
    }

    private static Rect ToRect(UiRect rect) => new()
    {
        Left = rect.Left,
        Top = rect.Top,
        Right = rect.Right,
        Bottom = rect.Bottom,
    };

    private static UiRect ToUiRect(Rect rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    private void DrawInputOverlay(IntPtr dc)
    {
        var areaRect = UiOverlays.InputArea(_layout.ClientWidth, _layout.ClientHeight);
        var area = ToRect(areaRect);
        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        DrawTextBlock(
            dc,
            new Rect { Left = area.Left + 12, Top = area.Top + 8, Right = area.Right - 12, Bottom = area.Top + 8 + _layout.RowHeight },
            $"编辑：{_inputLabel}",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        var (ok, cancel) = UiOverlays.InputButtons(areaRect, _dpi);

        // 输入框占标题与按钮行之间，按钮不拓在输入框上。
        var inputRect = new Rect
        {
            Left = area.Left + 12,
            Top = area.Top + 14 + _layout.RowHeight,
            Right = area.Right - 12,
            Bottom = Math.Max(area.Top + 20 + _layout.RowHeight, ok.Top - 8),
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

        DrawOverlayButton(dc, ok, "确定", primary: true);
        DrawOverlayButton(dc, cancel, "取消");
    }

    private void DrawConfirmOverlay(IntPtr dc)
    {
        var areaRect = UiOverlays.ConfirmArea(_layout.ClientWidth, _layout.ClientHeight);
        var area = ToRect(areaRect);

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

        var scale = Math.Max(96, _dpi) / 96.0;
        var maxUnits = Math.Max(8, (int)((area.Right - area.Left - 28) / Math.Max(1, UiCommandBar.UnitWidthPx * scale)));

        foreach (var part in UiShortcuts.WrapByUnits(_confirm.Text, maxUnits))
        {
            lines.Add(part);
        }

        var (ok, cancel) = UiOverlays.ConfirmButtons(areaRect, _dpi);
        var limitBottom = ok.Top - 4;
        var y = area.Top + 10;

        for (var i = 0; i < lines.Count; i++)
        {
            if (y + _layout.RowHeight > limitBottom)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = area.Left + 14, Top = y, Right = area.Right - 14, Bottom = y + _layout.RowHeight },
                lines[i],
                i == 0 ? ColorText : ColorMuted,
                i == 0 ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE);

            y += _layout.RowHeight;
        }

        DrawOverlayButton(dc, ok, "确认", danger: true);
        DrawOverlayButton(dc, cancel, "取消", primary: true);
    }

    /// <summary>新建任务对话框：只收 A / B 两个目录，任务名自动生成。</summary>
    private void DrawNewTaskOverlay(IntPtr dc)
    {
        var geometry = UiNewTaskLayout.Compute(
            _layout.ClientWidth,
            _layout.ClientHeight,
            _layout.RowHeight,
            _dpi);

        var area = ToRect(geometry.Area);

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        DrawTextBlock(
            dc,
            ToRect(geometry.Header),
            "新建任务",
            ColorText,
            _fontHeading,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        DrawNewTaskPathRow(dc, geometry.RowA, geometry.BrowseA, "A 端目录", _newTask.RootA, _newTask.SelectedRow == UiNewTaskRow.RootA);
        DrawNewTaskPathRow(dc, geometry.RowB, geometry.BrowseB, "B 端目录", _newTask.RootB, _newTask.SelectedRow == UiNewTaskRow.RootB);
        DrawNewTaskNameRow(dc, geometry.RowName, _newTask.Name);
        DrawNewTaskMessage(dc, geometry);

        DrawOverlayButton(dc, geometry.Primary, "创建", primary: true);

        if (_newTask.SelectedRow == UiNewTaskRow.Create)
        {
            var focus = ToRect(geometry.Primary);

            DrawFrame(
                dc,
                new Rect { Left = focus.Left + 2, Top = focus.Top + 2, Right = focus.Right - 2, Bottom = focus.Bottom - 2 },
                ColorAccent);
        }

        DrawOverlayButton(dc, geometry.Secondary, "取消");
    }

    private void DrawNewTaskPathRow(IntPtr dc, UiRect row, UiRect browse, string label, string value, bool selected)
    {
        var r = ToRect(row);

        if (r.Bottom <= r.Top || r.Right <= r.Left)
        {
            return;
        }

        var labelWidth = Math.Min(ScaleForDpi(92), Math.Max(40, r.Right - r.Left) / 4);

        DrawTextBlock(
            dc,
            new Rect { Left = r.Left + 2, Top = r.Top, Right = r.Left + labelWidth, Bottom = r.Bottom },
            label,
            selected ? ColorText : ColorMuted,
            selected ? _fontBold : _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        var browseRect = ToRect(browse);
        var valueRect = new Rect
        {
            Left = r.Left + labelWidth + 4,
            Top = r.Top + 2,
            Right = Math.Max(r.Left + labelWidth + 5, browseRect.Left - 6),
            Bottom = r.Bottom - 2,
        };

        DrawPanel(dc, valueRect, ColorSunken);
        DrawFrame(dc, valueRect, selected ? ColorAccent : ColorSelection);

        var hasValue = value.Length > 0;

        DrawTextBlock(
            dc,
            new Rect { Left = valueRect.Left + 8, Top = valueRect.Top, Right = valueRect.Right - 8, Bottom = valueRect.Bottom },
            hasValue ? value : "（点击选择文件夹…）",
            hasValue ? ColorText : ColorFaint,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS | DT_NOPREFIX);

        if (browseRect.Bottom > browseRect.Top && browseRect.Right > browseRect.Left)
        {
            DrawPanel(dc, browseRect, ColorBackground);
            DrawFrame(dc, browseRect, ColorBorderStrong);
            DrawTextBlock(
                dc,
                new Rect { Left = browseRect.Left + 2, Top = browseRect.Top, Right = browseRect.Right - 2, Bottom = browseRect.Bottom },
                "浏览…",
                ColorAccentText,
                _fontUi,
                DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
        }
    }

    private void DrawNewTaskNameRow(IntPtr dc, UiRect row, string name)
    {
        var r = ToRect(row);

        if (r.Bottom <= r.Top || r.Right <= r.Left)
        {
            return;
        }

        var labelWidth = Math.Min(ScaleForDpi(92), Math.Max(40, r.Right - r.Left) / 4);

        DrawTextBlock(
            dc,
            new Rect { Left = r.Left + 2, Top = r.Top, Right = r.Left + labelWidth, Bottom = r.Bottom },
            "任务名称",
            ColorMuted,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        var valueRect = new Rect
        {
            Left = r.Left + labelWidth + 4,
            Top = r.Top + 2,
            Right = r.Right,
            Bottom = r.Bottom - 2,
        };

        DrawPanel(dc, valueRect, ColorPanel);
        DrawFrame(dc, valueRect, ColorBorder);
        DrawTextBlock(
            dc,
            new Rect { Left = valueRect.Left + 8, Top = valueRect.Top, Right = valueRect.Right - 8, Bottom = valueRect.Bottom },
            name.Length > 0 ? name : "（选择目录后自动生成）",
            name.Length > 0 ? ColorText : ColorFaint,
            _fontUi,
            DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    private void DrawNewTaskMessage(IntPtr dc, UiNewTaskGeometry geometry)
    {
        var messageRect = ToRect(geometry.Message);

        if (messageRect.Bottom <= messageRect.Top || messageRect.Right <= messageRect.Left)
        {
            return;
        }

        var isProblem = !string.IsNullOrEmpty(_newTask.Problem);
        var text = _newTask.Problem ?? _newTask.Status ?? string.Empty;
        var unitPx = UiCommandBar.UnitWidthPx * (Math.Max(96, _dpi) / 96.0);
        var maxUnits = Math.Max(8, (int)((messageRect.Right - messageRect.Left) / Math.Max(1, unitPx)));
        var y = messageRect.Top;

        foreach (var line in UiShortcuts.WrapByUnits(text, maxUnits))
        {
            if (y + _layout.RowHeight > messageRect.Bottom)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = messageRect.Left, Top = y, Right = messageRect.Right, Bottom = y + _layout.RowHeight },
                line,
                isProblem ? ColorDanger : ColorMuted,
                isProblem ? _fontBold : _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            y += _layout.RowHeight;
        }

        const string hint = "↑↓ 选择 · Enter 浏览目录 / 在「创建」上确认 · Esc 取消";

        if (y + _layout.RowHeight <= messageRect.Bottom)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = messageRect.Left, Top = y, Right = messageRect.Right, Bottom = y + _layout.RowHeight },
                hint,
                ColorFaint,
                _fontCaption,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        }
    }

    /// <summary>
    /// 帮助浮层：与右侧「快捷键与操作说明」板块**同一份内容源**（<see cref="UiShortcuts"/>、
    /// 同一个换行）—— 上方是最近一次操作的说明，下面左列是本画面快捷键、右列是浮层 / 通用快捷键。
    /// 靠近底部「关闭」按钮时停止画行（小窗口不溢出、不遮按钮）。
    /// </summary>
    private void DrawHelpOverlay(IntPtr dc)
    {
        var areaRect = UiOverlays.HelpArea(_layout.ClientWidth, _layout.ClientHeight);
        var area = ToRect(areaRect);

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        var close = UiOverlays.HelpCloseButton(areaRect, _dpi);
        var rowHeight = _layout.RowHeight;
        var left = area.Left + 14;
        var right = area.Right - 14;
        var limit = close.Top - 4;
        var y = area.Top + 10;

        DrawTextBlock(
            dc,
            new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
            $"帮助 · {UiShortcuts.ScreenName(_screen)}",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight + 2;

        // ① 当前操作（与右侧板块同一段说明）。
        if (y + rowHeight <= limit)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
                "当前操作",
                ColorMuted,
                _fontCaption,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            y += rowHeight;
        }

        var overlayUnitPx = UiCommandBar.UnitWidthPx * (Math.Max(96, _dpi) / 96.0);
        var overlayDescriptionUnits = Math.Max(8, (int)((right - left) / Math.Max(1, overlayUnitPx)));

        if (_lastCommand is { } command && y + rowHeight <= limit)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
                command.Label,
                ColorAccentText,
                _fontBold,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            y += rowHeight;

            foreach (var line in UiShortcuts.WrapByUnits(command.Description, overlayDescriptionUnits))
            {
                if (y + rowHeight > limit)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
                    line,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE);
                y += rowHeight;
            }
        }
        else if (y + rowHeight <= limit)
        {
            DrawTextBlock(
                dc,
                new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
                "点击上方按钮或按任意快捷键后，这里显示该操作的说明。",
                ColorFaint,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
            y += rowHeight;
        }

        y += 2;
        DrawPanel(dc, new Rect { Left = left, Top = y, Right = right, Bottom = y + 1 }, ColorBorder);
        y += 8;

        // ② 两列快捷键：左 = 本画面，右 = 浮层 / 输入。
        const int columnGap = 20;
        var columnWidth = Math.Max(1, ((right - left) - columnGap) / 2);
        var rightLeft = left + columnWidth + columnGap;

        DrawShortcutColumn(dc, left, columnWidth, y, limit, rowHeight, "本画面快捷键", UiShortcuts.For(_screen));
        DrawShortcutColumn(dc, rightLeft, columnWidth, y, limit, rowHeight, "浮层与通用", UiShortcuts.Overlay);

        DrawOverlayButton(dc, close, "关闭", primary: true);
    }

    /// <summary>画一列快捷键（标题 + 「键名 | 说明」行），到 <paramref name="limit"/> 就停。</summary>
    private void DrawShortcutColumn(
        IntPtr dc,
        int left,
        int width,
        int top,
        int limit,
        int rowHeight,
        string title,
        IReadOnlyList<UiShortcut> shortcuts)
    {
        var right = left + width;
        var y = top;

        if (y + rowHeight > limit)
        {
            return;
        }

        DrawTextBlock(
            dc,
            new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
            title,
            ColorMuted,
            _fontCaption,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight;

        var unitPx = UiCommandBar.UnitWidthPx * (Math.Max(96, _dpi) / 96.0);
        var maxKeyUnits = shortcuts.Count == 0 ? 4 : shortcuts.Max(s => UiShortcuts.EstimateUnits(s.Key));
        var keyWidth = Math.Min(
            Math.Max(56, (int)Math.Round(maxKeyUnits * Math.Max(1, unitPx)) + 6),
            Math.Max(32, width - 56));
        var descriptionUnits = Math.Max(4, (int)((width - keyWidth) / Math.Max(1, unitPx)));

        foreach (var shortcut in shortcuts)
        {
            if (y + rowHeight > limit)
            {
                break;
            }

            DrawTextBlock(
                dc,
                new Rect { Left = left, Top = y, Right = left + keyWidth, Bottom = y + rowHeight },
                shortcut.Key,
                ColorAccentText,
                _fontUi,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            foreach (var line in UiShortcuts.WrapByUnits(shortcut.Description, descriptionUnits))
            {
                if (y + rowHeight > limit)
                {
                    break;
                }

                DrawTextBlock(
                    dc,
                    new Rect { Left = left + keyWidth, Top = y, Right = right, Bottom = y + rowHeight },
                    line,
                    ColorMuted,
                    _fontUi,
                    DT_LEFT | DT_SINGLELINE);

                y += rowHeight;
            }
        }
    }

    /// <summary>画浮层上的按钮（颜色语义与底栏按钮一致）。</summary>
    private void DrawOverlayButton(IntPtr dc, UiRect rect, string label, bool primary = false, bool danger = false)
    {
        var r = ToRect(rect);

        DrawPanel(dc, r, primary ? ColorAccentSoft : ColorBackground);
        DrawFrame(dc, r, primary ? ColorAccent : ColorBorderStrong);
        DrawTextBlock(
            dc,
            new Rect { Left = r.Left + 4, Top = r.Top, Right = r.Right - 4, Bottom = r.Bottom },
            label,
            danger ? ColorDanger : primary ? ColorAccentText : ColorText,
            _fontUi,
            DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    }

    /// <summary>读取剪贴板里的单行文本（只给输入框 Ctrl+V 用；失败返回 null）。</summary>
    private string? TryReadClipboardText()
    {
        const uint UnicodeText = 13;

        if (!IsClipboardFormatAvailable(UnicodeText) || !OpenClipboard(_windowHandle))
        {
            return null;
        }

        try
        {
            var handle = GetClipboardData(UnicodeText);

            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var pointer = GlobalLock(handle);

            if (pointer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var bytes = (long)GlobalSize(handle);

                if (bytes <= 0)
                {
                    return null;
                }

                var chars = (int)Math.Min(bytes / 2, 1_000_000);
                var text = Marshal.PtrToStringUni(pointer, chars);

                if (text is null)
                {
                    return null;
                }

                var nul = text.IndexOf('\0');
                return nul >= 0 ? text[..nul] : text;
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>文件双列滚动：只滚当前页视图，不改变选中行。</summary>
    private void ScrollFileRows(int value, bool absolute)
    {
        var rows = VisibleFileRows().Count;
        var visible = Math.Max(1, _pairLayout.VisibleRows);
        var max = Math.Max(0, rows - visible);

        _fileScrollTop = absolute
            ? Math.Clamp(value, 0, max)
            : Math.Clamp(_fileScrollTop + value, 0, max);
    }

    // ------------------------------------------------------------------ 布局辅助

    private Rect SummaryArea() => new()
    {
        Left = _layout.SummaryLeft,
        Top = _layout.SummaryTop,
        Right = _layout.SummaryLeft + _layout.SummaryWidth,
        Bottom = _layout.SummaryTop + _layout.SummaryHeight,
    };

    /// <summary>
    /// 明细列表实际能完整画下的行数（扇掉顶部 26px 标题条）。
    ///
    /// ★ 绘制、翻页、滚动到位、点击命中都用它 —— 否则绘制从 <c>DetailTop + 26</c> 开始，
    /// 而滚动 / 点击用 <c>DetailHeight / RowHeight</c> 算，末行会被画到信息区下面、点行会错位一条。
    /// </summary>
    private int DetailFitRows()
    {
        var area = DetailArea();

        return Math.Max(1, Math.Max(0, area.Bottom - area.Top) / Math.Max(1, _layout.RowHeight));
    }

    /// <summary>任务列表的数据行数（再扣掉表头一行）。</summary>
    private int TaskFitRows() => _layout.HasTaskListHeader
        ? Math.Max(1, DetailFitRows() - 1)
        : DetailFitRows();

    private Rect DetailArea() => new()
    {
        Left = _layout.DetailLeft,
        Top = _layout.DetailTop,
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

    /// <summary>
    /// 方向/状态的人话走 <see cref="UiTaskColumns"/> 的**单一实现**。
    ///
    /// 之前这里和列表行各有一份，且宽度不一致（详情区「A → B」带空格、列表行「A → B」），
    /// 现在只有一份 —— 否则改措辞时总会漏一处。
    /// </summary>
    private static string DirectionText(SyncDirection direction) => UiTaskColumns.DirectionText(direction);

    private static string StateText(TaskRunState state) => UiTaskColumns.StateText(state);

    /// <summary>
    /// 任务详情里的「自动同步」一行。
    ///
    /// ★ 把「配置说开」与「状态说在跑」分开说：
    /// 「已开但没在跑」比「关了」更需要解释（可能因上限未启用 / 连续失败已停）。
    /// </summary>
    /// <param name="task">任务摘要。</param>
    /// <returns>一行人话。</returns>
    private static string AutoSyncText(TaskSummary task)
    {
        if (!task.AutoSyncEnabled)
        {
            return "自动同步：关";
        }

        // 等待端点恢复：必须说清**哪一侧** + **为什么**。
        //
        // 只说「等待端点恢复」等于没说 —— 用户问的是「我的 NAS 断了还是本地盘掉了」。
        // 而在这一行之前，连「是哪一侧」都没人记得住（引擎内部有，出了引擎就丢）。
        if (task.AutoSyncWaitingSinceUtc is { } waiting)
        {
            var side = string.IsNullOrEmpty(task.AutoSyncWaitingSide)
                ? "端点"
                : $"{(string.Equals(task.AutoSyncWaitingSide, "b", StringComparison.OrdinalIgnoreCase) ? "B" : "A")} 端";

            var reason = string.IsNullOrWhiteSpace(task.AutoSyncWaitingError)
                ? string.Empty
                : $"｜{task.AutoSyncWaitingError}";

            return $"自动同步：开（等待{side}恢复，已等 {FormatWaited(waiting)}{reason}）";
        }

        // ★ 这里不要写 Markdown 星号：详情区走的是纯 Win32 GDI 绘制，
        // 不解析 Markdown，`**已停**` 会原样把星号画到界面上。
        return task.AutoSyncState switch
        {
            "running" => "自动同步：开（正在运行）",
            "stopped" => $"自动同步：开但已停 —— {task.AutoSyncReason ?? "原因未知"}",
            "over-limit" => $"自动同步：开但未启用 —— {task.AutoSyncReason ?? "超出循环数量上限"}",
            _ => "自动同步：开",
        };
    }

    /// <summary>把「已等多久」说成人话（分钟 / 小时 / 天）。</summary>
    /// <param name="since">端点不可达的开始时间。</param>
    /// <returns>例如「12 分钟」「2 小时」。</returns>
    private static string FormatWaited(DateTimeOffset since)
    {
        var elapsed = DateTimeOffset.UtcNow - since;

        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed.TotalMinutes < 1)
        {
            return "不到 1 分钟";
        }

        if (elapsed.TotalHours < 1)
        {
            return $"{elapsed.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} 分钟";
        }

        if (elapsed.TotalDays < 1)
        {
            return $"{elapsed.TotalHours.ToString("0", CultureInfo.InvariantCulture)} 小时";
        }

        return $"{elapsed.TotalDays.ToString("0", CultureInfo.InvariantCulture)} 天";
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

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "IsIconic", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    /// <summary>装一个窗口定时器（<c>WM_TIMER</c> 会带着 id 回到窗口过程）。</summary>
    /// <param name="hwnd">窗口。</param>
    /// <param name="id">定时器 id（非 0）。</param>
    /// <param name="interval">间隔（毫秒）。</param>
    /// <returns>新 id；失败返回 0。</returns>
    [DllImport("user32.dll", EntryPoint = "SetTimer", ExactSpelling = true)]
    private static extern nuint SetTimer(IntPtr hwnd, nuint id, uint interval, IntPtr callback);

    /// <summary>拆掉一个窗口定时器。</summary>
    /// <param name="hwnd">窗口。</param>
    /// <param name="id">定时器 id。</param>
    /// <returns>成功则 true。</returns>
    [DllImport("user32.dll", EntryPoint = "KillTimer", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hwnd, nuint id);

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

    [DllImport("user32.dll", EntryPoint = "SetCursor", ExactSpelling = true)]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", EntryPoint = "ScreenToClient", ExactSpelling = true, SetLastError = true)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref Point point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW", ExactSpelling = true)]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "ShowScrollBar", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowScrollBar(IntPtr hwnd, int bar, [MarshalAs(UnmanagedType.Bool)] bool show);

    // 文本输入框 Ctrl+V 粘贴（CF_UNICODETEXT = 13）。
    [DllImport("user32.dll", EntryPoint = "IsClipboardFormatAvailable", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", EntryPoint = "OpenClipboard", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr newOwner);

    [DllImport("user32.dll", EntryPoint = "CloseClipboard", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", EntryPoint = "GetClipboardData", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("kernel32.dll", EntryPoint = "GlobalLock", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "GlobalUnlock", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "GlobalSize", ExactSpelling = true, SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr handle);
}
