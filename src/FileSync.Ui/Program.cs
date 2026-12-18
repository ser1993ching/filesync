using System.Runtime.InteropServices;
using FileSync.Ui;

internal static class Program
{
    /// <summary>PER_MONITOR_AWARE_V2：窗口跨屏时按各屏 DPI 自绘（规范 §4 DPI 一行）。</summary>
    private static readonly IntPtr PerMonitorAwareV2 = new(-4);

    [STAThread]
    private static int Main(string[] args)
    {
        // DPI 感知必须在**建窗口之前**设：设完再建窗口系统才会按物理像素给消息，
        // 否则窗口会被系统按 96 DPI 拉伸（125%/150% 下文字发虚）。
        TryEnableDpiAwareness();

        // ★ 单实例：本机只允许一个界面窗口。
        //
        // 双击两次图标时，第二个实例不报错退出，而是把**已有窗口叫到前台**
        // （广播激活消息）然后自己退出 —— 「双击图标」永远只有一个窗口。
        UiActivation.Register();

        using var instance = UiInstanceGuard.TryAcquire();
        if (instance is null)
        {
            UiActivation.Broadcast();
            return 0;
        }

        string? pipeName = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;

                case "--help":
                case "-h":
                    Console.WriteLine(
                        "FileSync.Ui [--pipe <命名管道>]\n"
                        + "  自绘窗口（Win32 + GDI，无 UI 框架）：配置同步任务 + 查看日志/完成项。\n"
                        + "  数据只经 Host/IPC 读取，所有写入由 Host 校验。\n"
                        + "  默认管道名与 `filesync ipc serve` 一致（FileSync.Host.<用户 SID>）。");
                    return 0;

                default:
                    Console.Error.WriteLine($"未识别的参数：{args[i]}");
                    return 2;
            }
        }

        using var window = new Win32Window("FileSync — 任务配置", pipeName);

        var exitCode = window.Run();
        if (exitCode != 0)
        {
            Win32Window.ShowError("FileSync", $"窗口初始化失败，错误码 {exitCode}。");
        }

        return exitCode;
    }

    private static void TryEnableDpiAwareness()
    {
        try
        {
            SetProcessDpiAwarenessContext(PerMonitorAwareV2);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 老系统没有这个入口：不致命，退化成系统默认缩放。
        }
    }

    // 写死入口名：不靠 CLR 自己探测（见 WORKLOG §77 的 A/W 绑定坑）。
    [DllImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
}
