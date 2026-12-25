using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Experiments.Memory;

/// <summary>
/// CI 内存门禁（L7，WORKLOG §151.7 / §157）。
///
/// CI 跑在共享 runner 上，绝对 WS / Private **不可比**——能机内自洽的门都只用**相对量**：
/// <list type="number">
/// <item><b>G1 斜率</b>：两个规模各跑稳态轮，(峰值 WS 差 / 条目差) × 1000 = WS/千条目；
///       相对基线回退 > 20% 失败。**口径修订（§157）**：§151.7 原文是「ΔWS/千条目」，
///       但 CI 可承受的规模（2k/6k）下峰值 WS 被运行时固定基线淹没（实测两规模同为 ~68 MB），
///       WS 斜率退化为噪声；分配才是随条目线性、且与机器无关的量 —— 故 G1 用「稳态轮累计分配斜率」。</item>
/// <item><b>G2 每条目累计分配</b>：最大规模稳态轮的 <c>GC.GetTotalAllocatedBytes</c> 增量 / 条目数；
///       相对基线回退 > 20% 失败；</item>
/// <item><b>G4 journal 增长</b>：最小规模连续 24 轮稳态（无变化），
///       journal 体积相对第 2 轮的增长 &gt; 10% 失败（绝对判据：L1 已把自动收敛阈值定在 8 MB，
///       稳态轮的 journal 只应该被压缩周期拉回，不应该单调涨）；</item>
/// <item><b>G3（Ui 关窗后存活进程数）</b>在 <c>tools/ui-check/run-ui-close-gate.ps1</c>（需要交互桌面，独立跑）。</item>
/// </list>
///
/// 基线 JSON 存 <c>docs/experiments/baselines/</c>，改基线必须在提交说明里显式写明原因。
///
/// 用法：
/// <code>
/// filesync-experiments memory-gate --root work-gate --baseline docs/experiments/baselines/memory-gate-baseline.json
///     [--scales 2000,6000] [--rounds 3] [--journal-rounds 24] [--update-baseline] [--commit &lt;sha&gt;]
/// </code>
/// </summary>
public static class MemoryGateCommand
{
    private const double RelativeFailFactor = 1.20;

    private const double JournalGrowthFailFraction = 0.10;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string root = string.Empty;
        string baselinePath = string.Empty;
        var scales = new[] { 2000, 6000 };
        var rounds = 3;
        var journalRounds = 24;
        var updateBaseline = false;
        var commit = "unknown";

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--baseline" when i + 1 < args.Length:
                    baselinePath = args[++i];
                    break;
                case "--scales" when i + 1 < args.Length:
                    scales = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => int.Parse(s, CultureInfo.InvariantCulture))
                        .ToArray();
                    break;
                case "--rounds" when i + 1 < args.Length:
                    rounds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--journal-rounds" when i + 1 < args.Length:
                    journalRounds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--update-baseline":
                    updateBaseline = true;
                    break;
                case "--commit" when i + 1 < args.Length:
                    commit = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (root.Length == 0 || baselinePath.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --root <目录> --baseline <基线 JSON>。");
            return 2;
        }

        var fullRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(fullRoot);

        // 每个规模一个独立测量进程：G1 比的是「峰值 WS」，不能让上一个规模的堆留在进程里。
        var scaleResults = new List<ScaleResult>();
        foreach (var scale in scales)
        {
            var spec = PrepareScale(fullRoot, scale, output, rounds);
            scaleResults.Add(await RunWorkerAsync(spec, output).ConfigureAwait(false));
        }

        // G1：用最大与最小规模的稳态峰值 WS 求斜率。
        var ordered = scaleResults.OrderBy(r => r.Entries).ToList();
        var low = ordered.First();
        var high = ordered.Last();
        var slope = high.Entries == low.Entries
            ? 0
            : ((double)high.Rounds[^1].AllocDeltaBytes - (double)low.Rounds[^1].AllocDeltaBytes) * 1000.0 / (high.Entries - low.Entries);

        // G2：最大规模的稳态轮每条目分配（取最后一轮，那时堆已进入稳态）。
        var allocPerEntry = high.Entries == 0
            ? 0
            : (double)high.Rounds[^1].AllocDeltaBytes / high.Entries;

        // G4：journal 增长（独立 worker：最小规模 × journal-rounds 轮稳态）。
        var journalSpec = PrepareScale(fullRoot, scales.Min(), output, journalRounds);
        var journalResult = await RunWorkerAsync(journalSpec, output).ConfigureAwait(false);
        var journalSecond = journalResult.JournalSizeAtSecondRound ?? 0;
        var journalLast = journalResult.JournalSizeAtLastRound ?? 0;
        var journalGrowth = journalSecond == 0 ? 0 : (double)(journalLast - journalSecond) / journalSecond;

        var current = new Baseline
        {
            Schema = 1,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Commit = commit,
            G1SlopeAllocMbPer1kEntries = slope / 1048576.0,
            G2AllocBytesPerEntry = allocPerEntry,
            G4JournalGrowthFraction = journalGrowth,
        };

        if (updateBaseline)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(baselinePath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(baselinePath, JsonSerializer.Serialize(current, JsonOptions)).ConfigureAwait(false);
            output.WriteLine($"基线已更新: {Path.GetFullPath(baselinePath)}");
            return 0;
        }

        var baseline = await LoadBaselineAsync(baselinePath).ConfigureAwait(false);
        if (baseline is null)
        {
            output.WriteLine($"找不到基线 {baselinePath}——先在干净基线上用 --update-baseline 生成一次。");
            return 1;
        }

        output.WriteLine(
            $"== G1 分配斜率 == 当前 {current.G1SlopeAllocMbPer1kEntries:F3} MB/千条目，基线 {baseline.G1SlopeAllocMbPer1kEntries:F3}"
            + $"（回退超过基线的 {(RelativeFailFactor - 1):P0} 失败）");
        output.WriteLine($"== G2 每条目分配 == 当前 {current.G2AllocBytesPerEntry:F0} B/条目，基线 {baseline.G2AllocBytesPerEntry:F0}");
        output.WriteLine($"== G4 journal 增长 == 当前 {current.G4JournalGrowthFraction:P2}，判据 ≤ {JournalGrowthFailFraction:P0}");

        var failed = false;
        if (current.G1SlopeAllocMbPer1kEntries > baseline.G1SlopeAllocMbPer1kEntries * RelativeFailFactor)
        {
            output.WriteLine("G1 失败：稳态分配斜率相对基线回退超过 20%。");
            failed = true;
        }

        if (current.G2AllocBytesPerEntry > baseline.G2AllocBytesPerEntry * RelativeFailFactor)
        {
            output.WriteLine("G2 失败：每条目累计分配相对基线回退超过 20%。");
            failed = true;
        }

        if (current.G4JournalGrowthFraction > JournalGrowthFailFraction)
        {
            output.WriteLine("G4 失败：稳态轮 journal 体积增长超过 10%。");
            failed = true;
        }

        if (!failed)
        {
            output.WriteLine("内存门禁：全部通过。");
        }

        return failed ? 1 : 0;
    }

    private static async Task<Baseline?> LoadBaselineAsync(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonSerializer.Deserialize<Baseline>(await File.ReadAllTextAsync(path).ConfigureAwait(false), JsonOptions);
    }

    private static GateSpec PrepareScale(string root, int scale, TextWriter output, int rounds)
    {
        var scaleRoot = Path.Combine(root, $"scale-{scale}");
        var dataset = Path.Combine(scaleRoot, "dataset-a");
        var target = Path.Combine(scaleRoot, "dataset-b");
        var state = Path.Combine(scaleRoot, "state");

        if (!Directory.Exists(dataset))
        {
            Directory.CreateDirectory(scaleRoot);
            var created = SyntheticTree.Create(dataset, scale, dirs: Math.Max(1, scale / 100), deepDepth: 0, largeFiles: 0, largeSizeMb: 0, output);
            output.WriteLine($"规模 {scale}：已生成 {created:N0} 个文件，复制到 B 侧……");
            CopyTree(dataset, target);
        }

        return new GateSpec
        {
            DatasetRoot = dataset,
            TargetRoot = target,
            StateRoot = state,
            Entries = scale,
            Rounds = rounds,
            ResultPath = Path.Combine(scaleRoot, "gate.json"),
        };
    }

    private static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyTree(directory, Path.Combine(target, Path.GetFileName(directory)));
        }

        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static async Task<ScaleResult> RunWorkerAsync(GateSpec spec, TextWriter output)
    {
        var specPath = spec.ResultPath + ".spec.json";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(specPath))!);
        await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(spec, JsonOptions)).ConfigureAwait(false);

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

        startInfo.ArgumentList.Add("memory-gate-worker");
        startInfo.ArgumentList.Add("--spec");
        startInfo.ArgumentList.Add(Path.GetFullPath(specPath));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动测量进程。");

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);

        var outText = await stdout.ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(outText))
        {
            output.Write(outText);
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"测量进程失败（退出码 {process.ExitCode}）：\n{await stderr.ConfigureAwait(false)}");
        }

        return JsonSerializer.Deserialize<ScaleResult>(
                   await File.ReadAllTextAsync(spec.ResultPath).ConfigureAwait(false), JsonOptions)
               ?? throw new InvalidDataException($"测量结果无法解析：{spec.ResultPath}");
    }

    private static (string Launcher, string[] Prefix) ResolveWorkerLauncher()
    {
        var processPath = Environment.ProcessPath;

        if (processPath is not null &&
            processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, []);
        }

        var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location
            ?? throw new InvalidOperationException("无法定位当前程序集（测量进程需要 dll 路径）。");

        return ("dotnet", [entry]);
    }

    /// <summary>测量进程入口：一个规模跑若干轮，采样峰值与分配。</summary>
    public static async Task<int> RunWorkerAsync(string[] args)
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

        var spec = JsonSerializer.Deserialize<GateSpec>(await File.ReadAllTextAsync(specPath).ConfigureAwait(false), JsonOptions)
            ?? throw new InvalidDataException($"作业说明无法解析：{specPath}");

        Directory.CreateDirectory(spec.TargetRoot);
        Directory.CreateDirectory(spec.StateRoot);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(
            spec.DatasetRoot, resolveFileIds: false, stateRootPath: spec.StateRoot);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(
            spec.TargetRoot, resolveFileIds: false, stateRootPath: spec.StateRoot);

        var task = new SyncTask
        {
            TaskId = "memory-gate",
            Name = "memory-gate",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        using var workspace = TaskWorkspace.Create(spec.StateRoot, task);
        await workspace.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

        var journalPath = Path.Combine(spec.StateRoot, "journal", "state.log");
        var rounds = new List<RoundMetric>();
        long journalSecond = 0;
        long journalLast = 0;

        for (var round = 1; round <= spec.Rounds; round++)
        {
            var peakWs = 0L;
            var peakPrivate = 0L;

            using (var samplerCts = new CancellationTokenSource())
            {
                var samplerTask = Task.Run(async () =>
                {
                    var process = Process.GetCurrentProcess();
                    while (!samplerCts.Token.IsCancellationRequested)
                    {
                        process.Refresh();
                        peakWs = Math.Max(peakWs, process.WorkingSet64);
                        peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                        try
                        {
                            await Task.Delay(20, samplerCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                });

                var allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
                var stopwatch = Stopwatch.StartNew();

                var engine = new SyncEngine(workspace.BuildEngineOptions());
                await engine
                    .RunAsync(task, workspace.Journal, workspace.BaseStore, CancellationToken.None)
                    .ConfigureAwait(false);

                stopwatch.Stop();
                var allocatedAfter = GC.GetTotalAllocatedBytes(precise: false);

                samplerCts.Cancel();
                await samplerTask.ConfigureAwait(false);

                rounds.Add(new RoundMetric
                {
                    Round = round,
                    PeakWorkingSetBytes = peakWs,
                    PeakPrivateBytes = peakPrivate,
                    AllocDeltaBytes = Math.Max(0, allocatedAfter - allocatedBefore),
                    DurationMs = stopwatch.Elapsed.TotalMilliseconds,
                });
            }

            var journalSize = File.Exists(journalPath) ? new FileInfo(journalPath).Length : 0;
            if (round == 2)
            {
                journalSecond = journalSize;
            }

            journalLast = journalSize;
        }

        var result = new ScaleResult
        {
            Entries = spec.Entries,
            PeakWorkingSetBytes = rounds.Max(r => r.PeakWorkingSetBytes),
            PeakPrivateBytes = rounds.Max(r => r.PeakPrivateBytes),
            Rounds = [.. rounds],
            JournalSizeAtSecondRound = journalSecond,
            JournalSizeAtLastRound = journalLast,
        };

        await File.WriteAllTextAsync(spec.ResultPath, JsonSerializer.Serialize(result, JsonOptions)).ConfigureAwait(false);

        Console.WriteLine(
            $"规模 {spec.Entries}：峰值 WS {result.PeakWorkingSetBytes / 1048576.0:F1} MB，"
            + $"末轮分配 {result.Rounds[^1].AllocDeltaBytes / 1048576.0:F1} MB，"
            + $"末轮耗时 {result.Rounds[^1].DurationMs / 1000.0:F1} s，"
            + $"journal {journalSecond / 1024.0:F0} → {journalLast / 1024.0:F0} KB。");

        return 0;
    }

    public sealed record GateSpec
    {
        public required string DatasetRoot { get; init; }

        public required string TargetRoot { get; init; }

        public required string StateRoot { get; init; }

        public required int Entries { get; init; }

        public required int Rounds { get; init; }

        public required string ResultPath { get; init; }
    }

    public sealed record RoundMetric
    {
        public required int Round { get; init; }

        public required long PeakWorkingSetBytes { get; init; }

        public required long PeakPrivateBytes { get; init; }

        public required long AllocDeltaBytes { get; init; }

        public required double DurationMs { get; init; }
    }

    public sealed record ScaleResult
    {
        public required int Entries { get; init; }

        public required long PeakWorkingSetBytes { get; init; }

        public required long PeakPrivateBytes { get; init; }

        public required IReadOnlyList<RoundMetric> Rounds { get; init; }

        public long? JournalSizeAtSecondRound { get; init; }

        public long? JournalSizeAtLastRound { get; init; }
    }

    /// <summary>入库基线（docs/experiments/baselines/）。</summary>
    public sealed record Baseline
    {
        public required int Schema { get; init; }

        public required DateTimeOffset CapturedAtUtc { get; init; }

        public required string Commit { get; init; }

        /// <summary>G1：稳态峰值 WS 对条目数的斜率（MB / 千条目）。</summary>
        public required double G1SlopeAllocMbPer1kEntries { get; init; }

        /// <summary>G2：稳态轮每条目的累计分配（字节）。</summary>
        public required double G2AllocBytesPerEntry { get; init; }

        /// <summary>G4：journal 稳态增长比例（末轮 / 第 2 轮 − 1）。</summary>
        public required double G4JournalGrowthFraction { get; init; }
    }
}
