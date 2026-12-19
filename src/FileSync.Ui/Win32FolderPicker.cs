using System.Runtime.InteropServices;

namespace FileSync.Ui;

/// <summary>
/// 系统文件夹选择对话框（现代对话框 <c>IFileOpenDialog</c>，失败回退 <c>SHBrowseForFolderW</c>）。
///
/// ### 为什么是这个 API
///
/// UI 是自绘 Win32 + 纯 P/Invoke，没有 WinForms/WPF，也不能用内置 COM 互操作
/// （NativeAOT 下不可用）/ WinRT。产品 2026-12-19 拍板：用资源管理器里点「浏览」那个
/// 现代对话框（<c>IFileDialog</c>），旧 <c>SHBrowseForFolderW</c> 只留作兜底：
/// <list type="bullet">
/// <item><c>IFileOpenDialog</c>（CLSID <c>FileOpenDialog</c>）+ <c>FOS_PICKFOLDERS</c> = 选文件夹；
/// <c>FOS_FORCEFILESYSTEM</c> 只让选文件系统项（同步 root 必须是真目录）；</item>
/// <item>COM 调用走**手写 vtable**：<c>CoCreateInstance</c> 拿到接口指针 → 读 vtable →
/// 按槽位 <c>Marshal.GetDelegateForFunctionPointer</c> 调（槽位逐个对过 SDK 的 IDL，见常量注释）；</item>
/// <item>初始目录用 <c>SHCreateItemFromParsingName</c> 变成 <c>IShellItem</c> 再 <c>SetFolder</c>；</item>
/// <item>拿结果：<c>GetResult</c> → <c>IShellItem::GetDisplayName(SIGDN_FILESYSPATH)</c>，
/// 返回的字符串用 <c>CoTaskMemFree</c> 释放；</item>
/// <item>任何一步没走通（建不出对话框 / 配置失败 / 显示失败）都**回退旧实现**；
/// 用户在对话框里点「取消」是正常结局，**不**回退（不回退 = 不会平白再弹一次旧框）。</item>
/// </list>
/// </summary>
internal static class Win32FolderPicker
{
    // ───────────────────────── 现代对话框（IFileOpenDialog） ─────────────────────────

    /// <summary><c>CLSID_FileOpenDialog</c>（ShObjIdl_core.idl 的 <c>coclass FileOpenDialog</c>）。</summary>
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");

    /// <summary><c>IID_IFileOpenDialog</c>（<c>d57c7288-d4ad-4768-be02-9d969532d960</c>）。</summary>
    private static readonly Guid IidFileOpenDialog = new("d57c7288-d4ad-4768-be02-9d969532d960");

    /// <summary><c>IID_IShellItem</c>（<c>43826d1e-e718-42ee-bc55-a1e261c37bfe</c>）。</summary>
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    // vtable 槽位（0 起；来源：Windows SDK um/ShObjIdl_core.h 的 IFileOpenDialogVtbl / IShellItemVtbl）。
    // IUnknown = 0..2；IModalWindow::Show = 3；IFileDialog 从 4 起；IFileOpenDialog 的 GetResults 在 27。
    private const int SlotRelease = 2;
    private const int SlotShow = 3;
    private const int SlotSetOptions = 9;
    private const int SlotGetOptions = 10;
    private const int SlotSetDefaultFolder = 11;
    private const int SlotSetFolder = 12;
    private const int SlotSetTitle = 17;
    private const int SlotGetResult = 20;

    /// <summary><c>IShellItem::GetDisplayName</c>（IUnknown 之后的第 3 个：3=BindToHandler 4=GetParent 5=它）。</summary>
    private const int SlotShellItemGetDisplayName = 5;

    /// <summary><c>CLSCTX_INPROC_SERVER</c>。</summary>
    private const uint ClsCtxInProcServer = 0x00000001;

    /// <summary><c>FOS_PICKFOLDERS</c>：以「选文件夹」模式打开。</summary>
    private const uint FosPickFolders = 0x00000020;

    /// <summary><c>FOS_FORCEFILESYSTEM</c>：只允许文件系统项。</summary>
    private const uint FosForceFileSystem = 0x00000040;

    /// <summary><c>FOS_PATHMUSTEXIST</c>：路径必须存在。</summary>
    private const uint FosPathMustExist = 0x00000800;

    /// <summary>
    /// <c>FOS_NOCHANGEDIR</c>：选完之后**不许改进程的当前目录**。
    ///
    /// 不加这一条时，选一个文件夹会让进程的工作目录跳到那个文件夹 ——
    /// 对一个后台还跑着同步的 Host 来说，这意味着后续所有相对路径解析的基准变了
    /// （日志、临时文件、相对配置的落点全跟着跑偏）。
    /// </summary>
    private const uint FosNoChangeDir = 0x00000008;

    /// <summary><c>SIGDN_FILESYSPATH</c>：取文件系统绝对路径。</summary>
    private const uint SigdnFilesysPath = 0x80058000;

    /// <summary><c>HRESULT_FROM_WIN32(ERROR_CANCELLED)</c>：用户点了取消。</summary>
    private const int HrCancelled = unchecked((int)0x800704C7);

    // ───────────────────────── 旧实现（SHBrowseForFolderW，兜底） ─────────────────────────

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

    /// <summary><c>RPC_E_CHANGED_MODE</c>：线程已是别的单元模式，仍可调 Shell 对话框。</summary>
    private const int RpcEChangedMode = unchecked((int)0x80010106);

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
        else if (hr != RpcEChangedMode)
        {
            return null;
        }

        try
        {
            // 现代对话框优先；建不出来 / 配置或显示失败 → 回退旧实现。
            if (TryPickModern(owner, title, initialPath, out var picked))
            {
                return picked;
            }

            return PickLegacy(owner, title, initialPath);
        }
        finally
        {
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    /// <summary>
    /// 现代对话框路径。返回 true = 已有定论（<paramref name="picked"/> 为路径或 null=用户取消）；
    /// 返回 false = 这条路没走通，调用方应回退旧实现。
    /// </summary>
    private static bool TryPickModern(IntPtr owner, string title, string? initialPath, out string? picked)
    {
        picked = null;

        if (!TryCreateOpenDialog(out var dialog))
        {
            return false;
        }

        try
        {
            if (ConfigureDialog(dialog, title, initialPath) < 0)
            {
                return false;
            }

            var show = Slot<ShowFn>(dialog, SlotShow);
            var hr = show(dialog, owner);

            if (hr == HrCancelled)
            {
                // 用户取消：正常结局，不回退（回退 = 再弹一次旧框）。
                return true;
            }

            if (hr < 0)
            {
                return false;
            }

            var getResult = Slot<GetResultFn>(dialog, SlotGetResult);
            hr = getResult(dialog, out var item);

            if (hr < 0 || item == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var getDisplayName = Slot<GetDisplayNameFn>(item, SlotShellItemGetDisplayName);
                hr = getDisplayName(item, SigdnFilesysPath, out var namePtr);

                if (hr < 0 || namePtr == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    picked = Marshal.PtrToStringUni(namePtr)?.Trim();
                }
                finally
                {
                    Marshal.FreeCoTaskMem(namePtr);
                }

                if (string.IsNullOrEmpty(picked))
                {
                    picked = null;
                }

                return true;
            }
            finally
            {
                Release(item);
            }
        }
        finally
        {
            Release(dialog);
        }
    }

    /// <summary>
    /// 创建 <c>IFileOpenDialog</c>（CLSID_FileOpenDialog → 要 IID_IFileOpenDialog 接口）。
    /// 失败返回 false（调用方回退旧实现）。
    /// </summary>
    private static bool TryCreateOpenDialog(out IntPtr dialog)
    {
        var clsid = ClsidFileOpenDialog;
        var iid = IidFileOpenDialog;

        var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxInProcServer, ref iid, out dialog);

        if (hr >= 0 && dialog != IntPtr.Zero)
        {
            return true;
        }

        dialog = IntPtr.Zero;
        return false;
    }

    /// <summary>
    /// 配置对话框：选文件夹模式 + 只允许文件系统项 + 路径必须存在、标题、初始目录。
    /// </summary>
    /// <returns>S_OK（0）或失败的 HRESULT（&lt; 0 → 调用方回退旧实现）。</returns>
    private static int ConfigureDialog(IntPtr dialog, string title, string? initialPath)
    {
        var getOptions = Slot<GetOptionsFn>(dialog, SlotGetOptions);
        var hr = getOptions(dialog, out var options);

        if (hr < 0)
        {
            return hr;
        }

        options |= FosPickFolders | FosForceFileSystem | FosPathMustExist | FosNoChangeDir;

        var setOptions = Slot<SetOptionsFn>(dialog, SlotSetOptions);
        hr = setOptions(dialog, options);

        if (hr < 0)
        {
            return hr;
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            var titlePtr = Marshal.StringToHGlobalUni(title);

            try
            {
                var setTitle = Slot<SetTitleFn>(dialog, SlotSetTitle);
                hr = setTitle(dialog, titlePtr);

                if (hr < 0)
                {
                    return hr;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(titlePtr);
            }
        }

        if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
        {
            // 初始目录设不上不致命：只影响对话框打开时的起点，继续弹。
            var item = CreateShellItem(initialPath);

            if (item != IntPtr.Zero)
            {
                try
                {
                    var setFolder = Slot<SetFolderFn>(dialog, SlotSetFolder);

                    if (setFolder(dialog, item) >= 0)
                    {
                        // 同时设成默认目录，用户点「上一级」时能回到它所在的盘。
                        var setDefaultFolder = Slot<SetDefaultFolderFn>(dialog, SlotSetDefaultFolder);
                        _ = setDefaultFolder(dialog, item);
                    }
                }
                finally
                {
                    Release(item);
                }
            }
        }

        return 0;
    }

    /// <summary>路径 → <c>IShellItem</c>（失败返回 <see cref="IntPtr.Zero"/>）。</summary>
    private static IntPtr CreateShellItem(string path)
    {
        var iid = IidShellItem;
        var pathPtr = Marshal.StringToHGlobalUni(path);

        try
        {
            var hr = SHCreateItemFromParsingName(pathPtr, IntPtr.Zero, ref iid, out var item);

            return hr >= 0 ? item : IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    /// <summary>
    /// 从 COM 对象实例读 vtable 槽位并转成可调用的委托。
    /// 槽位号写错 = 调到别的函数上 → 参数错位，所以槽位常量必须逐个对 SDK。
    /// </summary>
    private static T Slot<T>(IntPtr instance, int slot)
        where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(instance);
        var fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);

        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    /// <summary>调 <c>IUnknown::Release</c>（空指针忽略）。</summary>
    private static void Release(IntPtr instance)
    {
        if (instance == IntPtr.Zero)
        {
            return;
        }

        var release = Slot<ReleaseFn>(instance, SlotRelease);
        _ = release(instance);
    }

    /// <summary>旧实现：<c>SHBrowseForFolderW</c>（现代对话框失败时兜底）。</summary>
    private static string? PickLegacy(IntPtr owner, string title, string? initialPath)
    {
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

    // ───────────────────────── COM vtable 委托 ─────────────────────────
    // 第一个参数恒为 this 指针（接口指针本身）。

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShowFn(IntPtr self, IntPtr owner);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetOptionsFn(IntPtr self, uint options);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOptionsFn(IntPtr self, out uint options);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetDefaultFolderFn(IntPtr self, IntPtr shellItem);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetFolderFn(IntPtr self, IntPtr shellItem);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetTitleFn(IntPtr self, IntPtr title);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetResultFn(IntPtr self, out IntPtr shellItem);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDisplayNameFn(IntPtr self, uint sigdn, out IntPtr name);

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

    [DllImport("ole32.dll", EntryPoint = "CoCreateInstance", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHCreateItemFromParsingName", ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        IntPtr pszPath,
        IntPtr pbc,
        ref Guid riid,
        out IntPtr ppv);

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
