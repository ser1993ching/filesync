using System.Runtime.InteropServices;

namespace FileSync.Ui;

/// <summary>
/// 最小 Win32 + GDI 窗口骨架。
/// UI 进程不使用 WinForms/WPF，也不直接触碰同步数据；所有动作经 IHostBridge 发往 Host。
/// </summary>
internal sealed class Win32Window : IDisposable
{
    private const string WindowClassName = "FileSyncUiWindow";

    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int SW_SHOW = 5;
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);

    private const uint WM_PAINT = 0x000F;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;

    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;

    private const int COLOR_WINDOW_BRUSH = 5;
    private const int TRANSPARENT_BKMODE = 1;

    private WindowProc _windowProc;
    private readonly string _title;
    private IntPtr _windowHandle;

    public Win32Window(string title)
    {
        _title = title;
        _windowProc = OnWindowMessage;
    }

    public void Dispose() => _windowProc = null!;

    // 窗口过程委托必须在窗口存活期间保持可达，否则原生回调会指向已回收的委托。

    public int Run()
    {
        var instance = GetModuleHandle(null);

        var windowClass = new WindowClass
        {
            Style = CS_HREDRAW | CS_VREDRAW,
            WindowProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
            Instance = instance,
            Icon = LoadIcon(IntPtr.Zero, 32512),
            Cursor = LoadCursor(IntPtr.Zero, 32512),
            BackgroundBrush = new IntPtr(COLOR_WINDOW_BRUSH),
            ClassName = WindowClassName,
        };

        windowClass.Size = (uint)Marshal.SizeOf<WindowClass>();

        if (RegisterClass(ref windowClass) == 0)
        {
            return Marshal.GetLastWin32Error();
        }

        _windowHandle = CreateWindowEx(
            0,
            WindowClassName,
            _title,
            WS_OVERLAPPEDWINDOW,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            960,
            640,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (_windowHandle == IntPtr.Zero)
        {
            return Marshal.GetLastWin32Error();
        }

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

    private IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case WM_PAINT:
                Paint(hwnd);
                return IntPtr.Zero;

            case WM_CLOSE:
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProc(hwnd, message, wParam, lParam);
        }
    }

    private static void Paint(IntPtr hwnd)
    {
        var paint = default(PaintStruct);
        var deviceContext = BeginPaint(hwnd, ref paint);

        if (deviceContext == IntPtr.Zero)
        {
            return;
        }

        try
        {
            SetBkMode(deviceContext, TRANSPARENT_BKMODE);
            SetTextColor(deviceContext, 0x00000000);

            var lines = new[]
            {
                "FileSync —— Win32 + GDI 轻量 UI 骨架",
                string.Empty,
                "此窗口只做呈现。所有同步动作经 Host/IPC 下发，",
                "UI 不直接修改基线或文件。",
            };

            var y = 16;
            foreach (var line in lines)
            {
                TextOut(deviceContext, 16, y, line, line.Length);
                y += 20;
            }
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr DeviceContext;
        public int Erase;
        public Rect PaintRect;
        public int Restore;
        public int IncUpdate;
        public Rect ClipRect;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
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
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WindowClass windowClass);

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int TextOut(IntPtr deviceContext, int x, int y, string text, int length);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr deviceContext, int mode);

    [DllImport("gdi32.dll")]
    private static extern int SetTextColor(IntPtr deviceContext, int color);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, int iconId);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursorId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
