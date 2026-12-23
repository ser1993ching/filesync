using System.Reflection;
using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Host.Commands;
using FileSync.Host.Ipc;
using FileSync.Platform.Windows;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Host;

/// <summary>
/// Host 命令行入口。Host 负责生命周期、任务调度、CLI 与 IPC。
///
/// 命令面（T1.13）：
/// <list type="bullet">
/// <item><c>task add|list|remove</c>：任务定义（可序列化）的增删查；</item>
/// <item><c>sync --preview|--run</c>：预览（不写）/ 执行；</item>
/// <item><c>status</c>：只读状态（不碰端点，端点挂了也能用）；</item>
/// <item><c>recover</c>：启动恢复；</item>
/// <item><c>doctor</c> / <c>version</c> / <c>help</c>：环境自检与帮助。</item>
/// </list>
///
/// 全局选项：<c>--data-root &lt;目录&gt;</c>（任务清单与状态所在，默认 <c>%LOCALAPPDATA%\FileSync</c>）、
/// <c>--json</c>（机器可读输出）。
///
/// 退出码见 <see cref="ExitCodes"/>（对外契约，help 里也列了一张表）。
/// </summary>
public static class CommandLine
{
    /// <summary>同步入口（保持与原签名兼容）。</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error) =>
        Run(args, output, error, TextReader.Null);

    /// <summary>同步入口（带输入流；<c>credential set</c> 从这里读密钥）。</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error, TextReader input)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        return RunAsync(args, output, error, CancellationToken.None, input).GetAwaiter().GetResult();
    }

    /// <summary>异步入口。</summary>
    public static Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken ct) => RunAsync(args, output, error, ct, TextReader.Null);

    /// <summary>异步入口（带输入流）。</summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken ct,
        TextReader? input = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var (globalOptions, rest) = SplitGlobalOptions(args);

        if (globalOptions.Error is not null)
        {
            error.WriteLine($"错误[{ExitCodes.CodeName(ExitCodes.UsageError)}]：{globalOptions.Error}");
            return ExitCodes.UsageError;
        }

        var json = globalOptions.Json;

        if (rest.Count == 0)
        {
            WriteUsage(output);
            return ExitCodes.Success;
        }

        var command = rest[0];
        var tokens = rest.Skip(1).ToArray();

        switch (command)
        {
            case "--version":
            case "-v":
            case "version":
                if (json)
                {
                    output.WriteLine(JsonEnvelope.Success(
                        "version",
                        new JsonObject { ["version"] = ProductVersion() }));
                }
                else
                {
                    output.WriteLine($"FileSync {ProductVersion()}");
                }

                return ExitCodes.Success;

            case "doctor":
                return Doctor(output, error, json, globalOptions.DataRoot!, tokens);

            case "--help":
            case "-h":
            case "help":
                WriteUsage(output);
                return ExitCodes.Success;

            case "task":
                return TaskCommands.Run(CreateContext(output, error, json, globalOptions.DataRoot!, input), tokens);

            case "credential":
                return await CredentialCommand.RunAsync(
                        CreateContext(output, error, json, globalOptions.DataRoot!, input),
                        tokens,
                        ct)
                    .ConfigureAwait(false);

            case "sync":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "sync", tokens, ct)
                    .ConfigureAwait(false);

            case "status":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "status", tokens, ct)
                    .ConfigureAwait(false);

            case "journal":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "journal", tokens, ct)
                    .ConfigureAwait(false);

            case "failures":
                return FailureLedgerCommand.Run(CreateContext(output, error, json, globalOptions.DataRoot!, input), tokens);

            case "recycle":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "recycle", tokens, ct)
                    .ConfigureAwait(false);

            case "monitor":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "monitor", tokens, ct)
                    .ConfigureAwait(false);

            case "audit":
                // T2.6 剩余项：后台定时触发周期对账（audit daemon --task-id <id>）。
                return await AuditDaemonCommand.RunAsync(
                        CreateContext(output, error, json, globalOptions.DataRoot!),
                        tokens,
                        ct)
                    .ConfigureAwait(false);

            case "ipc":
                // T4.1：IPC 服务端（命名管道）。只加分支，不改动已有命令，
                // 因此不走 RunWithContextAsync 的 switch（那里每个命令一支，改它风险更大）。
                return await IpcCommand.RunAsync(
                        CreateContext(output, error, json, globalOptions.DataRoot!),
                        tokens,
                        ct)
                    .ConfigureAwait(false);

            case "recover":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "recover", tokens, ct)
                    .ConfigureAwait(false);

            case "autostart":
                // T3.4 剩余项：开机自启的注册物（**可选、用户自定义**，程序不自己装）。
                return AutostartCommand.Run(
                    CreateContext(output, error, json, globalOptions.DataRoot!),
                    tokens);

            default:
                error.WriteLine($"错误[{ExitCodes.CodeName(ExitCodes.UsageError)}]：未知命令 '{command}'");
                WriteUsage(error);
                return ExitCodes.UsageError;
        }
    }

    private static CliContext CreateContext(TextWriter output, TextWriter error, bool json, string dataRoot, TextReader? input = null) =>
        new(output, error, json, dataRoot, input ?? TextReader.Null);

    private static int RunWithContext(
        TextWriter output,
        TextWriter error,
        bool json,
        string dataRoot,
        string command,
        string[] tokens)
    {
        var context = CreateContext(output, error, json, dataRoot);

        return CommandOutput.Fail(context, command, ExitCodes.UsageError, $"未知命令 '{command}'。");
    }

    private static async Task<int> RunWithContextAsync(
        TextWriter output,
        TextWriter error,
        bool json,
        string dataRoot,
        string command,
        string[] tokens,
        CancellationToken ct)
    {
        var context = CreateContext(output, error, json, dataRoot);

        return command switch
        {
            "sync" => await SyncCommand.RunAsync(context, tokens, ct).ConfigureAwait(false),
            "status" => await StatusCommand.RunAsync(context, tokens, ct).ConfigureAwait(false),
            "recover" => await RecoverCommand.RunAsync(context, tokens, ct).ConfigureAwait(false),
            "journal" => await JournalCommand.RunAsync(context, tokens, ct).ConfigureAwait(false),
            "recycle" => await RecycleCommand.RunAsync(context, tokens, ct).ConfigureAwait(false),
            "monitor" => await MonitorCommand.RunAsync(context, tokens, ct).ConfigureAwait(false),
            _ => CommandOutput.Fail(context, command, ExitCodes.UsageError, $"未知命令 '{command}'。"),
        };
    }

    private static int Doctor(TextWriter output, TextWriter error, bool json, string dataRoot, string[] tokens)
    {
        string? probeRoot = null;

        for (var i = 0; i < tokens.Length; i++)
        {
            switch (tokens[i])
            {
                case "--probe" when i + 1 < tokens.Length:
                    probeRoot = tokens[++i];
                    break;

                default:
                    error.WriteLine($"错误[{ExitCodes.CodeName(ExitCodes.UsageError)}]：doctor 不支持选项 '{tokens[i]}'（可用：--probe <目录>）");
                    return ExitCodes.UsageError;
            }
        }

        var targetFramework = TargetFramework();

        JsonArray? policyRows = null;
        string? probeError = null;

        if (probeRoot is not null)
        {
            policyRows = DescribeCapabilityPolicy(probeRoot, dataRoot, out probeError);
        }

        if (policyRows is null && probeError is not null)
        {
            error.WriteLine($"错误[{ExitCodes.CodeName(ExitCodes.EndpointUnavailable)}]：{probeError}");
            return ExitCodes.EndpointUnavailable;
        }

        if (json)
        {
            var result = new JsonObject
            {
                ["platform"] = WindowsPlatform.PlatformDescription,
                ["runtime"] = WindowsPlatform.RuntimeVersion,
                ["targetFramework"] = targetFramework,
                ["modules"] = JsonEnvelope.ToArray(ModuleNames),
            };

            if (policyRows is not null)
            {
                result["capabilities"] = policyRows;
            }

            output.WriteLine(JsonEnvelope.Success("doctor", result));
            return ExitCodes.Success;
        }

        output.WriteLine($"平台: {WindowsPlatform.PlatformDescription}");
        output.WriteLine($"运行时: .NET {WindowsPlatform.RuntimeVersion}");
        output.WriteLine($"目标框架: {targetFramework}");
        output.WriteLine($"模块: {string.Join(", ", ModuleNames)}");

        if (policyRows is not null)
        {
            WriteCapabilityPolicy(output, probeRoot!, policyRows);
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// 探测一个路径并把「能力 → 允许/降级/拒绝」表算出来（T2.1）。
    ///
    /// 探测会在该路径下写临时文件并删掉（现有探针的契约），所以它是**显式选项**，不默认执行。
    /// 任务数据目录取 <c>&lt;data-root&gt;/probe</c>：真实任务的数据目录也落在同卷，
    /// 用空值会让回收区相关结论失真（全部显示为拒绝）。
    /// </summary>
    private static JsonArray? DescribeCapabilityPolicy(string probeRoot, string dataRoot, out string? error)
    {
        error = null;

        try
        {
            var stateRoot = Path.Combine(dataRoot, "probe");
            var endpoint = WindowsFileSystemEndpoint.CreateProbed(
                probeRoot,
                resolveFileIds: false,
                stateRootPath: stateRoot);

            var policy = new CapabilityPolicy(endpoint.Descriptor);
            var rows = new JsonArray();

            foreach (var decision in policy.Describe())
            {
                rows.AddNode(new JsonObject
                {
                    ["behavior"] = decision.Behavior.ToString(),
                    ["verdict"] = decision.Verdict.ToString(),
                    ["missing"] = decision.Missing.ToString(),
                    ["reason"] = decision.Reason,
                });
            }

            return rows;
        }
        catch (EndpointException ex)
        {
            error = $"能力探测失败：{ex.Message}";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = $"能力探测失败：{ex.Message}";
            return null;
        }
    }

    private static void WriteCapabilityPolicy(TextWriter output, string probeRoot, JsonArray rows)
    {
        output.WriteLine();
        output.WriteLine($"能力 → 行为表（{probeRoot}）：");
        output.WriteLine("  行为  结论  说明");

        foreach (var row in rows)
        {
            var behavior = row!["behavior"]!.GetValue<string>();
            var verdict = row["verdict"]!.GetValue<string>();
            var reason = row["reason"]!.GetValue<string>();
            output.WriteLine($"  {behavior}  {verdict}  {reason}");
        }

        output.WriteLine();
        output.WriteLine("  结论含义：Allowed = 按最强语义做；Degraded = 只能弱语义且不得对外宣称强语义；Refused = 不做。");
    }

    /// <summary>
    /// 取本程序集的目标框架。
    ///
    /// 不用硬编码字符串：迁移过 .NET 8 → .NET 11，硬编码的版本号会悄悄过期
    /// （<c>doctor</c> 曾经一直显示 <c>net8.0</c>，就是迁移时漏改的）。
    /// </summary>
    private static string TargetFramework()
    {
        var attribute = typeof(CommandLine).Assembly
            .GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>();

        var frameworkName = attribute?.FrameworkName;

        if (string.IsNullOrEmpty(frameworkName))
        {
            return "未知";
        }

        // ".NETCoreApp,Version=v11.0" → "net11.0"
        const string marker = "Version=v";
        var index = frameworkName.IndexOf(marker, StringComparison.Ordinal);

        if (index < 0)
        {
            return frameworkName;
        }

        var version = frameworkName[(index + marker.Length)..].TrimEnd(']');
        return $"net{version}";
    }

    /// <summary>拆出全局选项（<c>--data-root</c> / <c>--json</c>），剩下的才是命令与命令自己的参数。</summary>
    private static (GlobalOptions Options, List<string> Remaining) SplitGlobalOptions(string[] args)
    {
        var options = new GlobalOptions();
        var rest = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];

            if (token == "--json")
            {
                options.Json = true;
                continue;
            }

            if (token == "--data-root")
            {
                if (i + 1 >= args.Length)
                {
                    options.Error = "选项 '--data-root' 缺少取值。";
                    return (options, rest);
                }

                options.DataRoot = args[++i];
                continue;
            }

            rest.Add(token);
        }

        options.DataRoot ??= DefaultDataRoot();
        return (options, rest);
    }

    /// <summary>默认数据根目录（任务清单与各任务状态都落在这里）。</summary>
    private static string DefaultDataRoot()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, "FileSync");
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("FileSync —— 低内存双目录双向同步工具");
        writer.WriteLine();
        writer.WriteLine("用法: filesync [--data-root <目录>] [--json] <命令> [选项]");
        writer.WriteLine();
        writer.WriteLine("全局选项:");
        writer.WriteLine("  --data-root <目录>   任务清单与任务状态的根目录（默认 %LOCALAPPDATA%\\FileSync）");
        writer.WriteLine("  --json               输出机器可读 JSON（稳定字段在 result，易变内容在 diagnostics）");
        writer.WriteLine();
        writer.WriteLine("命令:");
        writer.WriteLine("  task add    --name <名> --root-a <目录> --root-b <目录> [--task-id <id>]");
        writer.WriteLine("              [--direction two-way|one-way-to-a|one-way-to-b]");
        writer.WriteLine("              [--conflict keep-both|prefer-newer|prefer-older|manual]");
        writer.WriteLine("              [--recycle-a recycle|permanent] [--recycle-b recycle|permanent]");
        writer.WriteLine("              [--i-accept-unrecoverable-deletes] [--concurrency <n>]");
        writer.WriteLine("              [--state-root-a <目录>] [--state-root-b <目录>]  该侧数据目录（回收区落点，须与 root 同卷）");
        writer.WriteLine("              [--recycle-max-mb-a <MB>] [--recycle-max-mb-b <MB>]  该侧回收区字节上限（默认 2048 MB = 2 GB；0 = 不限）");
        writer.WriteLine("              [--recycle-days-a <n>] [--recycle-days-b <n>]  该侧回收区保留天数（默认 120；0 = 不按时间清）");
        writer.WriteLine("              [--recycle-max-entries-a <n>] [--recycle-max-entries-b <n>]  该侧回收区单轮最多清几条（默认 1000）");
        writer.WriteLine("              [--audit-interval 24h] [--audit-max-runs <n>]  周期对账（默认关闭，写进任务定义）");
        writer.WriteLine("              [--credential <共享路径>]  用凭据管理器里的凭据访问远端（只存目标名，不存密钥）");
        writer.WriteLine("              [--lease]  多客户端任务租约（抢不到 lease.json 的客户端整轮不启动；需两侧端点支持可靠租约）");
        writer.WriteLine("  task list");
        writer.WriteLine("  task remove --task-id <id>");
        writer.WriteLine("  credential set --endpoint <共享路径> --user <用户名> --password-stdin");
        writer.WriteLine("              密钥只从标准输入读（读一行）；存进 Windows 凭据管理器，不进配置与日志");
        writer.WriteLine("  credential list");
        writer.WriteLine("  credential remove --endpoint <共享路径>");
        writer.WriteLine("  journal     --task-id <id> --compact [--if-larger-than 64MB] [--side a|b]");
        writer.WriteLine("              压缩 journal（丢弃已完成操作的过程记录；--if-larger-than 是使用者的跳过条件，");
        writer.WriteLine("              不是自动阈值：低于它就不压。--side 压该侧端点数据目录下那一份，未配置退 3）");
        writer.WriteLine("  sync        --task-id <id> --preview | --run [--confirm-empty-side] [--i-confirm-delete-fuse]");
        writer.WriteLine("              [--audit-interval 24h] [--audit-max-runs <n>]  周期对账（默认关闭）");
        writer.WriteLine("              优先级：命令行显式给 > 任务定义 > 不启用；到期强制全量那轮写 reports/audit-<UTC>.md");
        writer.WriteLine("              --i-confirm-delete-fuse：放行删除熔断（比例/绝对数），**必须先 --preview 看过清单**；");
        writer.WriteLine("                只跳过熔断，两侧可用性/扫描完整性/路径保护仍然生效；放行会写进结果与审计报告");
        writer.WriteLine("  status      --task-id <id>");
        writer.WriteLine("  monitor     --task-id <id> [--interval 15m] [--poll-interval 1s] [--max-rounds <n>]");
        writer.WriteLine("              持续监控：本地卷 FSW 变化提示 → 置脏 → 下一轮强制全量对账；");
        writer.WriteLine("              周期轮次是最终一致性的兜底（--interval 0 = 只在有变化时跑）；");
        writer.WriteLine("              恢复未收敛时拒绝启动（退出码 5）；远端事件提示待 T3.3");
        writer.WriteLine("  audit daemon --task-id <id> [--interval 1m] [--max-cycles <n>] [--dry-run]");
        writer.WriteLine("              后台定时触发周期对账：按任务定义的 audit-interval 判定到期并跑一轮 sync；");
        writer.WriteLine("              判定与 status 同一份实现（AuditSchedule.Decide）；--dry-run 只判定不执行");
        writer.WriteLine("  monitor serve --task-id <id> [--max-restarts <n>] [--log-path <文件>]");
        writer.WriteLine("              [--log-max-bytes 8388608] [--log-max-files 5] [--interval/--poll-interval/--max-rounds 透传]");
        writer.WriteLine("              监控的常驻形态：把 monitor 当子进程拉起，崩了按退出码决定是否重启");
        writer.WriteLine("              （0/2/3/5 不重启， 4/6 与崩溃重启）；日志按大小轮转，磁盘上限可算");
        writer.WriteLine("  autostart show --task-id <id> [--form scheduled-task|service|startup]");
        writer.WriteLine("              开机自启的**注册物**（可选、用户自定义）：打印任务计划 XML / 启动文件夹 / sc 命令行；");
        writer.WriteLine("              本命令**不装任何东西**，接不接、怎么接由用户自己决定");
        writer.WriteLine("  recover     --task-id <id>");
        writer.WriteLine("  recycle     list --task-id <id> [--side a|b] [--offset <n>] [--limit <n>]");
        writer.WriteLine("              restore --task-id <id> --side a|b --path <回收区路径> --to <相对同步 root 的路径>");
        writer.WriteLine("              回收区查看（只读）与单条还原；搬移走引擎同一段端点原语，**目标已存在一律拒绝**，");
        writer.WriteLine("              源文件仍在回收区原处（退出码 5）；回收区未记原相对路径，--to 必须你自己给");
        writer.WriteLine("  failures    list --task-id <id> | clear --task-id <id> (--key <键> | --all)");
        writer.WriteLine("              连续永久失败台账（连续 3 次永久失败 → 降级为需人工处理、不再进计划）；");
        writer.WriteLine("              clear 只改台账，不跑同步：清完请用 'sync --preview' 确认那条路径真的好了");
        writer.WriteLine("  ipc serve   [--pipe <名>] [--tray]  命名管道 IPC 服务端（UI 专用）：请求/应答各一行 JSON，");
        writer.WriteLine("              支持 ListTasks / GetTaskStatus / Shutdown，单页上限 100 条；Ctrl+C 退出");
        writer.WriteLine("              --tray：额外挂系统托盘图标（右键「打开主窗口 / 退出后台服务」，退出是干净收尾）");
        writer.WriteLine("  doctor      [--probe <目录>]  环境自检；带 --probe 时额外输出「能力 → 允许/降级/拒绝」表");
        writer.WriteLine("  version     显示版本号");
        writer.WriteLine("  help        显示本帮助");
        writer.WriteLine();
        writer.WriteLine("退出码:");
        writer.WriteLine($"  {ExitCodes.Success}  成功");
        writer.WriteLine($"  {ExitCodes.UsageError}  用法错误（未知命令/未知选项/缺参数/传了尚未实现的输入）");
        writer.WriteLine($"  {ExitCodes.ConfigurationInvalid}  配置校验失败（任务不存在/路径非法/目录重叠）");
        writer.WriteLine($"  {ExitCodes.SyncFailed}  同步执行失败（有失败项，或扫描不完整未推进基线）");
        writer.WriteLine($"  {ExitCodes.ManualInterventionRequired}  需人工处理（恢复未收敛/删除熔断，未替你做破坏性动作）");
        writer.WriteLine($"  {ExitCodes.EndpointUnavailable}  端点或环境不可用（NAS 掉线、权限不足、目录不可写）");
    }

    private static string ProductVersion() =>
        typeof(CommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CommandLine).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    private sealed class GlobalOptions
    {
        public bool Json { get; set; }

        public string? DataRoot { get; set; }

        public string? Error { get; set; }
    }

    private static readonly string[] ModuleNames =
    [
        "FileSync.Abstractions",
        "FileSync.Core",
        "FileSync.Storage",
        "FileSync.Platform.Windows",
        "FileSync.Engine",
        "FileSync.Host",
        "FileSync.Ui",
    ];
}
