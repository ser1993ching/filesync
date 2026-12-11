using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Experiments;

/// <summary>
/// 端点能力探测实验。产出可复现的结论报告，不修改任何同步数据。
/// </summary>
public static class EndpointProbeCommand
{
    public static int Run(string[] args, TextWriter output)
    {
        string? root = null;
        string? outputPath = null;
        string? server = null;
        string? share = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outputPath = args[++i];
                    break;
                case "--unc-server" when i + 1 < args.Length:
                    server = args[++i];
                    break;
                case "--unc-share" when i + 1 < args.Length:
                    share = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (server is not null)
        {
            if (share is null)
            {
                Console.Error.WriteLine("--unc-server 必须与 --unc-share 一起使用。");
                return 2;
            }

            root = BuildUncPath(server, share);
        }

        root ??= Path.Combine(Path.GetTempPath(), "filesync-experiments");

        var probe = new EndpointCapabilityProbe(root);
        var report = probe.Probe();

        var markdown = Render(report);

        if (outputPath is null)
        {
            output.Write(markdown);
            return 0;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(outputPath, markdown, new UTF8Encoding(false));
        output.WriteLine($"报告已写入: {Path.GetFullPath(outputPath)}");
        return 0;
    }

    private static string Render(EndpointCapabilityReport report)
    {
        var builder = new StringBuilder();
        var isRemote = report.Kind == EndpointKind.SmbUnc;

        builder.AppendLine(isRemote ? "# 实验结论：SMB/UNC 端点能力探测" : "# 实验结论：本地 NTFS 端点能力探测");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。");
        builder.AppendLine("> 本实验不改规范文档，只提供实现依据。");
        builder.AppendLine();
        builder.AppendLine($"- 探测时间：{report.ProbedAtUtc:O}");
        builder.AppendLine($"- 探测根目录：`{report.ProbeRoot}`");
        builder.AppendLine($"- 卷：`{report.VolumeRoot}`（名称 `{report.VolumeName}`，序列号 0x{report.VolumeSerialNumber:X8}）");
        builder.AppendLine($"- 文件系统：`{report.FileSystemType}`");
        builder.AppendLine($"- 端点类型：`{report.Kind}`");
        builder.AppendLine($"- 推导出的端点能力：`{report.Capabilities}`");
        builder.AppendLine();
        builder.AppendLine("## 探测结论");
        builder.AppendLine();
        builder.AppendLine("| 能力 | 结论 | 证据 | 对实现的影响 |");
        builder.AppendLine("|---|---|---|---|");

        foreach (var finding in report.Findings)
        {
            builder.AppendLine($"| {finding.Name} | {Support(finding.Support)} | {Escape(finding.Evidence)} | {Escape(finding.Conclusion)} |");
        }

        builder.AppendLine();
        builder.AppendLine("## 本阶段无法证明的事项");
        builder.AppendLine();
        foreach (var item in report.Unproven)
        {
            builder.AppendLine($"- {item}");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static string Support(CapabilitySupport support) => support switch
    {
        CapabilitySupport.Supported => "支持",
        CapabilitySupport.Partial => "部分支持",
        CapabilitySupport.Unsupported => "不支持",
        _ => "无结论",
    };

    private static string Escape(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);

    /// <summary>构造 UNC 路径。命令行里直接写 UNC 容易被 shell 转义破坏，所以拆成服务器与共享两个参数。</summary>
    private static string BuildUncPath(string server, string share) =>
        string.Concat(@"\\", server, @"\", share);
}
