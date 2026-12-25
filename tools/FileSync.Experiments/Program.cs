using FileSync.Experiments.Memory;

namespace FileSync.Experiments;

/// <summary>
/// 阶段 0 技术验证实验驱动。各实验只做观测并产出结论，不写入任何同步状态。
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            WriteUsage(Console.Out);
            return 2;
        }

        var command = args[0];
        var rest = args[1..];

        return command switch
        {
            "endpoint" => EndpointProbeCommand.Run(rest, Console.Out),
            "smb-fault" => await SmbFaultCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "scan-memory" => ScanMemoryCommand.Run(rest, Console.Out),
            "scan" => await ProductionScanCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "memory-acceptance" => await MemoryAcceptanceCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "memory-acceptance-worker" => await MemoryAcceptanceCommand.RunWorkerAsync(rest, Console.Out).ConfigureAwait(false),
            "memory-profile" => await MemoryProfileCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "memory-profile-worker" => await MemoryProfileCommand.RunWorkerAsync(rest, Console.Out).ConfigureAwait(false),
            "journal-cost" => await JournalCostCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "cli-profile" => await CliProfileCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "plan-alloc" => await PlanAllocCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "memory-gate" => await Memory.MemoryGateCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "memory-gate-worker" => await Memory.MemoryGateCommand.RunWorkerAsync(rest).ConfigureAwait(false),
            "lease-race" => await LeaseRaceCommand.Run(rest, Console.Out).ConfigureAwait(false),
            "lease-worker" => LeaseRaceCommand.RunWorker(rest, Console.Out),
            "lease-file" => await LeaseFileCommand.Run(rest, Console.Out).ConfigureAwait(false),
            "lease-file-worker" => await LeaseFileCommand.RunWorker(rest).ConfigureAwait(false),
            "commit-recovery" => await CommitRecoveryCommand.Run(rest, Console.Out).ConfigureAwait(false),
            "commit-worker" => await CommitRecoveryCommand.RunWorker(rest, Console.Out).ConfigureAwait(false),
            "journal" => await JournalFaultCommand.RunAsync(rest, Console.Out).ConfigureAwait(false),
            "journal-crash-worker" => await JournalCrashWorker.Run(rest).ConfigureAwait(false),
            "--help" or "-h" or "help" => Help(Console.Out),
            _ => Unknown(command),
        };
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知实验命令 '{command}'");
        WriteUsage(Console.Error);
        return 2;
    }

    private static int Help(TextWriter writer)
    {
        WriteUsage(writer);
        return 0;
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("FileSync 阶段 0 技术验证实验");
        writer.WriteLine();
        writer.WriteLine("用法: filesync-experiments <实验> [选项]");
        writer.WriteLine();
        writer.WriteLine("实验:");
        writer.WriteLine("  endpoint --root <路径> [--out <文件>]  端点能力探测（本地或 UNC）");
        writer.WriteLine("  smb-fault --unc-server <主机> --unc-share <共享>  SMB 断线/重连/权限变化/凭据失效");
        writer.WriteLine("  scan-memory --root <目录> --files <N[,N...]>     大规模流式扫描与内存曲线");
        writer.WriteLine("  scan --root <目录> [--state <目录>]            用产品扫描器复测内存曲线");
        writer.WriteLine("  memory-acceptance --root <目录> --files <N[,N...]>   低内存验收（独立进程测量引擎）");
        writer.WriteLine("  memory-acceptance-worker --spec <文件>           低内存验收的测量进程（由父进程派发）");
        writer.WriteLine("  memory-profile --root <目录> [--files N] [--rounds R] 分阶段内存剖析（定位峰值涨在哪个阶段）");
        writer.WriteLine("  memory-profile-worker --spec <文件>          分阶段剖析的测量进程（由父进程派发）");
        writer.WriteLine("  journal-cost --root <目录>                 启动阶段成本拆解（journal 相关动作逐项计时）");
        writer.WriteLine("  cli-profile --exe <Host.exe> --data-root <目录> --task-id <任务>   进程外 CLI 内存剖析（50 ms 采样 WS/Private）");
        writer.WriteLine("  plan-alloc --plan <计划文件> [--index <扫描索引>]  状态文件读回的分配单价");
        writer.WriteLine("  commit-recovery --root <目录> [--mode atomic|degraded]  提交协议崩溃注入与恢复");
        writer.WriteLine("  lease-file --root <目录> | --unc-server <主机> --unc-share <共享>");
        writer.WriteLine("                                             产品租约实现的真机验收（并发抢占 / 过期接管 / 锁互斥）");
        writer.WriteLine("  lease-race --root <目录> | --unc-server <主机> --unc-share <共享>  租约并发抢占（阶段 0 探针）");
        writer.WriteLine("  journal --root <路径> [--out <文件>]  Journal 半写与崩溃恢复");
    }
}
