using System.Runtime.InteropServices;

namespace FileSync.Ui;

/// <summary>
/// 系统文件夹选择对话框（Win32 <c>SHBrowseForFolderW</c>）。
///
/// ### 为什么是这个 API
///
/// UI 是自绘 Win32 + 纯 P/Invoke，没有 WinForms/WPF。
/// <c>SHBrowseForFolderW</c> 是纯 P/Invoke 可用的系统文件夹选择框：
/// <list type="bullet">
/// <item>只让选文件系统里的目录（<c>BIF_RETURNONLYFSDIRS</c>）—— 同步 root 必须是目录，
/// Host 的 <c>TaskValidation</c> 会拒绝文件（「不存在或不是目录」）；</item>
/// <item>用 <c>BIF_NEWDIALOGSTYLE</c> 带地址栏 / 新建文件夹 / 可调整大小；</item>
/// <item>不引入 COM 互操作（NativeAOT 下内置 COM 互操作不可用），只用 <c>shell32</c> + <c>ole32</c> 导出函数；</item>
/// <item>返回的路径是绝对路径；取消返回 null（调用方保持原值）。</item>
/// </list>
/// </summary>
internal static class Win32FolderPicker
{
    /// <summary>只返回文件系统目录。</summary>
    private const uint BifReturnOnlyFsDirs = 0x0001;

    /// <summary>带编辑框。</summary>
    private const uint BifEditBox = 0x0010;

    /// <summary>新式对话框样式（可调整大小 / 带新建文件夹等）。</summary>
    private const uint BifNewDialogStyle = 0x0040;

    /// <summary><c>BFFM_INITIALIZED</c>。</summary>
    private const uint BffmInitialized = 1;

    /// <summary><c>BFFM_SETSELECTIONW = WM_USER + 103</c>。</summary>
    private const uint BffmSetSelectionW = 0x0400 + 103;

    /// <summary>COINIT_APARTMENTTHREADED。</summary>
    private const uint CoInitApartmentThreaded = 0x2;

    private delegate int BrowseCallbackProc(IntPtr hwnd, uint message, IntPtr lParam, IntPtr lpData);

    /// <summary>
    /// 打开文件夹选择框。
    /// </summary>
    /// <param name="owner">父窗口句柄（模态）。</param>
    /// <param name="title">对话框标题。</param>
    /// <param name="initialPath">初始选中的目录（不存在 / 空则忽略）。</param>
    /// <returns>选中的绝对路径；取消或失败返回 null。</returns>
    public static string? Pick(IntPtr owner, string title, string? initialPath)
    {
        var comInitialized = false;
        var hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);

        if (hr >= 0)
        {
            comInitialized = true;
        }
        else if (hr != unchecked((int)0x80010106)) // RPC_E_CHANGED_MODE：线程已是别的模式，仍可调 Shell 对话框
        {
            return null;
        }

        var titlePtr = IntPtr.Zero;
        var initialPtr = IntPtr.Zero;
        var displayPtr = IntPtr.Zero;
        BrowseCallbackProc? callback = null;

        try
        {
            titlePtr = Marshal.StringToHGlobalUni(title);
            displayPtr = Marshal.AllocHGlobal(260 * sizeof(char));

            if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
            {
                initialPtr = Marshal.StringToHGlobalUni(initialPath);
                callback = OnBrowseCallback;
            }

            var info = new BrowseInfoW
            {
                Owner = owner,
                Root = IntPtr.Zero,
                DisplayName = displayPtr,
                Title = titlePtr,
                Flags = BifReturnOnlyFsDirs | BifNewDialogStyle | BifEditBox,
                Callback = callback is null ? IntPtr.Zero : Marshal.GetFunctionPointerForDelegate(callback),
                LParam = initialPtr,
                Image = 0,
            };

            var pidl = SHBrowseForFolderW(ref info);

            if (pidl == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var buffer = Marshal.AllocHGlobal(32768 * sizeof(char));

                try
                {
                    Marshal.WriteInt16(buffer, 0);

                    if (!SHGetPathFromIDListW(pidl, buffer))
                    {
                        return null;
                    }

                    var path = (Marshal.PtrToStringUni(buffer) ?? string.Empty).Trim();

                    return path.Length == 0 ? null : path;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }
        finally
        {
            if (displayPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(displayPtr);
            }

            if (titlePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(titlePtr);
            }

            if (initialPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(initialPtr);
            }

            if (comInitialized)
            {
                CoUninitialize();
            }

            // 保持委托存活到对话框返回之后（P/Invoke 回调期间不能被 GC 回收）。
            GC.KeepAlive(callback);
        }
    }

    private static int OnBrowseCallback(IntPtr hwnd, uint message, IntPtr lParam, IntPtr lpData)
    {
        if (message == BffmInitialized && lpData != IntPtr.Zero)
        {
            SendMessageW(hwnd, BffmSetSelectionW, (IntPtr)1, lpData);
        }

        return 0;
    }

    /// <summary><c>BROWSEINFOW</c>（8 个字段，64 位下 56 字节；这里用显式 IntPtr 避免字符串封送差异）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BrowseInfoW
    {
        public IntPtr Owner;
        public IntPtr Root;
        public IntPtr DisplayName;
        public IntPtr Title;
        public uint Flags;
        public IntPtr Callback;
        public IntPtr LParam;
        public int Image;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHBrowseForFolderW", ExactSpelling = true)]
    private static extern IntPtr SHBrowseForFolderW(ref BrowseInfoW info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetPathFromIDListW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, IntPtr path);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("ole32.dll", EntryPoint = "CoInitializeEx", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", EntryPoint = "CoUninitialize", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
