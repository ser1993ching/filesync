using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace FileSync.Tests;

/// <summary>
/// 仅在**有可用桌面会话**时运行的用例。
///
/// 自绘窗口是 GUI 对象：在会话 0 / 无桌面容器里 <c>CreateWindowEx</c> 根本建不出来，
/// 那时用例应当跳过而不是变红（那测的是环境，不是代码）。
/// 判据是 <c>GetProcessWindowStation</c> 能拿到且 <c>GetDesktopWindow</c> 非零 ——
/// 这是最便宜的「有没有交互式窗口站」探测，不需要真的建窗。
/// </summary>
public sealed class UiDesktopFactAttribute : FactAttribute
{
    public UiDesktopFactAttribute()
    {
        if (!UiDesktopProbe.IsAvailable)
        {
            Skip = $"当前会话没有可用桌面窗口站（{UiDesktopProbe.UnavailableReason}），跳过窗口用例。";
        }
    }
}

/// <summary>桌面可用性探测。</summary>
internal static class UiDesktopProbe
{
    private const uint WS_OVERLAPPED = 0x00000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    /// <summary>
    /// 有没有能建窗口的桌面。
    ///
    /// **判据就是真的去建一个窗口再销毁** —— 这比探测窗口站标志更直接：
    /// 不同会话类型（交互式 / Session 0 / 容器）下 USEROBJECTFLAGS 的语义不好拿准，
    /// 而「能不能 CreateWindowEx 出非零句柄」正是后续用例真正需要的能力。
    /// 用内建静态类 `STATIC` 做窗口类，不需要注册，零副作用。
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                if (GetProcessWindowStation() == IntPtr.Zero)
                {
                    UnavailableReason = "GetProcessWindowStation 返回 0";
                    return false;
                }

                if (GetDesktopWindow() == IntPtr.Zero)
                {
                    UnavailableReason = "GetDesktopWindow 返回 0";
                    return false;
                }

                var probe = CreateWindowEx(
                    0, "STATIC", "filesync-desktop-probe", WS_OVERLAPPED,
                    0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

                if (probe == IntPtr.Zero)
                {
                    UnavailableReason = $"CreateWindowEx 失败（Win32 {Marshal.GetLastWin32Error()}）";
                    return false;
                }

                DestroyWindow(probe);
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                UnavailableReason = "user32 不可用";
                return false;
            }
        }
    }

    /// <summary>不可用原因（写进跳过消息）。</summary>
    public static string UnavailableReason { get; private set; } = "未知";
}

/// <summary>
/// 自绘窗口的**真进程启动**门禁（T4.6 引入）。
///
/// ### 为什么非要有这一组
///
/// T4.2 起 <c>Win32Window</c> 里就埋着一个致命的 P/Invoke 结构体错位：
/// <c>PAINTSTRUCT</c> 少声明了 <c>rgbReserved[32]</c>（56 字节 vs 真实 72 字节），
/// <c>BeginPaint</c> 每次 <c>WM_PAINT</c> 都越界写 16 字节栈，进程以
/// <c>0xC0000409</c>（STATUS_STACK_BUFFER_OVERRUN）退出。
///
/// 这个 bug 活了 T4.2–T4.5 四个任务、165 个「UI 用例」都没发现，原因很具体：
/// **那些用例一个都没有真正创建过窗口** —— 它们全是布局计算、状态机、管道协议的纯逻辑测试。
/// <c>Win32Window</c> 是 <c>internal</c>，测试里连引都没引。
///
/// 所以这里不再做进程内断言（那测不出 P/Invoke 越界，症状依赖栈布局），
/// 而是**起真实进程**，用独立信号确认窗口真的活下来了：
/// <list type="number">
/// <item>进程没退出（退出码说明一切：<c>0xC0000409</c> = 崩了）；</item>
/// <item>窗口句柄真的存在（<c>FindWindow</c> 按类名找得到）且可见；</item>
/// <item>窗口类的 <c>GCL_STYLE</c> 等于我们设的 <c>CS_HREDRAW|CS_VREDRAW</c>
/// —— 这条专抓「结构体错位但碰巧能建窗」那一类（错位时读回来是 cbSize 0x48）；</item>
/// <item><c>WM_CLOSE</c> 能正常关掉且退出码是 0。</item>
/// </list>
///
/// 注意：这组用例**不能只靠"看到窗口"判断**。T4.6 的教训正是
/// 「能开窗」≠「参数真的生效」—— GCL_STYLE 那条断言就是为此加的。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class UiWindowStartupTests
{
    /// <summary>UI 窗口的类名（与 <c>Win32Window.WindowClassName</c> 同值）。</summary>
    private const string WindowClassName = "FileSyncUiWindow";

    /// <summary>
    /// 期望的原生窗口标题（与 <c>Program.cs</c> 传给 <c>Win32Window</c> 的第一个参数同值）。
    /// </summary>
    private const string ExpectedTitle = "FileSync — 任务配置";

    private const int GCL_STYLE = -26;
    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_HREDRAW = 0x0002;
    private const uint ExpectedStyle = CS_HREDRAW | CS_VREDRAW;
    private const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW", SetLastError = true)]
    private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    // 显式绑 W 变体：默认的 CharSet.Ansi 会探测到 GetWindowTextA（同样会把标题读成 ANSI 字节）。
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW", ExactSpelling = true)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    /// <summary>
    /// 起一个真实的 <c>FileSync.Ui.exe</c>。
    ///
    /// 管道名指向一个**不存在的管道**：UI 会走「连不上 Host」那条路，
    /// 但窗口照样创建、照样画一轮 —— 正是想测的路径（窗口生命周期与 Host 无关）。
    /// </summary>
    private static Process StartUi()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "FileSync.Ui.exe");

        Assert.True(File.Exists(exe), $"未找到 FileSync.Ui.exe：{exe}");

        var startInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add("FileSync.T46.NoSuchPipe." + Guid.NewGuid().ToString("N"));

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("FileSync.Ui.exe 起不来。");
    }

    /// <summary>等窗口出现（最多 <paramref name="timeoutMs"/>），返回句柄；超时返回零。</summary>
    ///
    /// 注意：<c>FindWindow</c> 能拿到句柄**不等于**窗口已经 ShowWindow 过了 ——
    /// <c>Run()</c> 里建窗和 ShowWindow 之间隔了取页、装字体、建布局。
    /// 所以默认再等它变成可见（除非调用方明确不要）。
    private static IntPtr WaitForWindow(int timeoutMs, bool requireVisible = true)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        do
        {
            var hwnd = FindWindow(WindowClassName, null);

            if (hwnd != IntPtr.Zero && (!requireVisible || IsWindowVisible(hwnd)))
            {
                return hwnd;
            }

            Thread.Sleep(50);
        }
        while (Environment.TickCount64 < deadline);

        return IntPtr.Zero;
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    /// <summary>窗口没出现时给出可读诊断（含进程退出码，这是崩没崩的直接证据）。</summary>
    private static void AssertWindowAppeared(Process ui, IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            return;
        }

        if (ui.HasExited)
        {
            var code = ui.ExitCode;
            Assert.Fail(
                $"FileSync.Ui.exe 在窗口出现前就退出了，退出码 0x{code:X8}（{code}）。"
                + "这是窗口创建失败 / 进程崩溃的典型信号（P/Invoke 结构体错位、注册窗口类失败等）。");
        }

        Assert.Fail("FileSync.Ui.exe 起来了，但 10 秒内没有建出 FileSyncUiWindow 窗口。");
    }

    [UiDesktopFact]
    public void UI进程启动后_窗口真的建出来_且进程不崩()
    {
        // ★ 回归用例（T4.6 发现的真 bug）：
        // PaintStruct 少 32 字节 rgbReserved ⇒ BeginPaint 越界写 16 字节栈
        // ⇒ 每次 WM_PAINT 都可能 0xC0000409 直接崩。
        // 修之前这条用例红得很快：进程起来不到 1 秒就以 0xC0000409 退出。
        using var ui = StartUi();

        try
        {
            var hwnd = WaitForWindow(15_000);
            AssertWindowAppeared(ui, hwnd);

            Assert.False(ui.HasExited, "窗口句柄拿到了，但进程随后退出了。");
            Assert.True(IsWindowVisible(hwnd), "窗口创建了但不可见（ShowWindow 没生效）。");
        }
        finally
        {
            KillQuietly(ui);
        }
    }

    [UiDesktopFact]
    public void 窗口类的CS_HREDRAW_CS_VREDRAW真的生效()
    {
        // ★ 回归用例（T4.6 发现的真 bug）：
        // WindowClass 是「11 字段带 cbSize、缺 hIconSm」，而 RegisterClassW 按 WNDCLASS
        // （10 字段 40 字节、无 cbSize）读 —— 布局整体错位一格，Windows 把 cbSize 当成了 style。
        // 改前实测 GCL_STYLE = 0x0048（= cbSize 72），期望 0x0003。
        //
        // 这条用例专门抓「结构体错位但窗口碰巧还能建出来」那一类：
        // 「能开窗」不等于「参数真的生效了」。
        using var ui = StartUi();

        try
        {
            var hwnd = WaitForWindow(15_000);
            AssertWindowAppeared(ui, hwnd);

            var style = GetClassLongPtr(hwnd, GCL_STYLE).ToInt64();

            Assert.True(
                style == ExpectedStyle,
                $"窗口类样式不对：GCL_STYLE = 0x{style:X4}，期望 0x{ExpectedStyle:X4}"
                + "（CS_HREDRAW|CS_VREDRAW）。读到 0x0048 / 0x0050 这种值说明传给 "
                + "RegisterClassEx 的结构体布局错位（把 cbSize 读成了 style）。");
        }
        finally
        {
            KillQuietly(ui);
        }
    }

    [UiDesktopFact]
    public void UI进程收到WM_CLOSE后_正常退出而不是崩溃()
    {
        // 正常关闭走 WM_CLOSE → DestroyWindow → WM_DESTROY → PostQuitMessage，退出码应当是 0；
        // 崩掉的话是 0xC0000409 或别的负值。
        using var ui = StartUi();

        try
        {
            var hwnd = WaitForWindow(15_000);
            AssertWindowAppeared(ui, hwnd);

            Assert.True(PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero), "投递 WM_CLOSE 失败。");

            Assert.True(ui.WaitForExit(10_000), "投递 WM_CLOSE 后进程 10 秒内没退出。");
            Assert.Equal(0, ui.ExitCode);
        }
        finally
        {
            KillQuietly(ui);
        }
    }

    [UiDesktopFact]
    public void 原生窗口标题是完整标题而不是首字母()
    {
        // ★ 回归用例（真机踩到的真 bug）：
        // 原生标题栏只显示首字母「F」，而不是完整的「FileSync — 任务配置」。
        //
        // 根因不是标题串、也不是创建窗口的入口，而是 **DefWindowProc 被绑到了 A 版本**：
        // `[DllImport("user32.dll")] extern IntPtr DefWindowProc(...)` 没写 CharSet，
        // DllImportAttribute 默认 CharSet.Ansi ⇒ CLR 探测到 DefWindowProcA 就绑上了。
        // Unicode 窗口的默认消息处理因此走 ANSI 路径，UTF-16 标题在第一个零字节处截断。
        //
        // 这条断言直接从**另一个进程**读回标题 —— 也就是用户真正看到的那一行。
        using var ui = StartUi();

        try
        {
            var hwnd = WaitForWindow(15_000);
            AssertWindowAppeared(ui, hwnd);

            var title = new StringBuilder(512);
            var length = GetWindowText(hwnd, title, title.Capacity);

            Assert.True(
                length > 0,
                "读不到原生窗口标题。");

            var actual = title.ToString();

            Assert.True(
                string.Equals(ExpectedTitle, actual, StringComparison.Ordinal),
                $"原生窗口标题不对：实际「{actual}」（长度 {actual.Length}），期望「{ExpectedTitle}」。"
                + "只显示首字母说明 DefWindowProc 绑到了 ANSI 版本（Unicode 字符串被按字节截断），"
                + "见 WORKLOG §77。");
        }
        finally
        {
            KillQuietly(ui);
        }
    }
}
