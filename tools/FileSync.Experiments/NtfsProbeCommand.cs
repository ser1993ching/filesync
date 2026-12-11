using System.Text;
using FileSync.Platform.Windows.Ntfs;

namespace FileSync.Experiments;

/// <summary>
/// NTFS 侧能力探测实验。产出可复现的结论报告，不修改任何同步数据。
/// </summary>
public static class NtfsProbeCommand
{
    public static int Run(string[] args, TextWriter output)
    {
        string? root = null;
        string? outputPath = null;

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
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        root ??= Path.Combine(Path.GetTempPath(), "filesync-experiments");

        var probe = new NtfsCapabilityProbe(root);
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

    private static string Render(NtfsCapabilityReport report)
    {
        var builder = new StringBuilder();

        builder.AppendLine("# 实验结论：NTFS 侧能力探测");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。");
        builder.AppendLine("> 本实验不改规范文档，只提供实现依据。");
        builder.AppendLine();
        builder.AppendLine($"- 探测时间：{report.ProbedAtUtc:O}");
        builder.AppendLine($"- 探测根目录：`{report.ProbeRoot}`");
        builder.AppendLine($"- 卷：`{report.VolumeRoot}`（名称 `{report.VolumeName}`，序列号 0x{report.VolumeSerialNumber:X8}）");
        builder.AppendLine($"- 文件系统：`{report.FileSystemType}`");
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
}
