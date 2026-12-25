using System.Globalization;
using FileSync.Engine.Plan;
using FileSync.Storage.Index;

namespace FileSync.Experiments.Memory;

/// <summary>
/// 状态文件读回的分配单价（内存方案 v3 的 P0-3 实验 E2）。
///
/// ### 为什么需要它
///
/// CLI 的稳态峰值比引擎进程内高出 25–30 MB，而峰值只发生在**有历史状态**的轮次
/// （无历史首轮 36.1 MB，第二轮 108.6 MB）。这说明尖峰来自「读上一轮留下的状态文件」。
/// 状态目录里有两类文件会在每轮被整份读回：
/// <list type="bullet">
/// <item>同步计划 <c>plans/plan-*.plan</c> —— <c>PlanReader.ReadItemsAsync</c>；</item>
/// <item>扫描索引 <c>scans/&lt;侧&gt;/scan-*.idx</c> —— <c>ScanIndexReader.ReadEntriesAsync</c>。</item>
/// </list>
///
/// 这个命令分别测量两类文件的读回单价（每条目分配字节数），用来判断
/// 「尖峰是不是状态文件读回造成的」。
///
/// ### 做法
///
/// 直接调用生产读类，逐条消费并统计：
/// <list type="bullet">
/// <item>累计分配用 <c>GC.GetTotalAllocatedBytes(precise: true)</c> 取差值；</item>
/// <item>每轮读两遍（冷/热），第一遍含 JIT 与池预热，第二遍看稳定单价；</item>
/// <item>对照：把文件整份 <c>File.ReadAllBytes</c> 读进内存的分配量。</item>
/// </list>
///
/// 生产代码零改动。
///
/// 用法：
/// <code>
/// filesync-experiments plan-alloc --plan &lt;plan 文件&gt; [--index &lt;scan 索引&gt;]
/// </code>
/// </summary>
public static class PlanAllocCommand
{
    /// <summary>命令入口。</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string planPath = string.Empty;
        string indexPath = string.Empty;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--plan" when i + 1 < args.Length:
                    planPath = args[++i];
                    break;
                case "--index" when i + 1 < args.Length:
                    indexPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (planPath.Length == 0 && indexPath.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --plan <计划文件> 或 --index <扫描索引>。");
            return 2;
        }

        if (planPath.Length > 0)
        {
            await MeasurePlanAsync(planPath, output).ConfigureAwait(false);
        }

        if (indexPath.Length > 0)
        {
            await MeasureIndexAsync(indexPath, output).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task MeasurePlanAsync(string path, TextWriter output)
    {
        var full = Path.GetFullPath(path);
        output.WriteLine($"== 计划文件 {full} ==");
        output.WriteLine($"大小 {new FileInfo(full).Length / 1048576.0:F2} MB。");

        for (var pass = 1; pass <= 2; pass++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var count = 0;
            using (var reader = PlanReader.Open(full))
            {
                await foreach (var _ in reader.ReadItemsAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    count++;
                }

                stopwatch.Stop();
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                output.WriteLine(
                    $"第 {pass} 遍：{count} 条，耗时 {stopwatch.Elapsed.TotalSeconds:F2} s，" +
                    $"分配 {allocated / 1048576.0:F2} MB，单价 {(count == 0 ? 0 : allocated / (double)count):F0} B/条，" +
                    $"校验通过 {reader.IsVerified}。");
            }
        }

        var rawBefore = GC.GetTotalAllocatedBytes(precise: true);
        var raw = File.ReadAllBytes(full);
        var rawAllocated = GC.GetTotalAllocatedBytes(precise: true) - rawBefore;
        output.WriteLine($"对照：整份读回 {raw.Length / 1048576.0:F2} MB，分配 {rawAllocated / 1048576.0:F2} MB。");
        GC.KeepAlive(raw);
    }

    private static async Task MeasureIndexAsync(string path, TextWriter output)
    {
        var full = Path.GetFullPath(path);
        output.WriteLine($"== 扫描索引 {full} ==");
        output.WriteLine($"大小 {new FileInfo(full).Length / 1048576.0:F2} MB。");

        for (var pass = 1; pass <= 2; pass++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var count = 0;
            using (var reader = ScanIndexReader.Open(full))
            {
                await foreach (var _ in reader.ReadEntriesAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    count++;
                }

                stopwatch.Stop();
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                output.WriteLine(
                    $"第 {pass} 遍：{count} 条，耗时 {stopwatch.Elapsed.TotalSeconds:F2} s，" +
                    $"分配 {allocated / 1048576.0:F2} MB，单价 {(count == 0 ? 0 : allocated / (double)count):F0} B/条，" +
                    $"校验通过 {reader.IsVerified}。");
            }
        }
    }
}
