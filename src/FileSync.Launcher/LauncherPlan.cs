namespace FileSync.Launcher;

/// <summary>启动器的运行方式。</summary>
public enum LauncherMode
{
    /// <summary>图形模式（双击图标）：确保后台服务在跑，然后打开界面。</summary>
    Gui,

    /// <summary>转交界面进程（<c>FileSync.exe ui …</c>）。</summary>
    Ui,

    /// <summary>转交后台服务进程（<c>FileSync.exe host …</c>）。</summary>
    Host,

    /// <summary>打印帮助。</summary>
    Help,

    /// <summary>参数不对。</summary>
    Invalid,
}

/// <summary>
/// 启动器的参数解析结果（**纯函数**，不碰进程、不碰 Win32）。
///
/// ### 为什么单独拆出来
///
/// 「双击图标会发生什么」是本项目的核心交互，但**手点一次测不出回归**：
/// 没人会记得每次都双击两下看有没有弹出两个窗口。把解析拆成纯函数，
/// 就能用单测把「什么参数 → 什么行为」钉死（见 <c>LauncherPlanTests</c>）。
/// </summary>
/// <param name="Mode">运行方式。</param>
/// <param name="Arguments">要透传给子进程的参数。</param>
/// <param name="Error">参数错误时的说明（<see cref="LauncherMode.Invalid"/> 时非空）。</param>
public sealed record LauncherPlan(LauncherMode Mode, string[] Arguments, string? Error)
{
    /// <summary>挂后台服务的 <c>FileSync.exe</c> 可以直接跑的 Host 命令行命令。</summary>
    ///
    /// 为什么不要求写 <c>host</c> 前缀：发布后用户手里只有 <c>FileSync.exe</c>，
    /// 文档里写的也是 <c>FileSync.exe task add …</c> / <c>FileSync.exe version</c>；
    /// 让人记得先敲 <c>host</c> 只会多一个坑。
    private static readonly string[] HostCommands =
    [
        "version", "--version", "-v", "doctor", "task", "credential", "sync",
        "status", "journal", "monitor", "audit", "ipc", "recover", "autostart",
    ];

    /// <summary>解析命令行参数。</summary>
    /// <param name="args">原始参数。</param>
    /// <returns>解析结果。</returns>
    public static LauncherPlan Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            return new LauncherPlan(LauncherMode.Gui, [], null);
        }

        var first = args[0];
        var rest = args[1..];

        return first switch
        {
            "ui" => new LauncherPlan(LauncherMode.Ui, rest, null),
            "host" => new LauncherPlan(LauncherMode.Host, rest, null),
            "--help" or "-h" or "help" => new LauncherPlan(LauncherMode.Help, [], null),
            _ when Array.IndexOf(HostCommands, first) >= 0 => new LauncherPlan(LauncherMode.Host, args, null),
            _ => new LauncherPlan(LauncherMode.Invalid, [], $"未识别的参数：{first}"),
        };
    }
}
