using System.Diagnostics;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Scan;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Experiments;

/// <summary>
/// 用**产品扫描器**（FileSync.Engine.Scan.Scanner）复测实验七的内存曲线。
///
/// 实验七 §6 的落地要求：「阶段 1 的扫描器落地后，用本实验的命令复测同一棵树，
/// 存活托管堆必须仍在 1 MB 量级」。
///
/// 与 `scan-memory` 的区别：
/// - `scan-memory` 是阶段 0 的原型（只计数，不落盘），用来证明「流式枚举 + 不累积条目」的形状；
/// - 本命令跑的是产品扫描器（枚举 → 有界排序 → 流式落盘为有序索引），测量的是真实实现的曲线。
///
/// 判据：文件数 100 倍时，存活托管堆不得按比例增长（实验七实测 1.02 倍）。
/// </summary>
public static class ProductionScanCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string root = string.Empty;
        string? state = null;
        var maxInMemory = 1024;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--state" when i + 1 < args.Length:
                    state = args[++i];
                    break;
                case "--max-in-memory" when i + 1 < args.Length:
                    maxInMemory = int.Parse(args[++i]);
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (root.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --root <目录>。");
            return 2;
        }

        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot))
        {
            Console.Error.WriteLine($"目录不存在：{fullRoot}");
            return 2;
        }

        // 状态目录必须在被扫描目录之外，否则扫描会把自己的索引当成用户文件。
        var stateRoot = state is null
            ? Path.Combine(Path.GetTempPath(), "filesync-scan-state-" + Guid.NewGuid().ToString("N"))
            : Path.GetFullPath(state);

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(fullRoot);
        var options = new ScanOptions
        {
            IndexDirectory = Path.Combine(stateRoot, "index"),
            SpillDirectory = Path.Combine(stateRoot, "spill"),
            MaxEntriesInMemory = maxInMemory,
        };

        var scanner = new Scanner(options);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baselineAllocated = GC.GetTotalAllocatedBytes(precise: false);
        var baselineLive = GC.GetTotalMemory(forceFullCollection: true);
        var process = Process.GetCurrentProcess();

        var started = Stopwatch.StartNew();
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None).ConfigureAwait(false);
        started.Stop();

        var live = GC.GetTotalMemory(forceFullCollection: true);
        var raw = GC.GetTotalMemory(forceFullCollection: false);
        process.Refresh();

        output.WriteLine("产品扫描器内存曲线复测（实验七 §6 落地要求）");
        output.WriteLine($"  根目录            : {fullRoot}");
        output.WriteLine($"  扫描器            : {result.Epoch.ScannerVersion}（{result.TraversalMode}）");
        output.WriteLine($"  观察条目          : {result.ObservedEntryCount}（文件 {result.ObservedFileCount}，目录 {result.ObservedDirectoryCount}）");
        output.WriteLine($"  观察字节          : {result.ObservedTotalBytes}");
        output.WriteLine($"  扫描完整性        : {(result.IsComplete ? "完整" : "不完整")}，失败目录 {result.FailedDirectoryCount}");
        output.WriteLine($"  过滤临时文件      : {result.TemporaryFileCount}");
        output.WriteLine($"  耗时              : {started.Elapsed.TotalSeconds:F1} 秒");
        output.WriteLine($"  索引落盘          : {result.IndexPath}");
        output.WriteLine($"  存活托管堆        : {live / 1024.0:F1} KB（扫描前 {baselineLive / 1024.0:F1} KB）");
        output.WriteLine($"  原始托管堆        : {raw / 1024.0:F1} KB");
        output.WriteLine($"  Working Set       : {process.WorkingSet64 / (1024.0 * 1024.0):F1} MB");
        output.WriteLine($"  Private Bytes     : {process.PrivateMemorySize64 / (1024.0 * 1024.0):F1} MB");
        output.WriteLine($"  本次累计分配      : {(GC.GetTotalAllocatedBytes(precise: false) - baselineAllocated) / (1024.0 * 1024.0):F1} MB");

        if (!result.IsComplete)
        {
            output.WriteLine("  警告：扫描不完整，该轮结果不得用于删除判定。");
        }

        return 0;
    }
}
