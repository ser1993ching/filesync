using System.Runtime.InteropServices;

namespace FileSync.Platform.Windows.Shell;

/// <summary>
/// 桌面外壳（托盘图标 / 单实例互斥体 / 窗口消息）所需的原生调用。
///
/// ### 为什么放在平台层而不是 Host
///
/// 分层门禁（<c>ArchitectureTests.Only_Platform_And_Ui_May_Use_Native_Interop</c>）
/// 只允许 **Platform.Windows** 与 **Ui** 两个模块出现 <c>DllImport</c>。
/// 托盘图标必须由后台服务进程（Host）持有，所以它的 P/Invoke 只能落在平台层，
/// 由 Host 调用平台层的**托管**接口。
///
/// ### 命名约定
///
/// 全部显式写 <c>EntryPoint</c>（不用 <c>CharSet</c> 自动选 A/W）：
/// user32.dll 同时导出 A/W 两版，猜错就是运行时 <c>EntryPointNotFoundException</c>
/// （WORKLOG §77 实测踩过：<c>GetProcAddress("TranslateMessageW")</c> 返回 0）。
/// 唯一的例外是 <c>TranslateMessage</c> —— 它**没有** A/W 双版本，
/// user32.dll 只导出无后缀的那个。
/// </summary>
internal static class ShellNative
{
    // ---- 窗口类 / 窗口 ----

    internal const int WmDestroy = 0x0002;
    internal const int WmClose = 0x0010;
    internal const int WmQuit = 0x0012;
    internal const int WmCommand = 0x0111;
    internal const int WmContextMenu = 0x007B;
    internal const int WmLButtonUp = 0x0202;
    internal const int WmRButtonUp = 0x0205;
    internal const int WmApp = 0x8000;

    internal const uint WsPopup = 0x80000000;
    internal const uint WsVisible = 0x10000000;
    internal const uint WsToolWindow = 0x00000080;
    internal const uint WsExToolWindow = 0x00000080;

    internal const int SwHide = 0;
    internal const int SwRestore = 9;

    internal const uint MfString = 0x00000000;
    internal const uint MfSeparator = 0x00000800;
    internal const uint TpmRightButton = 0x0002;
    internal const uint TpmReturnCmd = 0x0100;
    internal const uint TpmNonotify = 0x0080;

    internal const uint NimAdd = 0;
    internal const uint NimModify = 1;
    internal const uint NimDelete = 2;
    internal const uint NimSetVersion = 4;

    internal const uint NifMessage = 0x00000001;
    internal const uint NifIcon = 0x00000002;
    internal const uint NifTip = 0x00000004;
    internal const uint NifInfo = 0x00000010;

    /// <summary>气泡提示的「有信息」标志（<c>NIIF_INFO</c>）。</summary>
    internal const uint NiifInfo = 0x00000001;

    internal const int IdiApplication = 32512;
    internal const uint HwndBroadcast = 0xFFFF;
    internal const uint Synchronize = 0x00100000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowClassEx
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
        [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMessage
    {
        public IntPtr Handle;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PointX;
        public int PointY;
    }

    /// <summary>屏幕坐标点（<c>POINT</c>）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// <c>NOTIFYICONDATAW</c>。
    ///
    /// ★ 字段顺序与原生**必须一致**：这是 Win32 里最容易静默出错的地方 ——
    /// 少写一个字段，后面的偏移全错，表现是「图标不出现」或「提示文字乱码」，
    /// 而且不抛异常（所以纯靠试是试不出来的）。
    /// 末尾的 <c>guidItem</c> / <c>hBalloonIcon</c> 用不到，但**必须留着**：
    /// <c>cbSize</c> 要等于原生的结构体大小，Windows 才按新版本解释。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NotifyIconData
    {
        /// <summary>显式声明无参构造：带字段初始化的 struct 必须显式声明它（CS8983）。</summary>
        public NotifyIconData()
        {
        }

        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip = string.Empty;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info = string.Empty;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle = string.Empty;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "OpenMutexW", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr OpenMutex(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateMutexW", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr CreateMutex(IntPtr attributes, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetConsoleWindow", ExactSpelling = true)]
    internal static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetConsoleTitleW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleTitle(string title);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW", ExactSpelling = true, SetLastError = true)]
    internal static extern ushort RegisterClassEx(ref WindowClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr CreateWindowEx(
        uint exStyle,
        string className,
        string? windowName,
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
    internal static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", ExactSpelling = true)]
    internal static extern IntPtr DefaultWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMessageW", ExactSpelling = true)]
    internal static extern int GetMessage(ref NativeMessage message, IntPtr window, uint minFilter, uint maxFilter);

    [DllImport("user32.dll", EntryPoint = "TranslateMessage", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DispatchMessageW", ExactSpelling = true)]
    internal static extern IntPtr DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostThreadMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", EntryPoint = "PostQuitMessage", ExactSpelling = true)]
    internal static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW", ExactSpelling = true, SetLastError = true)]
    internal static extern uint RegisterWindowMessage(string message);

    /// <summary>
    /// <c>Shell_NotifyIconW</c>。
    ///
    /// ★ 它在 **shell32.dll**，不在 user32.dll —— 写错库的报错是
    /// <c>EntryPointNotFoundException</c>（实测踩过，WORKLOG §93）。
    /// </summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreatePopupMenu", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr item, string text);

    [DllImport("user32.dll", EntryPoint = "TrackPopupMenu", ExactSpelling = true, SetLastError = true)]
    internal static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rectangle);

    [DllImport("user32.dll", EntryPoint = "DestroyMenu", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW", ExactSpelling = true, SetLastError = true)]
    internal static extern int MessageBox(IntPtr window, string text, string caption, uint type);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "ShowWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindow(IntPtr window, int command);

    /// <summary>
    /// <c>LoadIconW</c>。第二个参数是 <c>MAKEINTRESOURCE</c>（把整数塞进指针位），
    /// 不是字符串 —— 传 <c>"32512"</c> 会被当成资源名去查、查不到返回 NULL。
    /// 那种情况下 <c>Shell_NotifyIcon</c> 仍然返回成功、托盘槽位也在，但**什么都不画**
    /// （看起来就是「托盘没有图标」，WORKLOG §99 实测踩过）。
    /// </summary>
    [DllImport("user32.dll", EntryPoint = "LoadIconW", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    /// <summary>
    /// <c>ExtractIconExW</c>。
    ///
    /// ★ 它导出在 **shell32.dll**，不在 user32.dll —— 之前写成 user32 的结果是运行时
    /// <c>EntryPointNotFoundException</c>，被 <c>LoadTrayIcon</c> 的兜底 catch 吞掉，
    /// 一路退到「取不到图标」的路径（WORKLOG §99 实测踩过）。
    /// </summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "ExtractIconExW", ExactSpelling = true, SetLastError = true)]
    internal static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyIcon(IntPtr icon);
}
