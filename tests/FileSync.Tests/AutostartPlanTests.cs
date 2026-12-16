using System.Xml.Linq;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 开机自启的注册物生成（T3.4 剩余项，产品口径：**可选、用户自定义**）。
///
/// 测三件事：
/// <list type="number">
/// <item>任务计划 XML 真的**结构合法**（能被 XML 解析、带 LogonTrigger 与 InteractiveToken）——
/// 用户复制走之后 <c>schtasks /Create /XML</c> 不该因为格式错而失败；</item>
/// <item>服务形态的**限制被真的说出来**（LocalSystem 读不到用户凭据 → 1326）；</item>
/// <item>命令行**转义正确**（路径带空格时不能拼成两个参数）。</item>
/// </list>
/// </summary>
public sealed class AutostartPlanTests
{
    private static AutostartPlan.Command SampleCommand() =>
        AutostartPlan.BuildServeCommand(
            @"C:\Program Files\FileSync\FileSync.Host.exe",
            @"C:\Users\me\AppData\Roaming\FileSync",
            "task-1");

    [Fact]
    public void 标准命令走_monitor_serve_并且带_data_root()
    {
        var command = SampleCommand();

        Assert.Equal(@"C:\Program Files\FileSync\FileSync.Host.exe", command.FileName);
        Assert.Contains("--data-root", command.Arguments);
        Assert.Contains("monitor", command.Arguments);
        Assert.Contains("serve", command.Arguments);
        Assert.Contains("--task-id", command.Arguments);
        Assert.Contains("task-1", command.Arguments);
    }

    [Fact]
    public void 自启一律用_serve_而不是裸_monitor()
    {
        // 自启场景没人看着：裸 monitor 崩了不会回来，必须 serve（崩溃重启）。
        var command = SampleCommand();

        Assert.Contains("serve", command.Arguments);

        // 且 serve 紧跟在 monitor 后面（子命令位置）。
        var index = command.Arguments.ToList().IndexOf("monitor");
        Assert.Equal("serve", command.Arguments[index + 1]);
    }

    [Fact]
    public void 带空格的路径会被引起来_不会拼成两个参数()
    {
        var line = SampleCommand().ToCommandLine();

        Assert.Contains("\"C:\\Program Files\\FileSync\\FileSync.Host.exe\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public void 不含空格的参数不加引号()
    {
        var command = new AutostartPlan.Command("host.exe", ["monitor", "serve"], @"C:\x");
        var line = command.ToCommandLine();

        Assert.Equal("host.exe monitor serve", line);
    }

    [Fact]
    public void 任务计划XML结构合法_能被解析()
    {
        var xml = AutostartPlan.BuildScheduledTaskXml(SampleCommand(), "FileSyncMonitor-task-1");

        // 不抛就是合法 XML（用户拿去 schtasks /Create /XML 时不能因为格式错而失败）。
        var document = XDocument.Parse(xml);

        Assert.Equal("Task", document.Root!.Name.LocalName);
        Assert.Equal(
            "http://schemas.microsoft.com/windows/2004/02/mit/task",
            document.Root.Name.NamespaceName);
    }

    [Fact]
    public void 任务计划用登录触发器_且在用户会话里跑()
    {
        var xml = AutostartPlan.BuildScheduledTaskXml(SampleCommand(), "n");

        // LogonTrigger = 用户登录后启动。
        Assert.Contains("<LogonTrigger>", xml, StringComparison.Ordinal);

        // InteractiveToken = 在**用户会话**里跑 → 能读到该用户的 SMB 凭据（T2.2）。
        // 换成 S4U / Password 就会落进另一个会话，凭据读不到。
        Assert.Contains("<LogonType>InteractiveToken</LogonType>", xml, StringComparison.Ordinal);

        // 不需要管理员。
        Assert.Contains("<RunLevel>LeastPrivilege</RunLevel>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务计划不设执行时长上限_常驻进程不该被到点杀掉()
    {
        var xml = AutostartPlan.BuildScheduledTaskXml(SampleCommand(), "n");

        // PT0S = 不限时长。默认 PT72H 会在三天后把常驻监控干掉 —— 这是最容易漏的一条。
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务计划允许电池供电运行_否则笔电上永远不同步()
    {
        var xml = AutostartPlan.BuildScheduledTaskXml(SampleCommand(), "n");

        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml, StringComparison.Ordinal);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务计划里允许按需启动_方便用户立刻试跑()
    {
        var xml = AutostartPlan.BuildScheduledTaskXml(SampleCommand(), "n");

        Assert.Contains("<AllowStartOnDemand>true</AllowStartOnDemand>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void 命令里有XML特殊字符时会被转义()
    {
        var command = new AutostartPlan.Command(
            @"C:\a&b\host.exe",
            ["monitor", "serve"],
            @"C:\a<b>");

        var xml = AutostartPlan.BuildScheduledTaskXml(command, "n");

        // 能解析就说明转义对了。
        var document = XDocument.Parse(xml);
        Assert.Contains("&amp;", xml, StringComparison.Ordinal);
        Assert.NotNull(document.Root);
    }

    [Fact]
    public void 服务形态必须把_localSystem_读不到用户凭据这条说出来()
    {
        var (line, caveats) = AutostartPlan.BuildServiceCreateCommand(SampleCommand(), "FileSyncMonitor-task-1");

        Assert.Contains("sc.exe create", line, StringComparison.Ordinal);
        Assert.Contains("FileSyncMonitor-task-1", line, StringComparison.Ordinal);

        // 这不是「可选的说明文字」，是返回值的一部分：不显示给用户，
        // 用户就会卡在「凭据管理器里明明有凭据，服务却一直 1326」。
        Assert.Contains(caveats, c => c.Contains("1326", StringComparison.Ordinal));
        Assert.Contains(caveats, c => c.Contains("LocalSystem", StringComparison.Ordinal));
    }

    [Fact]
    public void 服务形态提示改用计划任务()
    {
        var (_, caveats) = AutostartPlan.BuildServiceCreateCommand(SampleCommand(), "n");

        Assert.Contains(caveats, c => c.Contains("计划任务", StringComparison.Ordinal));
    }

    [Fact]
    public void 使用说明并列三种形态_并明确程序不会自己装()
    {
        var instructions = AutostartPlan.BuildInstructions(SampleCommand(), "task-1");

        Assert.Contains("可选", instructions, StringComparison.Ordinal);
        Assert.Contains("程序不会自己装", instructions, StringComparison.Ordinal);
        Assert.Contains("任务计划程序", instructions, StringComparison.Ordinal);
        Assert.Contains("启动文件夹", instructions, StringComparison.Ordinal);
        Assert.Contains("SCM 服务", instructions, StringComparison.Ordinal);

        // 撤销方式必须写出来（装了不知道怎么卸是最常见的遗留）。
        Assert.Contains("schtasks /Delete", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void 使用说明里的XML本身也合法()
    {
        var instructions = AutostartPlan.BuildInstructions(SampleCommand(), "task-1");

        // 说明里嵌了一段 XML：截出来单独解析，确认用户复制走的那段是对的。
        var start = instructions.IndexOf("<?xml", StringComparison.Ordinal);
        var end = instructions.IndexOf("</Task>", StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "使用说明里应当内嵌任务计划 XML。");

        var xml = instructions[start..(end + "</Task>".Length)];
        var document = XDocument.Parse(xml);

        Assert.Equal("Task", document.Root!.Name.LocalName);
    }

    [Fact]
    public void 启动文件夹路径指向用户_Startup()
    {
        var path = AutostartPlan.StartupFolderPath;

        Assert.Contains("Startup", path, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("System32", path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 参数为空时直接拒绝()
    {
        Assert.Throws<ArgumentException>(() => AutostartPlan.BuildServeCommand(string.Empty, "d", "t"));
        Assert.Throws<ArgumentException>(() => AutostartPlan.BuildServeCommand("h", string.Empty, "t"));
        Assert.Throws<ArgumentException>(() => AutostartPlan.BuildServeCommand("h", "d", string.Empty));
        Assert.Throws<ArgumentException>(() => AutostartPlan.BuildScheduledTaskXml(SampleCommand(), string.Empty));
        Assert.Throws<ArgumentException>(() => AutostartPlan.BuildServiceCreateCommand(SampleCommand(), string.Empty));
    }
}
