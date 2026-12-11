using System.Reflection;
using FileSync.Platform.Windows;

namespace FileSync.Host;

/// <summary>
/// Host 命令行入口。Host 负责生命周期、任务调度、CLI 与 IPC；
/// 阶段 0 只提供版本与运行环境自检命令。
/// </summary>
public static class CommandLine
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var command = args.Length > 0 ? args[0] : "help";

        switch (command)
        {
            case "--version":
            case "-v":
            case "version":
                output.WriteLine($"FileSync {ProductVersion()}");
                return 0;

            case "doctor":
                output.WriteLine($"平台: {WindowsPlatform.PlatformDescription}");
                output.WriteLine($"运行时: .NET {WindowsPlatform.RuntimeVersion}");
                output.WriteLine($"目标框架: net8.0");
                output.WriteLine($"模块: {string.Join(", ", ModuleNames)}");
                return 0;

            case "--help":
            case "-h":
            case "help":
                WriteUsage(output);
                return 0;

            default:
                error.WriteLine($"未知命令 '{command}'");
                WriteUsage(error);
                return 2;
        }
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("FileSync —— 低内存双目录双向同步工具");
        writer.WriteLine();
        writer.WriteLine("用法: filesync <命令>");
        writer.WriteLine();
        writer.WriteLine("  version   显示版本号");
        writer.WriteLine("  doctor    显示运行环境自检信息");
        writer.WriteLine("  help      显示本帮助");
    }

    private static string ProductVersion() =>
        typeof(CommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CommandLine).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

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
