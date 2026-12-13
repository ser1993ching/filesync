using System.Reflection;
using System.Text.Json.Nodes;
using FileSync.Host.Commands;
using FileSync.Platform.Windows;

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
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        return RunAsync(args, output, error, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>异步入口。</summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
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
                return Doctor(output, error, json);

            case "--help":
            case "-h":
            case "help":
                WriteUsage(output);
                return ExitCodes.Success;

            case "task":
                return TaskCommands.Run(CreateContext(output, error, json, globalOptions.DataRoot!), tokens);

            case "sync":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "sync", tokens, ct)
                    .ConfigureAwait(false);

            case "status":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "status", tokens, ct)
                    .ConfigureAwait(false);

            case "recover":
                return await RunWithContextAsync(output, error, json, globalOptions.DataRoot!, "recover", tokens, ct)
                    .ConfigureAwait(false);

            default:
                error.WriteLine($"错误[{ExitCodes.CodeName(ExitCodes.UsageError)}]：未知命令 '{command}'");
                WriteUsage(error);
                return ExitCodes.UsageError;
        }
    }

    private static CliContext CreateContext(TextWriter output, TextWriter error, bool json, string dataRoot) =>
        new(output, error, json, dataRoot);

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
            _ => CommandOutput.Fail(context, command, ExitCodes.UsageError, $"未知命令 '{command}'。"),
        };
    }

    private static int Doctor(TextWriter output, TextWriter error, bool json)
    {
        var targetFramework = TargetFramework();

        if (json)
        {
            output.WriteLine(JsonEnvelope.Success(
                "doctor",
                new JsonObject
                {
                    ["platform"] = WindowsPlatform.PlatformDescription,
                    ["runtime"] = WindowsPlatform.RuntimeVersion,
                    ["targetFramework"] = targetFramework,
                    ["modules"] = JsonEnvelope.ToArray(ModuleNames),
                }));
            return ExitCodes.Success;
        }

        output.WriteLine($"平台: {WindowsPlatform.PlatformDescription}");
        output.WriteLine($"运行时: .NET {WindowsPlatform.RuntimeVersion}");
        output.WriteLine($"目标框架: {targetFramework}");
        output.WriteLine($"模块: {string.Join(", ", ModuleNames)}");
        return ExitCodes.Success;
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
        writer.WriteLine("              [--conflict keep-both|prefer-newer|prefer-older|manual] [--no-recycle] [--concurrency <n>]");
        writer.WriteLine("  task list");
        writer.WriteLine("  task remove --task-id <id>");
        writer.WriteLine("  sync        --task-id <id> --preview | --run");
        writer.WriteLine("  status      --task-id <id>");
        writer.WriteLine("  recover     --task-id <id>");
        writer.WriteLine("  doctor      显示运行环境自检信息");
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
