using System.Diagnostics;
using System.IO.Pipes;
using FileSync.Abstractions.Ipc;
using FileSync.Launcher;
using FileSync.Platform.Windows.Shell;

/// <summary>
/// <c>FileSync.exe</c> —— 用户双击的那一个图标（待办清单 #1）。
///
/// ### 它做什么
///
/// <list type="bullet">
/// <item><b>双击（无参数）</b>：后台服务没在跑就把它拉起来（带托盘图标），
/// 然后打开界面；界面已经开着就把老窗口叫到前台。</item>
/// <item><b><c>FileSync.exe ui …</c></b>：转交界面进程。</item>
/// <item><b><c>FileSync.exe host …</c></b>：转交后台服务进程（等价于直接跑
/// <c>FileSync.Host.exe</c>，命令行输出照旧打在当前终端里）。</item>
/// </list>
///
/// ### 为什么不是「把 UI 和 Host 合进一个进程」
///
/// 产品基线（<c>docs/产品定义与开发基线-v2.md</c> §3）写的是「UI 独立进程」，
/// 而且这条基线有实测依据（<c>docs/UI方案-自绘低内存.md</c> §2）：
/// 清空大对象后 Windows 工作集**不会自动回落** —— 同一个进程里开窗，
/// 界面那几 MB 内存会永久留在引擎里。本启动器**不破坏**这条：
/// 分流只是「一个 exe 两副面孔」，实际仍然是两个进程。
/// </summary>
internal static class Program
{
    /// <summary>后台服务可执行文件名。</summary>
    private const string HostExecutableName = "FileSync.Host.exe";

    /// <summary>界面可执行文件名。</summary>
    private const string UiExecutableName = "FileSync.Ui.exe";

    /// <summary>等待后台服务就绪的最长时间（秒）。</summary>
    private const int HostReadyTimeoutSeconds = 15;

    private static int Main(string[] args)
    {
        var plan = LauncherPlan.Parse(args);

        switch (plan.Mode)
        {
            case LauncherMode.Gui:
                return RunGui();

            case LauncherMode.Ui:
                return RunSibling(UiExecutableName, plan.Arguments);

            case LauncherMode.Host:
                return RunSibling(HostExecutableName, plan.Arguments);

            case LauncherMode.Help:
                PrintHelp();
                return 0;

            default:
                Console.Error.WriteLine(plan.Error);
                PrintHelp();
                return 2;
        }
    }

    /// <summary>图形模式：确保后台服务在跑 → 打开界面。</summary>
    private static int RunGui()
    {
        // 双击时不要闪一个黑框（命令行模式下不隐藏，输出还要给人看）。
        DesktopShell.HideConsoleWindow();

        if (!EnsureHostRunning())
        {
            DesktopShell.ShowError(
                "FileSync",
                "后台服务没能启动。\n\n"
                + $"没找到 {HostExecutableName}（它应当与 FileSync.exe 在同一个文件夹里）。\n"
                + "如果是从源码运行的，请先执行 dotnet build。");

            return 6;
        }

        if (!OpenMainWindow())
        {
            DesktopShell.ShowError(
                "FileSync",
                "界面没能启动。\n\n"
                + $"没找到 {UiExecutableName}（它应当与 FileSync.exe 在同一个文件夹里）。");

            return 6;
        }

        return 0;
    }

    /// <summary>
    /// 确保后台服务在跑；不在就把它拉起来（带托盘图标）。
    /// </summary>
    /// <returns>true = 服务可用。</returns>
    private static bool EnsureHostRunning()
    {
        if (IsHostRunning())
        {
            return true;
        }

        var host = DesktopShell.FindSiblingExecutable(HostExecutableName);
        if (host is null)
        {
            return false;
        }

        // ★ --tray：后台服务挂系统托盘图标（右键「打开主窗口 / 退出后台服务」）。
        // 退出走的是干净收尾，不是任务管理器那种强杀（待办清单 #2/#3）。
        if (!DesktopShell.StartDetached(host, "ipc serve --tray"))
        {
            return false;
        }

        // 等管道真的能连上：连不上就说明服务没起来（别让界面去连一个不存在的服务）。
        var deadline = DateTime.UtcNow.AddSeconds(HostReadyTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(250);

            if (IsHostRunning())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 后台服务是不是已经在跑 —— 直接**连一下管道**。
    ///
    /// ★ 为什么不用「进程名 + 互斥体」判断：管道连得上 = 服务真的能干活
    /// （正在监听、没卡在启动中）。互斥体只能说明「有人抢过锁」。
    /// 连上立刻断开，服务端会把它当成对端正常关闭（不报错、不产生噪音）。
    /// </summary>
    private static bool IsHostRunning()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", DesktopInstanceNames.HostPipeName(), PipeDirection.InOut);
            client.Connect(300);
            return true;
        }
        catch (Exception)
        {
            // 连不上 = 没在跑（管道未建、名字被占、权限不足……一律按「没在跑」处理）。
            return false;
        }
    }

    /// <summary>
    /// 打开界面：已经开着就把老窗口叫到前台，没开着就起一个新的。
    /// </summary>
    /// <returns>true = 已处理。</returns>
    private static bool OpenMainWindow()
    {
        // 界面进程持有一把命名互斥体；它在 = 界面已经开着。
        if (DesktopShell.MutexExists(DesktopInstanceNames.UiSingleInstanceMutexName()))
        {
            var message = DesktopShell.RegisterMessage(DesktopInstanceNames.UiActivateMessageName);
            return DesktopShell.BroadcastMessage(message);
        }

        var ui = DesktopShell.FindSiblingExecutable(UiExecutableName);
        return ui is not null && DesktopShell.StartDetached(ui);
    }

    /// <summary>
    /// 把参数转交给另一个 exe，并等它跑完（命令行语义：退出码照传）。
    /// </summary>
    private static int RunSibling(string fileName, string[] arguments)
    {
        var path = DesktopShell.FindSiblingExecutable(fileName);
        if (path is null)
        {
            Console.Error.WriteLine($"找不到 {fileName}（它应当与 FileSync.exe 在同一个文件夹里）。");
            return 6;
        }

        try
        {
            var info = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory,
                Arguments = string.Join(' ', arguments),
            };

            using var process = Process.Start(info);
            if (process is null)
            {
                return 6;
            }

            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"启动 {fileName} 失败：{ex.Message}");
            return 6;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            "FileSync [--help | version | <命令> … | ui [...] | host [...]]\n"
            + "  直接运行（双击图标）：确保后台服务在跑（没有就拉起来，带托盘图标），然后打开界面。\n"
            + "  version       显示版本（等于 host version）。\n"
            + "  task / sync / status / doctor 等  直接转交后台服务的命令行（不用先敲 host）。\n"
            + "  ui    [...]  启动界面进程（FileSync.Ui.exe）。\n"
            + "  host  [...]  启动后台服务进程（FileSync.Host.exe），例如：host ipc serve --tray。\n"
            + "  --help        显示本帮助。");
    }
}
