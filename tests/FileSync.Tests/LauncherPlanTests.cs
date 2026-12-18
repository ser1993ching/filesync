using FileSync.Host;
using FileSync.Host.Shell;
using FileSync.Launcher;

namespace FileSync.Tests;

/// <summary>
/// 单文件启动器（<c>FileSync.exe</c>）的参数解析与托盘菜单定义。
///
/// ### 为什么这些值得测
///
/// 「双击图标会发生什么」是本项目最核心的交互，但**手点一次测不出回归**：
/// 没人会记得每次都双击两下看有没有弹出两个窗口。把「什么参数 → 什么行为」
/// 拆成纯函数钉住，回归才有抓手。
/// </summary>
public class LauncherPlanTests
{
    [Fact]
    public void 无参数走图形模式()
    {
        var plan = LauncherPlan.Parse([]);

        Assert.Equal(LauncherMode.Gui, plan.Mode);
        Assert.Empty(plan.Arguments);
        Assert.Null(plan.Error);
    }

    [Fact]
    public void ui_子命令转交界面进程()
    {
        var plan = LauncherPlan.Parse(["ui", "--pipe", "abc"]);

        Assert.Equal(LauncherMode.Ui, plan.Mode);
        Assert.Equal(["--pipe", "abc"], plan.Arguments);
    }

    [Fact]
    public void host_子命令转交后台服务进程()
    {
        var plan = LauncherPlan.Parse(["host", "ipc", "serve", "--tray"]);

        Assert.Equal(LauncherMode.Host, plan.Mode);
        Assert.Equal(["ipc", "serve", "--tray"], plan.Arguments);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public void 帮助参数走帮助模式(string argument)
    {
        var plan = LauncherPlan.Parse([argument]);

        Assert.Equal(LauncherMode.Help, plan.Mode);
    }

    [Fact]
    public void 未知参数是用法错误()
    {
        var plan = LauncherPlan.Parse(["--nope"]);

        Assert.Equal(LauncherMode.Invalid, plan.Mode);
        Assert.NotNull(plan.Error);
        Assert.Contains("--nope", plan.Error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("version", new[] { "version" })]
    [InlineData("task", new[] { "task", "list" })]
    [InlineData("sync", new[] { "sync", "--task-id", "t" })]
    [InlineData("doctor", new[] { "doctor" })]
    [InlineData("--version", new[] { "--version" })]
    public void 后台服务命令行可以直跑_不用先敲_host(string first, string[] args)
    {
        var plan = LauncherPlan.Parse(args);

        Assert.Equal(LauncherMode.Host, plan.Mode);
        Assert.Equal(args, plan.Arguments);
        Assert.Equal(first, plan.Arguments[0]);
    }

    [Fact]
    public void 每个后台服务命令都认识_不会落到未识别参数()
    {
        foreach (var command in new[] { "version", "--version", "-v", "doctor", "task", "credential", "sync", "status", "journal", "monitor", "audit", "ipc", "recover", "autostart" })
        {
            var plan = LauncherPlan.Parse([command]);

            Assert.Equal(LauncherMode.Host, plan.Mode);
        }
    }
}

/// <summary>
/// 托盘菜单的定义：两项，退出项在最后。
/// </summary>
public class BackgroundShellMenuTests
{
    [Fact]
    public void 菜单只有打开与退出两项()
    {
        var menu = BackgroundShell.CreateMenu();

        Assert.Equal(2, menu.Count);
        Assert.Equal(BackgroundShell.OpenWindowCommand, menu[0].Id);
        Assert.Equal(BackgroundShell.ExitCommand, menu[1].Id);
    }

    /// <summary>「打开主窗口」是默认动作（左键单击托盘图标就该开界面）。</summary>
    [Fact]
    public void 打开主窗口是默认动作()
    {
        var menu = BackgroundShell.CreateMenu();

        Assert.True(menu[0].IsDefault);
        Assert.False(menu[1].IsDefault);
    }

    /// <summary>退出项的文案要说清「退的是后台服务」，不是「关窗口」。</summary>
    [Fact]
    public void 退出项文案指向后台服务()
    {
        var menu = BackgroundShell.CreateMenu();

        Assert.Contains("后台服务", menu[1].Text, StringComparison.Ordinal);
    }

    /// <summary>托盘图标的名字要能让人认出这是哪个程序。</summary>
    [Fact]
    public void 显示名带_FileSync()
    {
        Assert.StartsWith("FileSync", BackgroundShell.DisplayName, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>ipc serve --tray</c> 必须是**合法参数**（否则启动器带它起服务会直接退 2）。
    /// </summary>
    [Fact]
    public void ipc_命令认识_tray_开关()
    {
        var parsed = CliOptions.Parse(["--tray", "--pipe", "X"], FileSync.Host.Ipc.IpcCommand.Spec);

        Assert.True(parsed.Ok);
        Assert.True(parsed.Has("tray"));
        Assert.Equal("X", parsed.Value("pipe"));
    }

    /// <summary>未知开关仍然是用法错误（别把参数面随便放开）。</summary>
    [Fact]
    public void ipc_命令不认得未知开关()
    {
        var parsed = CliOptions.Parse(["--nope"], FileSync.Host.Ipc.IpcCommand.Spec);

        Assert.False(parsed.Ok);
    }
}
