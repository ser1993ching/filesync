using System.Runtime.InteropServices;

namespace FileSync.Platform.Windows.Shell;

/// <summary>
/// 桌面外壳的杂项能力：单实例互斥体探测、窗口消息广播、控制台窗口处理、
/// 「同级 exe 在哪」的定位。
///
/// ### 为什么这些都在平台层
///
/// 分层门禁只允许 Platform.Windows 与 Ui 出现 <c>DllImport</c>；
/// 而这些东西 Host 与启动器都要用（Host 要广播、启动器要探互斥体），
/// 所以原生调用收在平台层，托管接口也放在这里，两边共用一份。
/// </summary>
public static class DesktopShell
{
    /// <summary>
    /// 某个命名互斥体当前是否**存在**（不管是谁持有的）。
    ///
    /// 用它回答「是不是已经有界面/服务在跑」：存在就说明别人已经抢过锁，
    /// 不存在就说明还没人抢 —— 但注意这**只是探针**，不是加锁：
    /// 真正的互斥仍然要靠 <c>CreateMutex</c> 持有句柄（拿到句柄才叫「占住」）。
    /// </summary>
    /// <param name="name">互斥体名。</param>
    /// <returns>true = 已存在。</returns>
    public static bool MutexExists(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var handle = ShellNative.OpenMutex(ShellNative.Synchronize, false, name);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        ShellNative.CloseHandle(handle);
        return true;
    }

    /// <summary>
    /// 注册一个跨进程窗口消息名（<c>RegisterWindowMessageW</c>）。
    ///
    /// ★ 必须用它而不是写死 <c>WM_APP+n</c>：注册过的名字由系统保证**全系统一致**，
    /// 跨进程广播才对得上（同名的进程之间拿到的是同一个消息号）。
    /// </summary>
    /// <param name="name">消息名。</param>
    /// <returns>消息号（0 = 注册失败）。</returns>
    public static uint RegisterMessage(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return ShellNative.RegisterWindowMessage(name);
    }

    /// <summary>把消息广播给本机所有顶层窗口。</summary>
    /// <param name="message">消息号。</param>
    /// <returns>true = 已投递。</returns>
    public static bool BroadcastMessage(uint message)
    {
        if (message == 0)
        {
            return false;
        }

        return ShellNative.PostMessage(new IntPtr(unchecked((int)ShellNative.HwndBroadcast)), message, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// 隐藏本进程的控制台窗口（双击启动时不要闪一个黑框）。
    ///
    /// 没有控制台（GUI 子系统 / 服务环境）时什么都不做。
    /// </summary>
    public static void HideConsoleWindow()
    {
        try
        {
            var window = ShellNative.GetConsoleWindow();
            if (window != IntPtr.Zero)
            {
                ShellNative.ShowWindow(window, ShellNative.SwHide);
            }
        }
        catch (Exception)
        {
            // 隐藏控制台是锦上添花，失败就算了。
        }
    }

    /// <summary>设置控制台窗口标题（后台服务在任务栏/alt-tab 里好认一点）。</summary>
    /// <param name="title">标题。</param>
    /// <returns>true = 设置成功。</returns>
    public static bool SetConsoleTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);

        try
        {
            return ShellNative.SetConsoleTitle(title);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 找「和自己放在同一个文件夹里的那个 exe」。
    ///
    /// ### 为什么需要它
    ///
    /// 托盘菜单的「打开主窗口」要在**后台服务进程里**拉起界面进程；
    /// 启动器也要拉起界面与后台服务。它们都得先知道 exe 在哪。
    ///
    /// ### 两种情况
    ///
    /// <list type="bullet">
    /// <item><b>发布形态</b>：三个 exe 在同一目录 → 直接取程序集所在目录。</item>
    /// <item><b>开发形态</b>（<c>dotnet build</c>）：产物分散在各项目的
    /// <c>artifacts/bin/&lt;项目&gt;/&lt;配置&gt;/</c> 下 → 往上找 <c>FileSync.sln</c>，
    /// 再在 <c>artifacts/bin</c> 里按**同名配置目录**找同名 exe。</item>
    /// </list>
    ///
    /// 开发形态的兜底**只在找不到同级文件时**才走，生产环境不会触发。
    /// </summary>
    /// <param name="fileName">目标文件名（例如 <c>FileSync.Ui.exe</c>）。</param>
    /// <returns>绝对路径；找不到返回 null。</returns>
    public static string? FindSiblingExecutable(string fileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);

        var direct = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(direct))
        {
            return direct;
        }

        // 开发形态兜底：往上找解决方案文件，再到产物目录里找。
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        for (var depth = 0; depth < 8 && directory is not null; depth++)
        {
            var solution = Path.Combine(directory.FullName, "FileSync.sln");
            if (File.Exists(solution))
            {
                return FindInBuildOutput(Path.Combine(directory.FullName, "artifacts", "bin"), fileName, configuration)
                    ?? FindInBuildOutput(Path.Combine(directory.FullName, "src"), fileName, configuration);
            }

            directory = directory.Parent;
        }

        return null;
    }

    /// <summary>
    /// 在构建产物目录里找同名 exe。
    ///
    /// 先按「同名配置目录」找（<c>artifacts/bin/&lt;项目&gt;/debug/xxx.exe</c>），
    /// 找不到再退到全递归搜索取最近改动的那个（配置目录名不同时的兜底）。
    /// </summary>
    private static string? FindInBuildOutput(string root, string fileName, string configuration)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        foreach (var projectDirectory in Directory.EnumerateDirectories(root))
        {
            var candidate = Path.Combine(projectDirectory, configuration, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var found = Directory
            .EnumerateFiles(root, fileName, SearchOption.AllDirectories)
            .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
            .FirstOrDefault();

        return string.IsNullOrEmpty(found) ? null : found;
    }

    /// <summary>
    /// 弹一个消息框（给**没有控制台**的进程用：双击启动时出错，总得让用户看见）。
    /// </summary>
    /// <param name="caption">标题。</param>
    /// <param name="text">正文。</param>
    public static void ShowError(string caption, string text)
    {
        try
        {
            // 0x10 = MB_ICONERROR。
            ShellNative.MessageBox(IntPtr.Zero, text, caption, 0x10);
        }
        catch (Exception)
        {
            // 弹不出来就算了（无桌面会话时本来也弹不出来）。
        }
    }

    /// <summary>启动一个「双击即用」的界面/服务进程（不继承控制台、不弹黑框）。</summary>
    /// <param name="executablePath">可执行文件路径。</param>
    /// <param name="arguments">命令行参数（可为空）。</param>
    /// <returns>true = 已启动。</returns>
    public static bool StartDetached(string executablePath, string? arguments = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);

        try
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            };

            if (!string.IsNullOrWhiteSpace(arguments))
            {
                info.Arguments = arguments;
            }

            using var process = System.Diagnostics.Process.Start(info);
            return process is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
