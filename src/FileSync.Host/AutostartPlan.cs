using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace FileSync.Host;

/// <summary>
/// 开机自启的**注册物生成**（T3.4 剩余项的最后一块，产品口径：**可选、用户自定义**）。
///
/// ## 为什么这里只「生成」而不「安装」
///
/// 产品口径是「开机自启为可选项，用户可自定义」。这句话决定了三件事：
///
/// <list type="number">
/// <item><b>默认不装</b>：程序绝不偷偷往系统里塞服务或计划任务。用户没要求就没有。</item>
/// <item><b>形态由用户选</b>：Windows 任务计划程序 / SCM 服务 / 启动文件夹快捷方式，
/// 三者对用户可见行为完全不同（谁来跑、什么身份、能不能在锁屏时跑、卸载怎么清）。
/// 由程序替用户「选一个最好的」= 替用户做了他不知道自己在做的决定。</item>
/// <item><b>可检查、可复制、可撤销</b>：所以产出的是**文本**（XML / 命令行 / 快捷方式目标），
/// 用户能先读再决定要不要接上去，也能自己删。</item>
/// </list>
///
/// 因此本类型只做纯字符串与纯数据：给定「要跑什么」，产出「三种形态各自的注册物」。
/// 它**不**调用 <c>schtasks</c>、**不**调用 SCM、**不**写注册表 ——
/// 那些动作留成用户自己的一条命令，或者将来一张明确的「安装器」卡（T5.4）。
///
/// ## 一个必须说清的坑：**服务身份跑不了 SMB 凭据**
///
/// T2.2 的凭据走 **Windows 凭据管理器**，那是**按用户**存的。
/// 装成 `LocalSystem` 服务后，进程在另一个账户里，读不到用户的凭据 →
/// 连 NAS 会直接 1326（登录失败），而用户在凭据管理器里明明看得见那条凭据。
/// 这是「看起来配好了、其实用不了」的典型。
/// 所以 <see cref="AutostartForm.Service"/> 的产物里**明确写出这个限制**，
/// 并且推荐用「计划任务 + 用户已登录」或「计划任务 + 存密码 + 特定用户」。
/// </summary>
public static class AutostartPlan
{
    /// <summary>自启形态。</summary>
    public enum AutostartForm
    {
        /// <summary>Windows 任务计划程序（推荐）。</summary>
        ScheduledTask,

        /// <summary>SCM 服务（<c>sc create</c>）。</summary>
        Service,

        /// <summary>启动文件夹快捷方式。</summary>
        StartupShortcut,
    }

    /// <summary>一次自启运行要执行的东西。</summary>
    /// <param name="FileName">可执行文件（通常是 <c>FileSync.Host.exe</c>）。</param>
    /// <param name="Arguments">参数（含 <c>--data-root</c>，必须带 —— 不带会认错任务）。</param>
    /// <param name="WorkingDirectory">工作目录。</param>
    public sealed record Command(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory)
    {
        /// <summary>拼成一行命令行（带引号转义），给 <c>schtasks /TR</c> 与 <c>sc binPath</c> 用。</summary>
        public string ToCommandLine()
        {
            var builder = new StringBuilder();
            builder.Append(Quote(FileName));

            foreach (var argument in Arguments)
            {
                builder.Append(' ').Append(Quote(argument));
            }

            return builder.ToString();
        }

        /// <summary>JSON 数组形态（任务计划的 XML 用不到，但报告里给人看）。</summary>
        public JsonArray ToJsonArray()
        {
            var array = new JsonArray();
            array.AddValue(FileName);

            foreach (var argument in Arguments)
            {
                array.AddValue(argument);
            }

            return array;
        }

        private static string Quote(string text)
        {
            // Windows 命令行转义：含空格或引号才需要引起来。
            if (text.Length > 0
                && !text.Contains(' ', StringComparison.Ordinal)
                && !text.Contains('\t', StringComparison.Ordinal)
                && !text.Contains('"', StringComparison.Ordinal))
            {
                return text;
            }

            return "\"" + text.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        }
    }

    /// <summary>
    /// 生成「让某个任务常驻监控」的标准命令。
    ///
    /// 一律走 <c>monitor serve</c>（崩溃重启 + 日志轮转），而不是裸 <c>monitor</c>：
    /// 自启场景下没人看着，进程崩了必须自己能回来。
    /// </summary>
    /// <param name="hostExecutable">Host 可执行文件全路径。</param>
    /// <param name="dataRoot">全局数据根（**必须**传，否则子进程会认默认数据根）。</param>
    /// <param name="taskId">任务 id。</param>
    public static Command BuildServeCommand(string hostExecutable, string dataRoot, string taskId)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostExecutable);
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        return new Command(
            hostExecutable,
            ["--data-root", dataRoot, "monitor", "serve", "--task-id", taskId],
            Path.GetDirectoryName(hostExecutable) ?? AppContext.BaseDirectory);
    }

    /// <summary>生成任务计划的 XML（可直接 <c>schtasks /Create /XML</c> 导入）。</summary>
    /// <param name="command">要执行的命令。</param>
    /// <param name="taskName">注册到任务计划里的名字（用户可自定义）。</param>
    /// <param name="runAsUser">以哪个用户身份跑（空 = 当前用户，交互式登录时跑）。</param>
    public static string BuildScheduledTaskXml(Command command, string taskName, string? runAsUser = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(taskName);

        var user = string.IsNullOrWhiteSpace(runAsUser) ? Environment.UserName : runAsUser;
        var escaped = System.Security.SecurityElement.Escape(command.ToCommandLine()) ?? string.Empty;
        var escapedWorkDir = System.Security.SecurityElement.Escape(command.WorkingDirectory) ?? string.Empty;
        var escapedUser = System.Security.SecurityElement.Escape(user) ?? string.Empty;

        // 关键选择：LogonType = InteractiveToken → 用户登录后才跑，进程在**用户会话**里，
        // 因此能读到该用户的 Windows 凭据（T2.2 的 SMB 凭据就是这么存的）。
        // 它不会在「无人登录」时跑 —— 这是有意的：宁可用户登录后才开始同步，
        // 也不要一个读不到凭据、每轮都 1326 的服务。
        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>FileSync 常驻监控（monitor serve）：崩溃自动重启 + 日志按大小轮转。</Description>
                <URI>\{escapedUser}\{System.Security.SecurityElement.Escape(taskName) ?? string.Empty}</URI>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escapedUser}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escapedUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>99</Count>
                </RestartOnFailure>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escaped}</Command>
                  <WorkingDirectory>{escapedWorkDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """);
    }

    /// <summary>
    /// 生成 <c>sc create</c> 的命令行，并**同时**返回它的已知限制。
    ///
    /// 限制不是可选的说明文字，是返回值的一部分：调用方必须把它显示给用户，
    /// 否则用户会得到「凭据管理器里明明有条凭据，服务却一直 1326」这种最难查的状态。
    /// </summary>
    public static (string CommandLine, IReadOnlyList<string> Caveats) BuildServiceCreateCommand(
        Command command,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(serviceName);

        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"sc.exe create {serviceName} binPath= \"{command.ToCommandLine()}\" "
            + $"start= auto DisplayName= \"FileSync 监控（{serviceName}）\"");

        string[] caveats =
        [
            "服务默认以 LocalSystem 运行；T2.2 的 SMB 凭据存在**用户**的凭据管理器里，"
            + "LocalSystem 读不到 —— 连 NAS 会一直 1326（登录失败），而凭据管理器里那条看起来完全正常。",
            "若确需服务形态，把凭据改存到服务账户下（或用服务账户自己跑一次 credential set），"
            + "否则请改用计划任务（InteractiveToken），它在用户会话里跑、能读到用户凭据。",
            "服务形态下没有交互桌面，UI 无法从服务里拉起；UI 要另起。",
        ];

        return (line, caveats);
    }

    /// <summary>
    /// 启动文件夹快捷方式的落点（用户可把 <c>FileSync.Host.exe</c> 的快捷方式放进去）。
    ///
    /// 这一形态最简单也最不可管理：没有自动重启、没有运行记录、卸载时不会被清掉。
    /// 但要「开机就有一个黑窗口在跑」，它是最直白的做法，所以照样给出来。
    /// </summary>
    public static string StartupFolderPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft",
            "Windows",
            "Start Menu",
            "Programs",
            "Startup");

    /// <summary>生成一份完整的使用说明（三种形态并列，用户自己选）。</summary>
    public static string BuildInstructions(Command command, string taskId)
    {
        ArgumentNullException.ThrowIfNull(command);

        var (serviceLine, caveats) = BuildServiceCreateCommand(command, $"FileSyncMonitor-{taskId}");
        var xml = BuildScheduledTaskXml(command, $"FileSyncMonitor-{taskId}");
        var xmlPath = Path.Combine(Path.GetTempPath(), $"FileSyncMonitor-{taskId}.xml");
        var caveatLines = string.Join(
            Environment.NewLine,
            caveats.Select(c => "  - " + c));

        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            FileSync 常驻监控的开机自启（**可选**，程序不会自己装）

            要执行的命令：
              {command.ToCommandLine()}

            形态一：Windows 任务计划程序（推荐）
              理由：在**用户会话**里跑，能读到该用户的 SMB 凭据（T2.2）；
                    用户登录后自动起；挂掉后任务计划自己会重试。
              步骤：
                1) 把下面这段存成 {xmlPath}（UTF-16 编码）
                2) 管理员还是普通用户都行（InteractiveToken 不需要管理员）：
                     schtasks /Create /XML "{xmlPath}" /TN "FileSyncMonitor-{taskId}"
                3) 立刻试跑一次：schtasks /Run /TN "FileSyncMonitor-{taskId}"
                4) 不想要了：schtasks /Delete /TN "FileSyncMonitor-{taskId}" /F

              XML 内容：
            {xml}

            形态二：启动文件夹快捷方式（最直白，但不会自动重启）
              把快捷方式放到：{StartupFolderPath}
              目标填：{command.ToCommandLine()}
              限制：monitor serve 自己会重启崩溃的子进程，但**快捷方式本身**不会被系统重建；
                    也没有运行记录。适合「先跑起来看看」。

            形态三：SCM 服务（**不建议**，除非你清楚下面的限制）
              {serviceLine}
            限制：
            {caveatLines}

            查看日志：
              monitor serve 的日志默认落在 <任务状态目录>/logs/monitor.log，
              按大小轮转（默认 8 MB × 6 个文件），磁盘占用有硬上限。
            """);
    }
}
