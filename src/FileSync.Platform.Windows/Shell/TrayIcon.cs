using System.Runtime.InteropServices;

namespace FileSync.Platform.Windows.Shell;

/// <summary>托盘右键菜单里的一项。</summary>
/// <param name="Id">命令标识：回传给 <see cref="TrayIcon"/> 的回调。</param>
/// <param name="Text">菜单文字。</param>
/// <param name="IsSeparator">是否是分隔线（分隔线没有 Id 语义）。</param>
/// <param name="IsDefault">是否是「默认动作」（左键单击托盘图标时触发它）。</param>
public sealed record TrayMenuItem(string Id, string Text, bool IsSeparator = false, bool IsDefault = false);

/// <summary>托盘图标的创建参数。</summary>
public sealed class TrayIconOptions
{
    /// <summary>悬停提示（最多 127 个字符，超出会被截断）。</summary>
    public string ToolTip { get; init; } = "FileSync";

    /// <summary>
    /// 承载托盘消息的隐藏窗口标题。
    ///
    /// ★ 这行字是**给人看的**：后台服务进程没有可见界面，
    /// 任务管理器 / 进程工具里能看到的唯一线索就是它（以及 exe 名）。
    /// </summary>
    public string WindowTitle { get; init; } = "FileSync 后台同步服务";

    /// <summary>右键菜单项。</summary>
    public IReadOnlyList<TrayMenuItem> Menu { get; init; } = [];
}

/// <summary>
/// 系统托盘图标（<c>Shell_NotifyIconW</c>）。
///
/// ### 它解决什么
///
/// 用户要的是「能方便地停掉后台进程」（待办清单 #2）。原来只能开任务管理器找
/// <c>FileSync.Host</c> 再结束任务 —— 而那一下是**强杀**，不是干净收尾。
/// 托盘菜单里的「退出 FileSync 后台服务」走的是已有的 IPC <c>Shutdown</c> 语义：
/// 服务自己收尾（关管道、落盘状态）再退出。
///
/// ### 为什么单独开一条线程
///
/// 托盘图标需要一条**消息循环**（<c>GetMessage</c> / <c>DispatchMessage</c>）。
/// 后台服务的主线程在跑异步管道接受循环，不能被占住；
/// 消息循环又必须待在**创建窗口的那条线程**上（Win32 的规矩）。
/// 所以：一条专用 STA 线程建窗口 + 跑循环，主线程只负责「起它 / 停它」。
///
/// ### 健壮性
///
/// <list type="bullet">
/// <item>Explorer 重启后托盘图标会消失：监听 <c>TaskbarCreated</c> 消息并**重新添加**。</item>
/// <item>取不到图标资源（开发态 <c>dotnet run</c>、精简发布）时退回系统默认图标，
/// 托盘**照样出现** —— 托盘比图标好看重要。</item>
/// <item>添加失败（无桌面会话 / 非交互式会话）时 <see cref="Start"/> 返回 false，
/// 调用方据此走「没有托盘也能用」的降级路径，而不是让服务起不来。</item>
/// </list>
/// </summary>
public sealed class TrayIcon : IDisposable
{
    /// <summary>托盘回调消息（<c>WM_APP + 1</c>）。</summary>
    private const uint TrayCallbackMessage = ShellNative.WmApp + 1;

    /// <summary>Explorer 重启后广播的窗口消息名（系统约定名，不要改）。</summary>
    private const string TaskbarCreatedMessageName = "TaskbarCreated";

    /// <summary>菜单项的命令 id 起点（避开 0 与常见的保留值）。</summary>
    private const int MenuIdBase = 1000;

    /// <summary>窗口过程委托：必须**静态**保存，否则会被 GC 回收，窗口消息就没人处理了。</summary>
    private static readonly WindowProcDelegate WindowProcedure = OnWindowMessage;

    /// <summary>
    /// 当前进程里的托盘实例。
    ///
    /// 窗口过程是**静态**的（Win32 只认函数指针），只能靠它找回对象。
    /// 一个进程只允许一个托盘 —— 单实例 Host 已经保证了这一点。
    /// </summary>
    private static TrayIcon? _current;

    /// <summary><c>TaskbarCreated</c> 的消息号（注册后全系统一致）。</summary>
    private static uint _taskbarCreatedMessage;

    private readonly TrayIconOptions _options;
    private readonly Action<string>? _onCommand;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _gate = new();

    private Thread? _thread;
    private IntPtr _window;
    private IntPtr _icon;
    private volatile bool _disposed;

    /// <summary>创建托盘图标（此时还不会真的出现在托盘里）。</summary>
    /// <param name="options">图标参数。</param>
    /// <param name="onCommand">用户点了某个菜单项时的回调（参数是 <see cref="TrayMenuItem.Id"/>）。</param>
    public TrayIcon(TrayIconOptions options, Action<string>? onCommand = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _onCommand = onCommand;
    }

    /// <summary>
    /// 启动托盘（建窗口 + 加图标 + 起消息循环）。
    /// </summary>
    /// <returns>true = 托盘已就绪；false = 环境不支持（非交互式会话 / 桌面不可用）。</returns>
    public bool Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
            {
                return _ready.IsSet;
            }

            _thread = new Thread(ThreadBody)
            {
                IsBackground = true,
                Name = "FileSync.TrayIcon",
            };

            // 线程一启动就可能失败（没有桌面会话）；失败也要把「已就绪」这个信号打出来，
            // 否则 Start() 会永远等下去。
            _thread.Start();
        }

        // 最多等 5 秒：线程要么把托盘建好，要么明确失败。
        _ready.Wait(TimeSpan.FromSeconds(5));

        return _ready.IsSet && _window != IntPtr.Zero;
    }

    /// <summary>
    /// 弹一个托盘气泡通知。
    ///
    /// 不发系统弹窗（那个会抢焦点、阻断操作）；只往托盘图标上挂一条气泡。
    /// </summary>
    /// <param name="title">标题（超过 63 字截断）。</param>
    /// <param name="text">正文（超过 255 字截断）。</param>
    /// <returns>true = 系统接收了请求（不代表用户看见了）。</returns>
    public bool ShowBalloon(string title, string text)
    {
        if (_disposed)
        {
            return false;
        }

        var window = _window;

        if (window == IntPtr.Zero)
        {
            return false;
        }

        var data = new ShellNative.NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<ShellNative.NotifyIconData>(),
            Window = window,
            Id = 1,
            Flags = ShellNative.NifInfo,
            InfoTitle = title.Length > 63 ? title[..63] : title,
            Info = text.Length > 255 ? text[..255] : text,
            InfoFlags = ShellNative.NiifInfo,
        };

        return ShellNative.ShellNotifyIcon(ShellNative.NimModify, ref data);
    }

    /// <summary>移除图标并结束消息循环。</summary>
    public void Dispose()
    {
        Thread? thread;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            thread = _thread;
            _thread = null;
        }

        if (thread is not null && thread.IsAlive)
        {
            // WM_QUIT 只能投递给**线程的消息队列**，不能投给窗口（那样只是关窗口，
            // 消息循环还会继续转）。PostThreadMessage 走的是 thread id。
            ShellNative.PostThreadMessage((uint)thread.ManagedThreadId, ShellNative.WmQuit, IntPtr.Zero, IntPtr.Zero);
            thread.Join(TimeSpan.FromSeconds(3));
        }

        lock (_gate)
        {
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        }
    }

    /// <summary>托盘线程主体：建窗口 → 加图标 → 跑消息循环。</summary>
    private void ThreadBody()
    {
        try
        {
            if (!TryCreateHostWindow())
            {
                _ready.Set();
                return;
            }

            _taskbarCreatedMessage = ShellNative.RegisterWindowMessage(TaskbarCreatedMessageName);

            if (!TryAddIcon())
            {
                _ready.Set();
                Cleanup();
                return;
            }

            lock (_gate)
            {
                _current = this;
            }

            _ready.Set();

            var message = default(ShellNative.NativeMessage);
            while (ShellNative.GetMessage(ref message, IntPtr.Zero, 0, 0) > 0)
            {
                // ★ TranslateMessage 没有 A/W 双版本，只能用无后缀名（见 ShellNative 的说明）。
                ShellNative.TranslateMessage(ref message);
                ShellNative.DispatchMessage(ref message);
            }
        }
        catch (Exception)
        {
            // 托盘是**锦上添花**：起不来也不能让后台服务起不来。
            // 失败时只把「已就绪」信号打出来（表示没有托盘），服务照常跑。
            _ready.Set();
        }
        finally
        {
            // ★ 收尾也必须包在 try 里：Cleanup 里任何异常都不能让线程带着未处理异常退出
            //   （未处理异常会**直接杀掉整个进程** —— 后台服务就这么没了，WORKLOG §93 实测踩过）。
            try
            {
                Cleanup();
            }
            catch (Exception)
            {
                // 收尾失败就算了：图标残留最多到下次登录。
            }
        }
    }

    /// <summary>建窗口（隐藏的消息窗口）。</summary>
    private bool TryCreateHostWindow()
    {
        var instance = ShellNative.GetModuleHandle(null);

        var windowClass = new ShellNative.WindowClassEx
        {
            Size = (uint)Marshal.SizeOf<ShellNative.WindowClassEx>(),
            WindowProc = Marshal.GetFunctionPointerForDelegate(WindowProcedure),
            Instance = instance,
            ClassName = "FileSync.TrayHost",
        };

        var registered = ShellNative.RegisterClassEx(ref windowClass);
        if (registered == 0)
        {
            // 1410 = ERROR_CLASS_ALREADY_EXISTS：同一进程里已经注册过（再起一个托盘），
            // 复用即可，不是错误。
            var error = Marshal.GetLastWin32Error();
            if (error != 1410)
            {
                return false;
            }
        }

        // 不加 WS_VISIBLE：这只是一个消息窗口，不该在桌面/taskbar 上露脸。
        _window = ShellNative.CreateWindowEx(
            ShellNative.WsExToolWindow,
            "FileSync.TrayHost",
            _options.WindowTitle,
            ShellNative.WsPopup,
            0,
            0,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        return _window != IntPtr.Zero;
    }

    /// <summary>把图标加进托盘。</summary>
    private bool TryAddIcon()
    {
        _icon = LoadTrayIcon();

        var data = new ShellNative.NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<ShellNative.NotifyIconData>(),
            Window = _window,
            Id = 1,
            Flags = ShellNative.NifMessage | ShellNative.NifIcon | ShellNative.NifTip,
            CallbackMessage = TrayCallbackMessage,
            Icon = _icon,
            Tip = _options.ToolTip.Length > 127 ? _options.ToolTip[..127] : _options.ToolTip,
        };

        return ShellNative.ShellNotifyIcon(ShellNative.NimAdd, ref data);
    }

    /// <summary>
    /// 取图标句柄：先从**当前 exe** 里抽（发布出来的 exe 带应用图标），
    /// 抽不到就退回系统默认图标。
    /// </summary>
    private static IntPtr LoadTrayIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && ShellNative.ExtractIconEx(path, 0, out var large, out var small, 1) > 0)
            {
                if (large != IntPtr.Zero)
                {
                    if (small != IntPtr.Zero)
                    {
                        ShellNative.DestroyIcon(small);
                    }

                    return large;
                }

                if (small != IntPtr.Zero)
                {
                    return small;
                }
            }
        }
        catch (Exception)
        {
            // 取不到就用系统图标（下面）。
        }

        // ★ MAKEINTRESOURCE：资源 id 直接放指针位（不是字符串 "32512"）——
        // 传字符串就当资源名查、查不到返回 NULL，托盘就变成空白一枚（WORKLOG §99）。
        return ShellNative.LoadIcon(IntPtr.Zero, new IntPtr(ShellNative.IdiApplication));
    }

    /// <summary>窗口过程：只处理托盘相关消息，其余交给系统。</summary>
    private static IntPtr OnWindowMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == TrayCallbackMessage)
        {
            // 版本 1 语义：lParam 是鼠标事件，wParam 是图标 id。
            var mouseEvent = (uint)lParam.ToInt64();

            if (mouseEvent is ShellNative.WmRButtonUp or ShellNative.WmContextMenu)
            {
                _current?.ShowContextMenu(window);
                return IntPtr.Zero;
            }

            if (mouseEvent is ShellNative.WmLButtonUp)
            {
                _current?.InvokeDefaultCommand();
                return IntPtr.Zero;
            }

            return IntPtr.Zero;
        }

        // Explorer 重启后托盘图标会消失：重新添加一次。
        if (_taskbarCreatedMessage != 0 && message == _taskbarCreatedMessage)
        {
            _current?.TryAddIcon();
            return IntPtr.Zero;
        }

        if (message == ShellNative.WmDestroy)
        {
            ShellNative.PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return ShellNative.DefaultWindowProc(window, message, wParam, lParam);
    }

    /// <summary>弹出右键菜单。</summary>
    private void ShowContextMenu(IntPtr window)
    {
        var menu = ShellNative.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var idByIndex = new Dictionary<int, TrayMenuItem>();
            var index = 0;

            foreach (var item in _options.Menu)
            {
                var id = MenuIdBase + index;
                index++;

                if (item.IsSeparator)
                {
                    ShellNative.AppendMenu(menu, ShellNative.MfSeparator, IntPtr.Zero, string.Empty);
                    continue;
                }

                idByIndex[id] = item;
                ShellNative.AppendMenu(menu, ShellNative.MfString, new IntPtr(id), item.Text);
            }

            // 菜单弹出前把窗口置前：否则点菜单外面时，菜单不会自动消失
            // （Windows 的老规矩：拥有前台的窗口弹的菜单，点外面才收）。
            ShellNative.SetForegroundWindow(window);

            ShellNative.GetCursorPos(out var point);

            var command = ShellNative.TrackPopupMenu(
                menu,
                ShellNative.TpmRightButton | ShellNative.TpmReturnCmd | ShellNative.TpmNonotify,
                point.X,
                point.Y,
                0,
                window,
                IntPtr.Zero);

            if (command == 0 || !idByIndex.TryGetValue((int)command, out var selected))
            {
                return;
            }

            _onCommand?.Invoke(selected.Id);
        }
        finally
        {
            ShellNative.DestroyMenu(menu);
        }
    }

    /// <summary>触发默认动作（菜单里标了 <see cref="TrayMenuItem.IsDefault"/> 的那一项）。</summary>
    private void InvokeDefaultCommand()
    {
        foreach (var item in _options.Menu)
        {
            if (!item.IsSeparator && item.IsDefault)
            {
                _onCommand?.Invoke(item.Id);
                return;
            }
        }
    }

    /// <summary>收尾：删图标、销毁窗口（**每一步都独立兜底**，不许抛）。</summary>
    private void Cleanup()
    {
        if (_window != IntPtr.Zero)
        {
            try
            {
                var data = new ShellNative.NotifyIconData
                {
                    Size = (uint)Marshal.SizeOf<ShellNative.NotifyIconData>(),
                    Window = _window,
                    Id = 1,
                };

                ShellNative.ShellNotifyIcon(ShellNative.NimDelete, ref data);
            }
            catch (Exception)
            {
                // 删不掉图标（Explorer 正忙）就算了。
            }

            try
            {
                ShellNative.DestroyWindow(_window);
            }
            catch (Exception)
            {
                // 同上。
            }

            _window = IntPtr.Zero;
        }

        if (_icon != IntPtr.Zero)
        {
            try
            {
                ShellNative.DestroyIcon(_icon);
            }
            catch (Exception)
            {
                // 同上。
            }

            _icon = IntPtr.Zero;
        }
    }

    /// <summary>窗口过程委托签名。</summary>
    private delegate IntPtr WindowProcDelegate(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
