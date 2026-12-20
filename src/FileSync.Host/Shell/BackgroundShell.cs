using FileSync.Platform.Windows.Shell;

namespace FileSync.Host.Shell;

/// <summary>
/// 后台服务的**桌面外壳**：系统托盘图标 + 右键菜单。
///
/// ### 用户要的是什么
///
/// 原话是「如果我想通过 Windows 管理系统来停止这个后台进程的话，能够方便的找到它」
/// （待办清单 #2/#3）。这里给出两件东西：
///
/// <list type="bullet">
/// <item><b>托盘图标</b>：右键菜单「打开主窗口 / 退出 FileSync 后台服务」。
/// 退出走的是**干净收尾**（取消服务循环 → 管道关闭 → 状态落盘 → 退出码 0），
/// 不是任务管理器那种强杀。</item>
/// <item><b>可辨认的名字</b>：托盘提示、控制台标题、隐藏窗口标题都写着
/// 「FileSync 后台同步服务」；而 exe 名仍是 <c>FileSync.Host.exe</c> ——
/// 任务管理器里那一行叫 <c>FileSync.Host</c>，跟界面进程不混。</item>
/// </list>
///
/// ### 为什么是**显式开关</c>（<c>ipc serve --tray</c>）而不是默认开
///
/// 托盘要在**交互式桌面会话**里才有意义；在 CI、脚本、单元测试里起托盘是纯噪音
/// （测试进程里会真的往任务栏塞图标）。所以做成开关：
/// 启动器用 <c>--tray</c> 起后台服务，手工跑 <c>ipc serve</c> 的人不想要托盘就不给。
/// </summary>
public sealed class BackgroundShell : IDisposable
{
    /// <summary>菜单命令：打开主窗口。</summary>
    public const string OpenWindowCommand = "open-window";

    /// <summary>菜单命令：退出后台服务。</summary>
    public const string ExitCommand = "exit";

    /// <summary>界面可执行文件名（发布形态下与 Host 同目录）。</summary>
    public const string UiExecutableName = "FileSync.Ui.exe";

    /// <summary>单文件启动器可执行文件名（发布形态下与 Host 同目录；没有就退回直接起界面）。</summary>
    public const string LauncherExecutableName = "FileSync.exe";

    /// <summary>托盘提示与控制台标题用的名字。</summary>
    public const string DisplayName = "FileSync 后台同步服务";

    private readonly TrayIcon _tray;

    private BackgroundShell(TrayIcon tray)
    {
        _tray = tray;
    }

    /// <summary>
    /// 托盘右键菜单的定义（**纯数据**，单独暴露出来是为了能被单测钉住）。
    ///
    /// 菜单只有两项，且顺序固定：先「打开主窗口」，后「退出后台服务」——
    /// 退出项放在最后，误双击的代价最小。
    /// </summary>
    /// <returns>菜单项。</returns>
    public static IReadOnlyList<TrayMenuItem> CreateMenu() =>
    [
        new TrayMenuItem(OpenWindowCommand, "打开主窗口", IsDefault: true),
        new TrayMenuItem(ExitCommand, "退出 FileSync 后台服务"),
    ];

    /// <summary>
    /// 启动托盘。
    /// </summary>
    /// <param name="onExitRequested">用户点了「退出后台服务」时的回调（应当触发服务收尾）。</param>
    /// <returns>托盘外壳；null = 当前环境不支持托盘（无桌面会话等），服务照常跑。</returns>
    public static BackgroundShell? Start(Action onExitRequested)
    {
        ArgumentNullException.ThrowIfNull(onExitRequested);

        var options = new TrayIconOptions
        {
            ToolTip = DisplayName,
            WindowTitle = DisplayName + "（右键托盘可退出）",
            Menu = CreateMenu(),
        };

        var tray = new TrayIcon(options, command => HandleCommand(command, onExitRequested));

        if (!tray.Start())
        {
            // 起不来不是致命错误：后台服务没有托盘照样能用（只是退出会麻烦一点）。
            tray.Dispose();
            return null;
        }

        return new BackgroundShell(tray);
    }

    /// <summary>菜单命令分发。</summary>
    private static void HandleCommand(string command, Action onExitRequested)
    {
        switch (command)
        {
            case OpenWindowCommand:
                OpenMainWindow();
                break;

            case ExitCommand:
                onExitRequested();
                break;
        }
    }

    /// <summary>
    /// 拉起主界面。
    ///
    /// 优先找**单文件启动器**（<c>FileSync.exe</c>）：它知道「界面已经开着就把老窗口叫到前台」，
    /// 直接起界面 exe 的话会开出第二个窗口。
    /// 找不到启动器（开发形态 / 只部署了部分产物）时退回直接起界面 exe。
    /// </summary>
    public static void OpenMainWindow()
    {
        var launcher = DesktopShell.FindSiblingExecutable(LauncherExecutableName);
        if (launcher is not null && DesktopShell.StartDetached(launcher))
        {
            return;
        }

        var ui = DesktopShell.FindSiblingExecutable(UiExecutableName);
        if (ui is not null)
        {
            DesktopShell.StartDetached(ui);
        }
    }

    /// <summary>
    /// 弹一个托盘气泡通知（不抢焦点、不弹系统窗）。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="text">正文。</param>
    /// <returns>true = 系统接收了请求。</returns>
    public bool ShowBalloon(string title, string text) => _tray.ShowBalloon(title, text);

    /// <summary>移除托盘图标。</summary>
    public void Dispose() => _tray.Dispose();
}
