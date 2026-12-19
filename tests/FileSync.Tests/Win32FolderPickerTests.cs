using System.Reflection;
using System.Runtime.InteropServices;

namespace FileSync.Tests;

/// <summary>
/// 文件夹选择框（<c>Win32FolderPicker</c>）的门禁。
///
/// ### 为什么要有这一组
///
/// 待办 #30：把 <c>SHBrowseForFolderW</c> 换成资源管理器风格的现代对话框 <c>IFileDialog</c>。
/// NativeAOT 下**不能**用内置 COM 互操作，只能手写 COM vtable（读接口指针 → 按槽位取函数指针 →
/// 转委托调用）。这条路上写错任何一处都不会在编译期报错：
/// <list type="bullet">
/// <item>CLSID / IID 写错 → <c>CoCreateInstance</c> 直接失败（静默回退旧框，用户看到的还是老界面）；</item>
/// <item>**vtable 槽位错一格** → 调到别的虚函数上，参数错位：轻则 HRESULT 失败，重则访问冲突崩进程；</item>
/// <item>槽位号纯靠人把 SDK 头文件一格格数出来 → 改代码时很容易错位。</item>
/// </list>
///
/// 所以这里两层都钉：
/// <list type="number">
/// <item>**常量对照**（纯反射）：槽位号 / GUID 必须等于 Windows SDK 的值（下表逐个抄自
/// <c>ShObjIdl_core.idl</c> / <c>ShObjIdl_core.h</c> 的 <c>IFileOpenDialogVtbl</c> / <c>IShellItemVtbl</c>）；</item>
/// <item>**真 COM 调用**（不用弹窗）：在 STA 线程里用生产代码建出 <c>IFileOpenDialog</c>、
/// 调生产代码的配置步骤，再用**测试侧独立写的一份 vtable 走法**读回选项 / 当前目录 / 路径。
/// 槽位若错一格，读回来的东西对不上（或直接崩），立刻红。</item>
/// </list>
/// 第 2 条不调用 <c>Show</c>（会弹模态框卡死），所以可以在无人值守测试里跑。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class Win32FolderPickerTests
{
    private static readonly Assembly UiAssembly = Assembly.Load("FileSync.Ui");

    private static readonly Type Picker = UiAssembly.GetType("FileSync.Ui.Win32FolderPicker", throwOnError: true)!;

    // ── Windows SDK 基准值（ShObjIdl_core.idl / .h） ──

    /// <summary>SDK 的 SLOT 表：0 起，IUnknown = 0..2。</summary>
    private static readonly Dictionary<string, int> SdkSlots = new(StringComparer.Ordinal)
    {
        // IUnknown: 0 QueryInterface / 1 AddRef / 2 Release
        ["SlotRelease"] = 2,
        ["SlotShow"] = 3,                    // IModalWindow::Show
        ["SlotSetOptions"] = 9,              // IFileDialog::SetOptions
        ["SlotGetOptions"] = 10,             // IFileDialog::GetOptions
        ["SlotSetDefaultFolder"] = 11,       // IFileDialog::SetDefaultFolder
        ["SlotSetFolder"] = 12,              // IFileDialog::SetFolder
        ["SlotSetTitle"] = 17,               // IFileDialog::SetTitle
        ["SlotGetResult"] = 20,              // IFileDialog::GetResult
        ["SlotShellItemGetDisplayName"] = 5, // IShellItem::GetDisplayName
    };

    private static readonly Guid SdkClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");

    private static readonly Guid SdkIidFileOpenDialog = new("d57c7288-d4ad-4768-be02-9d969532d960");

    private static readonly Guid SdkIidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private static FieldInfo PrivateField(string name) =>
        Picker.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Win32FolderPicker 里找不到字段 {name}。");

    private static MethodInfo PrivateMethod(string name) =>
        Picker.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Win32FolderPicker 里找不到方法 {name}。");

    [Fact]
    public void COM槽位号必须与SDK的IFileOpenDialogVtbl一致()
    {
        var violations = new List<string>();

        foreach (var (name, expected) in SdkSlots)
        {
            var field = Picker.GetField(name, BindingFlags.NonPublic | BindingFlags.Static);

            if (field is null)
            {
                violations.Add($"{name}：字段不存在（改名字了？）");
                continue;
            }

            var actual = Convert.ToInt32(field.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture);

            if (actual != expected)
            {
                violations.Add($"{name}：写的是 {actual}，SDK 是 {expected}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "COM vtable 槽位号与 SDK 不一致（错一格就会调到别的虚函数上）：\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void GUID必须与SDK一致()
    {
        Assert.Equal(SdkClsidFileOpenDialog, (Guid)PrivateField("ClsidFileOpenDialog").GetValue(null)!);
        Assert.Equal(SdkIidFileOpenDialog, (Guid)PrivateField("IidFileOpenDialog").GetValue(null)!);
        Assert.Equal(SdkIidShellItem, (Guid)PrivateField("IidShellItem").GetValue(null)!);
    }

    [Fact]
    public void 现代文件夹对话框能创建并接受配置()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var initial = Path.Combine(Path.GetTempPath(), "filesync-picker-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(initial);

        try
        {
            var failure = RunOnStaThread(() =>
            {
                // 生产代码：建 IFileOpenDialog
                var createArgs = new object?[] { IntPtr.Zero };
                var created = (bool)PrivateMethod("TryCreateOpenDialog").Invoke(null, createArgs)!;

                Assert.True(created, "CoCreateInstance(CLSID_FileOpenDialog) 失败 —— CLSID / IID 写错了？");

                var dialog = (IntPtr)createArgs[0]!;
                Assert.NotEqual(IntPtr.Zero, dialog);

                try
                {
                    // 生产代码：配置（选文件夹 + 只允许文件系统项 + 路径必须存在 + 标题 + 初始目录）
                    var configureArgs = new object?[] { dialog, "选择同步目录", initial };
                    var hr = (int)PrivateMethod("ConfigureDialog").Invoke(null, configureArgs)!;
                    Assert.True(hr >= 0, $"ConfigureDialog 失败：0x{hr:X8}");

                    // 测试侧独立走 vtable 读回来 —— 验证生产代码的槽位真的落在 SDK 说的位置
                    var options = ProbeGetOptions(dialog);

                    const uint FosPickFolders = 0x20;
                    const uint FosForceFileSystem = 0x40;
                    const uint FosPathMustExist = 0x800;
                    const uint FosNoChangeDir = 0x8;

                    Assert.True((options & FosPickFolders) != 0, $"没设上 FOS_PICKFOLDERS（GetOptions=0x{options:X}）");
                    Assert.True((options & FosForceFileSystem) != 0, $"没设上 FOS_FORCEFILESYSTEM（GetOptions=0x{options:X}）");
                    Assert.True((options & FosPathMustExist) != 0, $"没设上 FOS_PATHMUSTEXIST（GetOptions=0x{options:X}）");

                    // 选完不许改进程当前目录：Host 后台还跑着同步，工作目录跳了会带偏一整串相对路径。
                    Assert.True((options & FosNoChangeDir) != 0, $"没设上 FOS_NOCHANGEDIR（GetOptions=0x{options:X}）");

                    var folder = ProbeGetFolder(dialog);

                    try
                    {
                        Assert.NotEqual(IntPtr.Zero, folder);

                        var path = ProbeGetDisplayName(folder);

                        Assert.Equal(
                            Path.GetFullPath(initial),
                            Path.GetFullPath(path),
                            ignoreCase: true);
                    }
                    finally
                    {
                        ProbeRelease(folder);
                    }
                }
                finally
                {
                    ProbeRelease(dialog);
                }
            });

            if (failure is not null)
            {
                throw new Xunit.Sdk.XunitException($"STA 线程里失败：{failure}");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(initial, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响断言。
            }
        }
    }

    /// <summary>在独立 STA 线程里跑（文件对话框 COM 类是 Apartment 线程模型）。</summary>
    private static Exception? RunOnStaThread(Action action)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            var hr = CoInitializeEx(IntPtr.Zero, 0x2); // COINIT_APARTMENTTHREADED

            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (hr >= 0)
                {
                    CoUninitialize();
                }

                done.Set();
            }
        });

        // 不调 Thread.SetApartmentState：线程自己调 CoInitializeEx(COINIT_APARTMENTTHREADED)
        // 就是把它所在单元设成 STA（文件对话框 COM 类是 Apartment 线程模型）。
        thread.Start();

        if (!done.Wait(TimeSpan.FromSeconds(60)))
        {
            return new TimeoutException("STA 线程 60 秒没跑完。");
        }

        return failure;
    }

    // ── 测试侧独立的一份 vtable 走法（不复用生产代码的委托/槽位，才能起到交叉验证作用） ──

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOptionsFn(IntPtr self, out uint options);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFolderFn(IntPtr self, out IntPtr shellItem);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDisplayNameFn(IntPtr self, uint sigdn, out IntPtr name);

    private static IntPtr VtblFn(IntPtr instance, int slot) =>
        Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size);

    private static uint ProbeGetOptions(IntPtr dialog)
    {
        var fn = (GetOptionsFn)Marshal.GetDelegateForFunctionPointer(VtblFn(dialog, 10), typeof(GetOptionsFn));
        var hr = fn(dialog, out var options);

        Assert.True(hr >= 0, $"GetOptions 失败：0x{hr:X8}");
        return options;
    }

    private static IntPtr ProbeGetFolder(IntPtr dialog)
    {
        var fn = (GetFolderFn)Marshal.GetDelegateForFunctionPointer(VtblFn(dialog, 13), typeof(GetFolderFn));
        var hr = fn(dialog, out var folder);

        Assert.True(hr >= 0, $"GetFolder 失败：0x{hr:X8}");
        return folder;
    }

    private static string ProbeGetDisplayName(IntPtr shellItem)
    {
        const uint SigdnFilesysPath = 0x80058000;

        var fn = (GetDisplayNameFn)Marshal.GetDelegateForFunctionPointer(VtblFn(shellItem, 5), typeof(GetDisplayNameFn));
        var hr = fn(shellItem, SigdnFilesysPath, out var namePtr);

        Assert.True(hr >= 0, $"IShellItem::GetDisplayName 失败：0x{hr:X8}");
        Assert.NotEqual(IntPtr.Zero, namePtr);

        try
        {
            return Marshal.PtrToStringUni(namePtr) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private static void ProbeRelease(IntPtr instance)
    {
        if (instance == IntPtr.Zero)
        {
            return;
        }

        var fn = (ReleaseFn)Marshal.GetDelegateForFunctionPointer(VtblFn(instance, 2), typeof(ReleaseFn));
        _ = fn(instance);
    }

    [DllImport("ole32.dll", EntryPoint = "CoInitializeEx", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", EntryPoint = "CoUninitialize", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
