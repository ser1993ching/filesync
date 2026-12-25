using System.Diagnostics;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Audit;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Model;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Experiments.Memory;

/// <summary>
/// 启动阶段成本拆解（P0-1 的第二问：稳态轮的「准备」窗口到底花在哪）。
///
/// 分阶段剖析已经定位到：**稳态轮的峰值和绝大部分分配都发生在
/// 「准备（启动序列 + 轮次开头标记）」窗口**，而不是扫描或执行。
/// 这个命令把「准备」窗口再拆开，逐个测量生产代码里与 journal 相关的动作：
///
/// | 编号 | 动作 | 生产位置 |
/// |---|---|---|
/// | M1 | journal 健康检查 | <c>IStateStore.RecoverAsync</c> |
/// | M2 | 整本重放（只消费，不加工） | <c>IStateStore.ReplayAsync(0)</c> |
/// | M3 | 整本重放 + 构建恢复索引 | <c>RecoveryJournalIndex.BuildAsync</c> |
/// | M4 | 审计标记读取 | <c>AuditMarker.ReadStateAsync</c> |
/// | M5 | 补偿标记读取 | <c>CompensationMarker.IsPendingAsync</c> |
/// | M6 | 孤儿临时文件清理（含端点树遍历） | <c>TemporaryFileCleaner.CleanupAsync</c> |
/// | M7 | 整个启动序列 | <c>StartupSequence.RunAsync</c>（= M1 + M3 + M6） |
///
/// 每个动作记录：耗时、累计分配增量、托管堆增量（强制 GC 后的存活堆）。
/// 生产代码零改动：本命令只调用公开 API。
///
/// 用法：
/// <code>
/// filesync-experiments journal-cost --root work-mem-profile
/// </code>
/// </summary>
public static class JournalCostCommand
{
    /// <summary>命令入口。</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string root = string.Empty;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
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
        var dataset = Path.Combine(fullRoot, "dataset-a");
        var target = Path.Combine(fullRoot, "dataset-b");
        var state = Path.Combine(fullRoot, "state");

        if (!Directory.Exists(state))
        {
            Console.Error.WriteLine($"状态目录不存在：{state}（先跑 memory-profile 生成历史状态）。");
            return 2;
        }

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(
            dataset,
            resolveFileIds: false,
            stateRootPath: state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(
            target,
            resolveFileIds: false,
            stateRootPath: state);

        var task = new SyncTask
        {
            TaskId = "mem-profile",
            Name = "mem-profile",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        using var workspace = TaskWorkspace.Create(state, task);
        await workspace.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

        var journal = workspace.Journal;
        var journalPath = Path.Combine(state, "journal", "state.log");
        var journalBytes = File.Exists(journalPath) ? new FileInfo(journalPath).Length : 0;

        output.WriteLine($"# 启动阶段成本拆解");
        output.WriteLine();
        output.WriteLine($"- 状态目录：`{state}`");
        output.WriteLine($"- journal 大小：{journalBytes / 1024.0 / 1024.0:N1} MB");
        output.WriteLine($"- 运行时：{Environment.Version}；GC：{(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")}");

        var rows = new List<CostRow>();

        rows.Add(await MeasureAsync("M1 journal 健康检查", async ct =>
        {
            await journal.RecoverAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false));

        long replayed = 0;
        var typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        rows.Add(await MeasureAsync("M2 整本重放（只消费）", async ct =>
        {
            await foreach (var record in journal.ReplayAsync(0, ct).ConfigureAwait(false))
            {
                replayed++;
                var key = record.Type.ToString();
                typeCounts[key] = typeCounts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        }).ConfigureAwait(false));

        RecoveryJournalIndex? index = null;
        rows.Add(await MeasureAsync("M3 整本重放 + 恢复索引", async ct =>
        {
            index = await RecoveryJournalIndex
                .BuildAsync(journal.ReplayAsync(0, ct), ct)
                .ConfigureAwait(false);
        }).ConfigureAwait(false));

        rows.Add(await MeasureAsync("M4 审计标记读取", async ct =>
        {
            await AuditMarker.ReadStateAsync(journal, ct).ConfigureAwait(false);
        }).ConfigureAwait(false));

        rows.Add(await MeasureAsync("M5 补偿标记读取", async ct =>
        {
            // CompensationMarker 是 internal（生产代码只在引擎内部用），
            // 实验侧用反射调用，不为测量改生产代码的可见性。
            var type = typeof(SyncEngine).Assembly.GetType("FileSync.Engine.Availability.CompensationMarker")
                ?? throw new InvalidOperationException("找不到 CompensationMarker。");
            var method = type.GetMethod("IsPendingAsync", [typeof(IStateStore), typeof(CancellationToken)])
                ?? throw new InvalidOperationException("找不到 CompensationMarker.IsPendingAsync。");
            await ((Task<bool>)method.Invoke(null, [journal, ct])!).ConfigureAwait(false);
        }).ConfigureAwait(false));

        rows.Add(await MeasureAsync("M6 孤儿临时文件清理", async ct =>
        {
            await new TemporaryFileCleaner().CleanupAsync(task, journal, ct).ConfigureAwait(false);
        }).ConfigureAwait(false));

        rows.Add(await MeasureAsync("M7 整个启动序列", async ct =>
        {
            await new StartupSequence()
                .RunAsync(task, journal, workspace.BaseStore, ct)
                .ConfigureAwait(false);
        }).ConfigureAwait(false));

        output.WriteLine();
        output.WriteLine("| 动作 | 耗时(s) | 累计分配(MB) | 托管堆增量(MB) |");
        output.WriteLine("|---|---:|---:|---:|");

        foreach (var row in rows)
        {
            output.WriteLine(
                $"| {row.Name} | {row.Elapsed.TotalSeconds:N2} | {row.AllocatedBytes / 1024.0 / 1024.0:N1} | {row.LiveHeapDeltaBytes / 1024.0 / 1024.0:N1} |");
        }

        output.WriteLine();
        output.WriteLine($"M2 消费记录数：{replayed:N0}（平均每条 {(journalBytes / Math.Max(1, replayed)) :N0} 字节）");

        output.WriteLine();
        output.WriteLine("## journal 记录类型分布");

        output.WriteLine();
        output.WriteLine("| 记录类型 | 条数 |");
        output.WriteLine("|---|---:|");

        foreach (var pair in typeCounts.OrderByDescending(p => p.Value))
        {
            output.WriteLine($"| {pair.Key} | {pair.Value:N0} |");
        }

        output.WriteLine();
        output.WriteLine($"M3 判定为待恢复的操作数：**{index?.Count ?? 0:N0}**；载荷不可读的操作记录：{index?.UnreadableOperationRecords ?? 0:N0}");

        return 0;
    }

    /// <summary>一次测量：耗时 + 累计分配 + 强制 GC 后的存活堆增量。</summary>
    private static async Task<CostRow> MeasureAsync(string name, Func<CancellationToken, Task> action)
    {
        // 先把上一项留下的垃圾收掉，测出来的存活堆增量才是这一项自己的。
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);

        var heapBefore = GC.GetTotalMemory(forceFullCollection: false);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();

        await action(CancellationToken.None).ConfigureAwait(false);

        stopwatch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        var heapAfter = GC.GetTotalMemory(forceFullCollection: false);

        return new CostRow
        {
            Name = name,
            Elapsed = stopwatch.Elapsed,
            AllocatedBytes = allocated,
            LiveHeapDeltaBytes = heapAfter - heapBefore,
        };
    }

    /// <summary>一次测量的结果。</summary>
    private sealed class CostRow
    {
        public required string Name { get; init; }

        public required TimeSpan Elapsed { get; init; }

        public required long AllocatedBytes { get; init; }

        public required long LiveHeapDeltaBytes { get; init; }
    }
}
