using System.Diagnostics;
using System.Reflection;
using System.Text;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Scan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Experiments.Memory;

/// <summary>
/// T1.12 低内存验收（本地引擎）。
///
/// 规范口径：docs/v3-测试策略与可靠性验收.md §4、docs/v3-低内存存储与扫描架构.md §5–§6。
/// 报告要分开给：Managed Heap / Working Set / Private Bytes / Native Heap /
/// 系统 Nonpaged Pool（单独记录）/ GC 分配与暂停 / 磁盘索引大小 / 吞吐。
///
/// 关键设计：**每个测量作业跑在独立进程里**。
/// 验收目标是「引擎稳态 &lt; 40 MB、普通同步峰值 &lt; 50 MB」，
/// 如果在测试宿主里测，测试框架本身就吃掉几十 MB，数字没法归因到引擎。
/// 父进程只负责造数据集、派发作业、汇总报告；引擎进程里除了引擎没有别的东西。
///
/// 用法：
/// <code>
/// filesync-experiments memory-acceptance --root work-scan-accept \
///     --files 10000,100000 --out docs/experiments/t1.12-low-memory-acceptance.md
/// </code>
/// </summary>
public static class MemoryAcceptanceCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string root = string.Empty;
        var scales = new List<long>();
        int dirs = 100;
        int deepDepth = 100;
        int largeFiles = 2;
        int largeSizeMb = 1024;
        int intervalMs = 100;
        bool create = true;
        bool runSync = true;
        bool runSteady = true;
        string? outPath = null;
        string? poolSamplePath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--files" when i + 1 < args.Length:
                    foreach (var part in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        scales.Add(long.Parse(part));
                    }

                    break;
                case "--dirs" when i + 1 < args.Length:
                    dirs = int.Parse(args[++i]);
                    break;
                case "--deep-depth" when i + 1 < args.Length:
                    deepDepth = int.Parse(args[++i]);
                    break;
                case "--large-files" when i + 1 < args.Length:
                    largeFiles = int.Parse(args[++i]);
                    break;
                case "--large-size-mb" when i + 1 < args.Length:
                    largeSizeMb = int.Parse(args[++i]);
                    break;
                case "--interval-ms" when i + 1 < args.Length:
                    intervalMs = int.Parse(args[++i]);
                    break;
                case "--out" when i + 1 < args.Length:
                    outPath = args[++i];
                    break;
                case "--pool-sample" when i + 1 < args.Length:
                    poolSamplePath = args[++i];
                    break;
                case "--no-create":
                    create = false;
                    break;
                case "--no-sync":
                    runSync = false;
                    break;
                case "--no-steady":
                    runSteady = false;
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (root.Length == 0 || scales.Count == 0)
        {
            Console.Error.WriteLine("必须提供 --root <目录> 与 --files <N[,N...]>。");
            return 2;
        }

        var fullRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(fullRoot);

        // 系统 Nonpaged Pool 是**系统级**指标（不属于任何进程），
        // 用系统工具（Get-Counter）单独采样，单独记录，不计入进程 Working Set。
        var poolSamples = poolSamplePath is null
            ? null
            : StartPoolSampler(poolSamplePath);

        var results = new List<(long Scale, string Kind, MemoryJobResult Result)>();

        try
        {
            foreach (var scale in scales)
            {
                var dataset = Path.Combine(fullRoot, $"dataset-{scale}");
                var target = Path.Combine(fullRoot, $"target-{scale}");
                var state = Path.Combine(fullRoot, $"state-{scale}");

                if (create && !Directory.Exists(dataset))
                {
                    SyntheticTree.Create(dataset, scale, dirs, deepDepth, largeFiles, largeSizeMb, output);
                }

                output.WriteLine($"=== 规模 {scale:N0} ===");

                var scan = await RunJobAsync(
                    new MemoryJobSpec
                    {
                        Kind = nameof(MemoryJobKind.Scan),
                        Label = $"扫描 {scale:N0}",
                        DatasetRoot = dataset,
                        StateRoot = state,
                        IntervalMilliseconds = intervalMs,
                        ResultPath = Path.Combine(fullRoot, $"result-scan-{scale}.json"),
                    },
                    output).ConfigureAwait(false);

                results.Add((scale, "scan", scan));

                if (runSync)
                {
                    Directory.CreateDirectory(target);

                    var sync = await RunJobAsync(
                        new MemoryJobSpec
                        {
                            Kind = nameof(MemoryJobKind.Sync),
                            Label = $"同步 {scale:N0}",
                            DatasetRoot = dataset,
                            TargetRoot = target,
                            StateRoot = state,
                            IntervalMilliseconds = intervalMs,
                            ResultPath = Path.Combine(fullRoot, $"result-sync-{scale}.json"),
                        },
                        output).ConfigureAwait(false);

                    results.Add((scale, "sync", sync));

                    if (runSteady)
                    {
                        // 第二轮：无差异的同步 —— 这是「引擎稳态」的口径。
                        var steady = await RunJobAsync(
                            new MemoryJobSpec
                            {
                                Kind = nameof(MemoryJobKind.SyncSteady),
                                Label = $"稳态同步 {scale:N0}",
                                DatasetRoot = dataset,
                                TargetRoot = target,
                                StateRoot = state,
                                IntervalMilliseconds = intervalMs,
                                ResultPath = Path.Combine(fullRoot, $"result-steady-{scale}.json"),
                            },
                            output).ConfigureAwait(false);

                        results.Add((scale, "steady", steady));
                    }
                }
            }
        }
        finally
        {
            poolSamples?.Dispose();
        }

        var pool = poolSamplePath is null ? null : ReadPoolSamples(poolSamplePath);
        var markdown = Render(results, pool, fullRoot, dirs, deepDepth, largeFiles, largeSizeMb, intervalMs);

        if (outPath is null)
        {
            output.Write(markdown);
            return 0;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(outPath, markdown, new UTF8Encoding(false));
        output.WriteLine($"报告已写入: {Path.GetFullPath(outPath)}");

        return 0;
    }

    // ================================================================ 作业派发

    /// <summary>派发一个测量作业到独立进程。</summary>
    private static async Task<MemoryJobResult> RunJobAsync(MemoryJobSpec spec, TextWriter output)
    {
        var specPath = spec.ResultPath + ".spec.json";
        var directory = Path.GetDirectoryName(Path.GetFullPath(specPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(
            specPath,
            System.Text.Json.JsonSerializer.Serialize(spec, MemoryJobResult.JsonOptions)).ConfigureAwait(false);

        var (launcher, prefix) = ResolveWorkerLauncher();
        var startInfo = new ProcessStartInfo(launcher)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var arg in prefix)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.ArgumentList.Add("memory-acceptance-worker");
        startInfo.ArgumentList.Add("--spec");
        startInfo.ArgumentList.Add(Path.GetFullPath(specPath));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动测量进程。");

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);

        var outText = await stdout.ConfigureAwait(false);
        var errText = await stderr.ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(outText))
        {
            output.Write(outText);
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"测量作业失败（退出码 {process.ExitCode}）：{spec.Kind}\n{errText}");
        }

        return MemoryJobResult.Load(spec.ResultPath);
    }

    /// <summary>确定测量进程的启动方式（apphost 或 dotnet + dll）。</summary>
    private static (string Launcher, string[] Prefix) ResolveWorkerLauncher()
    {
        var processPath = Environment.ProcessPath;

        if (processPath is not null &&
            processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, []);
        }

        var entry = Assembly.GetEntryAssembly()?.Location
            ?? throw new InvalidOperationException("无法定位当前程序集（测量进程需要 dll 路径）。");

        return ("dotnet", [entry]);
    }

    // ================================================================ 测量进程

    /// <summary>测量进程入口：只跑一个作业，把结果写回 JSON。</summary>
    public static async Task<int> RunWorkerAsync(string[] args, TextWriter output)
    {
        string specPath = string.Empty;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--spec" when i + 1 < args.Length:
                    specPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (specPath.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --spec <文件>。");
            return 2;
        }

        var spec = System.Text.Json.JsonSerializer.Deserialize<MemoryJobSpec>(
            File.ReadAllText(specPath),
            MemoryJobResult.JsonOptions) ?? throw new InvalidDataException($"作业说明无法解析：{specPath}");

        using var sampler = new ProcessMemorySampler(spec.IntervalMilliseconds);

        // 基线：作业开始前（强制 GC 后的真实起点）。
        var live = ProcessMemorySampler.MeasureLiveManagedHeap();
        var baseline = sampler.Sample() with { LiveManagedHeapBytes = live };

        var started = Stopwatch.StartNew();
        MemoryJobResult result;

        try
        {
            result = spec.Kind switch
            {
                nameof(MemoryJobKind.Scan) => await RunScanAsync(spec, sampler).ConfigureAwait(false),
                nameof(MemoryJobKind.Sync) => await RunSyncAsync(spec, sampler, steady: false).ConfigureAwait(false),
                nameof(MemoryJobKind.SyncSteady) => await RunSyncAsync(spec, sampler, steady: true).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"未知作业类型：{spec.Kind}"),
            };
        }
        catch (Exception ex)
        {
            started.Stop();
            result = new MemoryJobResult
            {
                Kind = spec.Kind,
                Label = spec.Label,
                Ok = false,
                Error = ex.ToString(),
                Baseline = baseline,
                After = sampler.Sample(),
                Samples = sampler.Samples,
                ElapsedSeconds = started.Elapsed.TotalSeconds,
                RuntimeInfo = DescribeRuntime(),
            };
        }

        started.Stop();

        var finalLive = ProcessMemorySampler.MeasureLiveManagedHeap();
        var after = sampler.Sample() with { LiveManagedHeapBytes = finalLive };

        result = result with
        {
            Baseline = baseline,
            After = after,
            Samples = sampler.Samples,
            ElapsedSeconds = started.Elapsed.TotalSeconds,
            RuntimeInfo = DescribeRuntime(),
        };

        result.Save(spec.ResultPath);
        output.WriteLine($"作业 {spec.Kind} 完成：{(result.Ok ? "成功" : "失败")}，耗时 {result.ElapsedSeconds:F1} 秒");

        return result.Ok ? 0 : 1;
    }

    private static string DescribeRuntime() =>
        $".NET {Environment.Version} / {Environment.OSVersion} / {Environment.ProcessorCount} 逻辑核 / "
        + $"ServerGC={System.Runtime.GCSettings.IsServerGC} / 并行GC={System.Runtime.GCSettings.LatencyMode}";

    private static async Task<MemoryJobResult> RunScanAsync(MemoryJobSpec spec, ProcessMemorySampler sampler)
    {
        Directory.CreateDirectory(spec.StateRoot);

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(spec.DatasetRoot);
        var options = new ScanOptions
        {
            IndexDirectory = Path.Combine(spec.StateRoot, "index"),
            SpillDirectory = Path.Combine(spec.StateRoot, "spill"),
            ComputeDigests = spec.ComputeDigests,
        };

        var scanner = new Scanner(options);

        var result = await scanner.ScanAsync(endpoint, CancellationToken.None).ConfigureAwait(false);

        var indexBytes = MeasureFileSize(result.IndexPath);

        return new MemoryJobResult
        {
            Kind = spec.Kind,
            Label = spec.Label,
            Ok = result.IsComplete,
            Error = result.IsComplete ? null : "扫描不完整（不得用于删除判定）",
            Files = result.ObservedFileCount,
            Directories = result.ObservedDirectoryCount,
            Bytes = result.ObservedTotalBytes,
            IndexBytes = indexBytes,
            StateBytes = MeasureDirectorySize(spec.StateRoot),
        };
    }

    private static async Task<MemoryJobResult> RunSyncAsync(
        MemoryJobSpec spec,
        ProcessMemorySampler sampler,
        bool steady)
    {
        var targetRoot = spec.TargetRoot
            ?? throw new InvalidOperationException("同步作业必须提供目标目录。");

        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(spec.StateRoot);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(
            spec.DatasetRoot, resolveFileIds: false, stateRootPath: spec.StateRoot);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(
            targetRoot, resolveFileIds: false, stateRootPath: spec.StateRoot);

        var task = new SyncTask
        {
            TaskId = "t1.12-acceptance",
            Name = "t1.12-acceptance",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            UseRecycleBin = true,
        };

        using var workspace = TaskWorkspace.Create(spec.StateRoot, task);
        await workspace.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

        var engine = new SyncEngine(workspace.BuildEngineOptions());
        var run = await engine
            .RunAsync(task, workspace.Journal, workspace.BaseStore, CancellationToken.None)
            .ConfigureAwait(false);

        var execution = run.Execution;

        return new MemoryJobResult
        {
            Kind = spec.Kind,
            Label = spec.Label,
            Ok = execution is null || execution.FailedCount == 0,
            Error = execution is null ? null : $"执行失败 {execution.FailedCount} 项",
            Files = run.ScanA.ObservedFileCount + run.ScanB.ObservedFileCount,
            Directories = run.ScanA.ObservedDirectoryCount + run.ScanB.ObservedDirectoryCount,
            Bytes = run.ScanA.ObservedTotalBytes + run.ScanB.ObservedTotalBytes,
            IndexBytes = MeasureFileSize(run.ScanA.IndexPath) + MeasureFileSize(run.ScanB.IndexPath),
            StateBytes = MeasureDirectorySize(spec.StateRoot),
            CopiedFiles = execution?.SucceededCount ?? 0,
            CopiedBytes = steady ? 0 : run.ScanA.ObservedTotalBytes,
            PlanItems = run.Plan.ItemCount,
        };
    }

    private static long MeasureFileSize(string? path) =>
        !string.IsNullOrEmpty(path) && File.Exists(path) ? new FileInfo(path).Length : 0;

    private static long MeasureDirectorySize(string root)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        long total = 0;

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (IOException)
            {
                // 文件在统计过程中消失：跳过。
            }
        }

        return total;
    }

    // ================================================================ 系统 Nonpaged Pool

    /// <summary>系统 Nonpaged Pool 采样（系统工具测量，单独记录）。</summary>
    private sealed class PoolSampler : IDisposable
    {
        private readonly Process _process;

        public PoolSampler(Process process) => _process = process;

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException)
            {
            }

            _process.Dispose();
        }
    }

    private static PoolSampler? StartPoolSampler(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 用系统性能计数器采样：\Memory\Pool Nonpaged Bytes（系统级，不属于任何进程）。
        var script = string.Join(
            "\n",
            "$ErrorActionPreference = 'Stop'",
            "$counter = New-Object System.Diagnostics.PerformanceCounter('Memory', 'Pool Nonpaged Bytes', $null)",
            "$counter.NextValue() | Out-Null",
            "$writer = New-Object System.IO.StreamWriter('" + full.Replace("'", "''") + "', $false)",
            "try {",
            "  while ($true) {",
            "    $value = $counter.NextValue()",
            "    $writer.WriteLine(((Get-Date).ToString('o')) + \"`t\" + $value)",
            "    $writer.Flush()",
            "    Start-Sleep -Milliseconds 500",
            "  }",
            "} finally { $writer.Dispose(); $counter.Dispose() }");

        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);

        var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        // 不读 stdout/stderr（避免管道阻塞）：直接丢弃到空流。
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return new PoolSampler(process);
    }

    private sealed record PoolStat(double Min, double Max, double Average, int Samples);

    private static PoolStat? ReadPoolSamples(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var values = new List<double>();

        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split('\t');
            if (parts.Length == 2 && double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                values.Add(value);
            }
        }

        if (values.Count == 0)
        {
            return null;
        }

        return new PoolStat(values.Min(), values.Max(), values.Average(), values.Count);
    }

    // ================================================================ 报告

    private static string Render(
        IReadOnlyList<(long Scale, string Kind, MemoryJobResult Result)> results,
        PoolStat? pool,
        string root,
        int dirs,
        int deepDepth,
        int largeFiles,
        int largeSizeMb,
        int intervalMs)
    {
        var builder = new StringBuilder();

        builder.AppendLine("# T1.12 低内存验收报告（本地引擎）");
        builder.AppendLine();
        builder.AppendLine("> 口径来源：`docs/v3-测试策略与可靠性验收.md` §4、`docs/v3-低内存存储与扫描架构.md` §5–§6。");
        builder.AppendLine("> 本报告不改规范正文，只提供实测原始数据与结论。");
        builder.AppendLine();
        builder.AppendLine($"- 生成时间：{DateTimeOffset.Now:O}");
        builder.AppendLine($"- 数据集根目录：`{root}`（不入库，`.gitignore` 的 `work-*/`）");
        builder.AppendLine($"- 目录形状：{dirs} 个宽目录 + {deepDepth} 层深层目录 + {largeFiles} 个 × {largeSizeMb} MB 大文件 + 4KB 小文件");
        builder.AppendLine($"- 采样间隔：{intervalMs} ms（峰值另由系统 PeakWorkingSetSize 交叉验证）");
        builder.AppendLine($"- 运行环境：{Environment.OSVersion} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version}");
        builder.AppendLine("- **测量作业跑在独立进程里**（`memory-acceptance-worker`）：进程内除引擎外没有别的负载，");
        builder.AppendLine("  数字可直接归因到引擎；测试宿主（testhost）口径不参与本次判定。");
        builder.AppendLine();

        builder.AppendLine("## 1. 汇总表");
        builder.AppendLine();
        builder.AppendLine("| 规模 | 作业 | 文件数 | 存活托管堆 | 原始托管堆峰值 | Working Set 峰值 | Private Bytes 峰值 | 非托管私有内存峰值 | 句柄峰值 | 线程峰值 | GC 累计分配 | GC 累计暂停 | 索引大小 | 状态目录 | 吞吐 |");
        builder.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var (scale, kind, result) in results)
        {
            var stats = Summarize(result);

            builder.AppendLine(
                $"| {scale:N0} | {kind} | {stats.Files:N0} | {FormatBytes(stats.LiveManagedHeap)} | {FormatBytes(stats.PeakManagedHeap)} | "
                + $"{FormatBytes(stats.PeakWorkingSet)} | {FormatBytes(stats.PeakPrivateBytes)} | {FormatBytes(stats.PeakNonManaged)} | "
                + $"{stats.PeakHandles} | {stats.PeakThreads} | {FormatBytes(stats.AllocatedDelta)} | {stats.PauseDelta.TotalMilliseconds:F1} ms | "
                + $"{FormatBytes(result.IndexBytes)} | {FormatBytes(result.StateBytes)} | {stats.Throughput:F0} 文件/s |");
        }

        builder.AppendLine();
        builder.AppendLine("## 2. 原始数据（每个作业的完整采样序列）");
        builder.AppendLine();
        builder.AppendLine("> `存活托管堆` 只在作业开始/结束各强制 GC 一次；中间采样点是「原始托管堆」（含未回收垃圾）。");

        foreach (var (scale, kind, result) in results)
        {
            builder.AppendLine();
            builder.AppendLine($"### {scale:N0} / {kind}");
            builder.AppendLine();

            if (!result.Ok)
            {
                builder.AppendLine($"**作业失败**：{result.Error}");
                builder.AppendLine();
            }

            builder.AppendLine("- 基线样本：");
            AppendSample(builder, result.Baseline);
            builder.AppendLine("- 结束样本：");
            AppendSample(builder, result.After);
            builder.AppendLine();
            builder.AppendLine("| 时刻 | 原始托管堆 | Working Set | Private Bytes | 非托管私有内存 | GC 已提交 | 原生堆个数 | 句柄 | 线程 | 累计分配 | 累计暂停 |");
            builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

            foreach (var sample in result.Samples)
            {
                builder.AppendLine(
                    $"| {sample.Timestamp.ToString("HH:mm:ss.fff")} | {FormatBytes(sample.ManagedHeapBytes)} | "
                    + $"{FormatBytes(sample.WorkingSetBytes)} | {FormatBytes(sample.PrivateBytesBytes)} | "
                    + $"{FormatBytes(sample.NonManagedPrivateBytes)} | {FormatBytes(sample.GcTotalCommittedBytes)} | "
                    + $"{sample.NativeHeapCount} | {sample.HandleCount} | {sample.ThreadCount} | "
                    + $"{FormatBytes(sample.TotalAllocatedBytes)} | {sample.TotalPauseDuration.TotalMilliseconds:F1} ms |");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## 3. 系统 Nonpaged Pool（系统工具单独测量）");
        builder.AppendLine();
        builder.AppendLine("> 用 `Get-Counter '\\Memory\\Pool Nonpaged Bytes'` 采样，**系统级指标**，不属于本进程，");
        builder.AppendLine("> 因此不计入上表的进程 Working Set。列出来是为了说明「内核侧还有多少非分页池」，");
        builder.AppendLine("> 便于判断引擎的内存占用是否被内核侧缓冲放大。");

        if (pool is { } stat)
        {
            builder.AppendLine();
            builder.AppendLine($"- 采样点数：{stat.Samples}");
            builder.AppendLine($"- 最小值：{FormatBytes((long)stat.Min)}");
            builder.AppendLine($"- 最大值：{FormatBytes((long)stat.Max)}");
            builder.AppendLine($"- 平均值：{FormatBytes((long)stat.Average)}");
        }
        else
        {
            builder.AppendLine();
            builder.AppendLine("- 本次未采集到系统 Nonpaged Pool 样本。");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static void AppendSample(StringBuilder builder, ProcessMemorySample? sample)
    {
        if (sample is null)
        {
            builder.AppendLine("  - （无）");
            return;
        }

        builder.AppendLine(
            $"  - 原始托管堆 {FormatBytes(sample.ManagedHeapBytes)}，存活托管堆 {FormatBytes(sample.LiveManagedHeapBytes)}，"
            + $"Working Set {FormatBytes(sample.WorkingSetBytes)}（峰值 {FormatBytes(sample.PeakWorkingSetBytes)}），"
            + $"Private Bytes {FormatBytes(sample.PrivateBytesBytes)}，"
            + $"非托管私有内存 {FormatBytes(sample.NonManagedPrivateBytes)}，GC 已提交 {FormatBytes(sample.GcTotalCommittedBytes)}，"
            + $"原生堆 {sample.NativeHeapCount} 个，句柄 {sample.HandleCount}，线程 {sample.ThreadCount}，"
            + $"GC {sample.Gen0Collections}/{sample.Gen1Collections}/{sample.Gen2Collections}，"
            + $"累计分配 {FormatBytes(sample.TotalAllocatedBytes)}，累计暂停 {sample.TotalPauseDuration.TotalMilliseconds:F1} ms");
    }

    private sealed record Stats(
        long Files,
        long LiveManagedHeap,
        long PeakManagedHeap,
        long PeakWorkingSet,
        long PeakPrivateBytes,
        long PeakNonManaged,
        int PeakHandles,
        int PeakThreads,
        long AllocatedDelta,
        TimeSpan PauseDelta,
        double Throughput);

    private static Stats Summarize(MemoryJobResult result)
    {
        var samples = result.Samples;
        long peakManaged = 0;
        long peakWorking = 0;
        long peakPrivate = 0;
        long peakNonManaged = 0;
        var peakHandles = 0;
        var peakThreads = 0;

        foreach (var sample in samples)
        {
            peakManaged = Math.Max(peakManaged, sample.ManagedHeapBytes);
            peakWorking = Math.Max(peakWorking, sample.WorkingSetBytes);
            peakPrivate = Math.Max(peakPrivate, sample.PrivateBytesBytes);
            peakNonManaged = Math.Max(peakNonManaged, sample.NonManagedPrivateBytes);
            peakHandles = Math.Max(peakHandles, sample.HandleCount);
            peakThreads = Math.Max(peakThreads, sample.ThreadCount);
        }

        // 系统维护的峰值比采样更准（不会漏掉采样间隔里的尖峰）。
        if (result.After is { } after)
        {
            peakWorking = Math.Max(peakWorking, (long)after.PeakWorkingSetBytes);
        }

        var allocatedDelta = 0L;
        var pauseDelta = TimeSpan.Zero;

        if (result.Baseline is { } baseline && result.After is { } end)
        {
            allocatedDelta = end.TotalAllocatedBytes - baseline.TotalAllocatedBytes;
            pauseDelta = end.TotalPauseDuration - baseline.TotalPauseDuration;
        }

        var throughput = result.ElapsedSeconds > 0 ? result.Files / result.ElapsedSeconds : 0;

        return new Stats(
            result.Files,
            result.After?.LiveManagedHeapBytes ?? 0,
            peakManaged,
            peakWorking,
            peakPrivate,
            peakNonManaged,
            peakHandles,
            peakThreads,
            allocatedDelta,
            pauseDelta,
            throughput);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024 * 1024):N2} GB";
        }

        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / (1024.0 * 1024):N1} MB";
        }

        if (bytes < 0)
        {
            return "-";
        }

        return $"{bytes / 1024.0:N0} KB";
    }
}
