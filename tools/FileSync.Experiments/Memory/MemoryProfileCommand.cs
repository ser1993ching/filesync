using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Experiments.Memory;

/// <summary>
/// 分阶段内存剖析（P0-1，内存方案 v2 的第一步）。
///
/// ### 为什么要有这个命令
///
/// 2026-12-24 的 AOT 实测发现：**稳态同步的峰值随条目数近似线性增长**
/// （产品 CLI 口径 ≈ 7.9 MB/千条目），而且**只在「存在上一轮历史状态」时出现**
/// （无历史状态一轮 36.1 MB → 第二轮 108.6 MB）。
/// 但「峰值到底涨在哪个阶段」当时没有数据 —— 只有一个进程级峰值。
///
/// 这个命令把一轮同步**按阶段切开**，每个阶段给出：
/// 时长 / 起始与结束的工作集 / 阶段内工作集峰值 / 累计分配增量 / GC 已提交 / 托管堆。
///
/// ### 怎么做到「不改生产代码」
///
/// 引擎已经有生产可用的进度回调 <c>SyncEngineOptions.Progress</c>
/// （<c>src/FileSync.Engine/Sync/SyncEngine.cs</c>，阶段切换与逐项推进时上报）。
/// 本命令只在**实验侧**订阅它，把阶段边界变成时间轴，
/// 再用 <see cref="ProcessMemorySampler"/> 的采样序列给每个阶段窗口做峰值归因。
/// **生产代码不新增任何测试钩子**（AGENTS 硬约束）。
///
/// ### 能看到什么
///
/// 引擎上报的阶段只有三个（Scanning / Planning / Executing），
/// 所以窗口是：「准备（启动序列 + 轮次开头标记）」→「扫描两侧」→「生成计划」→「执行计划」。
/// 「准备」窗口覆盖了启动恢复（journal 重放）与孤儿临时文件清理 —— 这两件事都在扫描之前。
///
/// 用法：
/// <code>
/// filesync-experiments memory-profile --root work-mem-profile --files 10000 --rounds 3
/// filesync-experiments memory-profile-worker --spec &lt;文件&gt;
/// </code>
/// </summary>
public static class MemoryProfileCommand
{
    // ================================================================ 父进程

    /// <summary>父进程：造数据集 → 派发测量进程 → 渲染报告。</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string root = string.Empty;
        long files = 10000;
        int dirs = 100;
        int depth = 20;
        int rounds = 3;
        int intervalMs = 25;
        bool create = true;
        string? outPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--files" when i + 1 < args.Length:
                    files = long.Parse(args[++i]);
                    break;
                case "--dirs" when i + 1 < args.Length:
                    dirs = int.Parse(args[++i]);
                    break;
                case "--depth" when i + 1 < args.Length:
                    depth = int.Parse(args[++i]);
                    break;
                case "--rounds" when i + 1 < args.Length:
                    rounds = int.Parse(args[++i]);
                    break;
                case "--interval-ms" when i + 1 < args.Length:
                    intervalMs = int.Parse(args[++i]);
                    break;
                case "--out" when i + 1 < args.Length:
                    outPath = args[++i];
                    break;
                case "--no-create":
                    create = false;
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
        Directory.CreateDirectory(fullRoot);

        var dataset = Path.Combine(fullRoot, "dataset-a");
        var target = Path.Combine(fullRoot, "dataset-b");
        var state = Path.Combine(fullRoot, "state");

        if (create && !Directory.Exists(dataset))
        {
            var created = CreateCliShapeTree(dataset, files, dirs, depth, output);
            output.WriteLine(
                $"已生成 A 侧 {created:N0} 个文件（{dirs} 目录 × {depth} 层深 × 每目录 {files / Math.Max(1, dirs)} 文件）");
        }

        if (create && !Directory.Exists(target))
        {
            // B 侧内容与 A 侧一致：第一轮就是「无差异稳态」，
            // 这样每一轮的峰值都对应「有历史状态」的那一轮（问题现场）。
            CopyTree(dataset, target);
        }

        var spec = new ProfileSpec
        {
            DatasetRoot = dataset,
            TargetRoot = target,
            StateRoot = state,
            ResultPath = Path.Combine(fullRoot, "profile.json"),
            Rounds = rounds,
            IntervalMilliseconds = intervalMs,
        };

        var result = await RunWorkerAsync(spec, output).ConfigureAwait(false);
        var markdown = Render(result, spec);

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

    // ================================================================ 测量进程

    /// <summary>测量进程入口：跑若干轮引擎，逐阶段记录内存，写回 JSON。</summary>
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

        var spec = ProfileSpec.Load(specPath);
        Directory.CreateDirectory(spec.TargetRoot);
        Directory.CreateDirectory(spec.StateRoot);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(
            spec.DatasetRoot, resolveFileIds: false, stateRootPath: spec.StateRoot);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(
            spec.TargetRoot, resolveFileIds: false, stateRootPath: spec.StateRoot);

        var task = new SyncTask
        {
            TaskId = "mem-profile",
            Name = "mem-profile",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        using var workspace = TaskWorkspace.Create(spec.StateRoot, task);
        await workspace.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

        using var sampler = new ProcessMemorySampler(spec.IntervalMilliseconds, threadSampleEvery: 20);

        var profiles = new List<RoundProfile>();

        for (var round = 1; round <= spec.Rounds; round++)
        {
            var timeline = new PhaseTimeline(sampler);
            var options = workspace.BuildEngineOptions() with { Progress = timeline };
            var engine = new SyncEngine(options);

            timeline.BeginRound();

            var beforeRun = sampler.Sample();
            var stopwatch = Stopwatch.StartNew();
            var run = await engine
                .RunAsync(task, workspace.Journal, workspace.BaseStore, CancellationToken.None)
                .ConfigureAwait(false);
            stopwatch.Stop();

            var afterRun = sampler.Sample();
            output.WriteLine(
                $"第 {round} 轮：引擎返回前后 WS {beforeRun.WorkingSetBytes / 1048576.0:N1} → {afterRun.WorkingSetBytes / 1048576.0:N1} MB"
                + $"，私有 {beforeRun.PrivateBytesBytes / 1048576.0:N1} → {afterRun.PrivateBytesBytes / 1048576.0:N1} MB");

            profiles.Add(timeline.Finish(round, stopwatch.Elapsed, run, sampler.Samples));
        }

        var result = new ProfileResult
        {
            Spec = spec,
            Rounds = profiles,
            RuntimeInfo = DescribeRuntime(),
        };

        result.Save(spec.ResultPath);
        output.WriteLine($"剖析结果已写入: {spec.ResultPath}");

        return 0;
    }

    /// <summary>派发测量进程（独立进程：进程里除了引擎没有别的东西）。</summary>
    private static async Task<ProfileResult> RunWorkerAsync(ProfileSpec spec, TextWriter output)
    {
        var specPath = spec.ResultPath + ".spec.json";
        var directory = Path.GetDirectoryName(Path.GetFullPath(specPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(spec, ProfileResult.JsonOptions))
            .ConfigureAwait(false);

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

        startInfo.ArgumentList.Add("memory-profile-worker");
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
            throw new InvalidOperationException($"测量进程失败（退出码 {process.ExitCode}）：\n{errText}");
        }

        return ProfileResult.Load(spec.ResultPath);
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

        var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location
            ?? throw new InvalidOperationException("无法定位当前程序集（测量进程需要 dll 路径）。");

        return ("dotnet", [entry]);
    }

    // ================================================================ 数据集

    /// <summary>
    /// 生成与 CLI 实测同形状的数据集（宽目录 × 深层目录 × 每目录若干小文件）。
    ///
    /// 形状说明：每个目录是一条 <paramref name="depth"/> 层的链，文件放在链的最深处。
    /// 这与 2026-12-24 的 CLI 实测数据集一致（100 目录 × 20 层 × 每目录 100 文件 = 12,101 条目/侧），
    /// 这样剖析出来的数字可以直接和那次的 CLI 峰值对照。
    /// </summary>
    public static long CreateCliShapeTree(string root, long files, int dirs, int depth, TextWriter output)
    {
        Directory.CreateDirectory(root);

        var perDir = Math.Max(1, files / Math.Max(1, dirs));
        var content = new byte[64];
        Array.Fill(content, (byte)'x');
        var created = 0L;

        for (var d = 0; d < dirs; d++)
        {
            var current = Path.Combine(root, "leaf", $"d{d:D3}");

            for (var level = 0; level < depth; level++)
            {
                current = Path.Combine(current, $"l{level:D3}");
                Directory.CreateDirectory(current);
            }

            for (var f = 0; f < perDir; f++)
            {
                File.WriteAllBytes(Path.Combine(current, $"f{f:D3}.bin"), content);
                created++;
            }
        }

        output.WriteLine($"已生成 {created:N0} 个文件到 {root}");
        return created;
    }

    /// <summary>把 A 侧复制成 B 侧（内容一致 → 第一轮就是稳态轮）。</summary>
    private static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(directory.Replace(source, target, StringComparison.Ordinal));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, file.Replace(source, target, StringComparison.Ordinal), overwrite: true);
        }
    }

    // ================================================================ 报告

    /// <summary>渲染 Markdown 报告。</summary>
    private static string Render(ProfileResult result, ProfileSpec spec)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 分阶段内存剖析（P0-1，内存方案 v2）");
        sb.AppendLine();
        sb.AppendLine($"- 数据集：`{spec.DatasetRoot}`（A 侧）与 `{spec.TargetRoot}`（B 侧，内容一致）");
        sb.AppendLine($"- 状态目录：`{spec.StateRoot}`");
        sb.AppendLine($"- 轮次：{spec.Rounds}；采样间隔：{spec.IntervalMilliseconds} ms");
        sb.AppendLine($"- 运行时：{result.RuntimeInfo}");
        sb.AppendLine();
        sb.AppendLine("口径：工作集（WS）为主判据，私有提交（Private）与托管堆并列；");
        sb.AppendLine("「阶段内峰值」取该阶段时间窗口内采样序列的最大值。");
        sb.AppendLine();

        foreach (var round in result.Rounds)
        {
            sb.AppendLine($"## 第 {round.Round} 轮（耗时 {round.ElapsedMs / 1000:F1} s）");
            sb.AppendLine();
            sb.AppendLine(
                $"- 全程工作集峰值 **{round.WorkingSetPeakBytes / 1048576.0:F1} MB**，"
                + $"私有峰值 **{round.PrivateBytesPeakBytes / 1048576.0:F1} MB**");
            sb.AppendLine(
                $"- 全程累计分配 **{round.DeltaAllocatedBytes / 1048576.0:F1} MB**，"
                + $"GC 收集 {round.Gen0Collections} / {round.Gen1Collections} / {round.Gen2Collections} 次");
            sb.AppendLine(
                $"- 计划条目 {round.PlanItems}，复制 {round.CopiedFiles} 个文件；"
                + $"两侧条目 {round.EntriesA + round.EntriesB}");
            sb.AppendLine();
            sb.AppendLine("| 阶段 | 时长(s) | WS 起(MB) | WS 止(MB) | WS 峰(MB) | Private 止(MB) | GC 已提交止(MB) | 托管堆止(MB) | Δ分配(MB) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");

            foreach (var segment in round.Segments)
            {
                sb.AppendLine(
                    $"| {segment.Phase} | {segment.DurationMs / 1000:F1} | {segment.WorkingSetStartBytes / 1048576.0:F1} "
                    + $"| {segment.WorkingSetEndBytes / 1048576.0:F1} | {segment.WorkingSetMaxBytes / 1048576.0:F1} "
                    + $"| {segment.PrivateBytesEndBytes / 1048576.0:F1} | {segment.GcCommittedEndBytes / 1048576.0:F1} "
                    + $"| {segment.ManagedHeapEndBytes / 1048576.0:F1} | {segment.DeltaAllocatedBytes / 1048576.0:F1} |");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>运行时描述（进报告，避免「数字从哪来的」说不清）。</summary>
    private static string DescribeRuntime()
    {
        var gc = GC.GetGCMemoryInfo();
        return $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}；"
            + $"GC：{(gc.Concurrent ? "并发" : "非并发")}/{(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")}；"
            + $"架构 {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}";
    }
}

/// <summary>阶段时间轴：把引擎的进度回调变成「阶段 → 时间窗口 → 内存」的映射。</summary>
public sealed class PhaseTimeline : IProgress<SyncProgress>
{
    private readonly ProcessMemorySampler _sampler;
    private readonly Lock _gate = new();
    private readonly List<PhaseTimeline.Window> _windows = [];
    private PhaseTimeline.Window? _current;

    /// <summary>用采样器构造（阶段边界要取即时样本）。</summary>
    public PhaseTimeline(ProcessMemorySampler sampler) => _sampler = sampler;

    /// <summary>
    /// 宣告一轮开始（必须在调用引擎之前）。
    ///
    /// 引擎的第一个进度上报是「扫描两侧」，它之前的那段时间属于启动序列
    /// （启动恢复 + 孤儿临时文件清理）与轮次开头的状态标记读取。
    /// 这一段只有「轮次开始」这一个锚点，所以要由调用方显式开窗。
    /// </summary>
    public void BeginRound()
    {
        lock (_gate)
        {
            Open("准备（启动序列 + 轮次开头标记）", SyncProgressPhase.Starting);
            _current!.Note(new SyncProgress { Phase = SyncProgressPhase.Starting });
        }
    }

    /// <summary>收到一次进度上报。</summary>
    public void Report(SyncProgress value)
    {
        lock (_gate)
        {
            var current = _current;

            if (current is null)
            {
                // 引擎的第一个上报是「扫描两侧」；它之前的那段时间属于「准备」：
                // 启动序列（恢复 + 清理）与轮次开头的状态标记读取都在这一段里。
                Open("准备（启动序列 + 轮次开头标记）", value.Phase);
                current = _current!;
            }

            if (value.Phase != current.PhaseId)
            {
                current.Close();
                Open(value.Phase.ToString(), value.Phase);
                current = _current!;
            }

            current.Note(value);
        }
    }

    /// <summary>收尾：关掉最后一个窗口，按采样序列给每个窗口算峰值。</summary>
    public RoundProfile Finish(
        int round,
        TimeSpan elapsed,
        SyncRunResult run,
        IReadOnlyList<ProcessMemorySample> samples)
    {
        lock (_gate)
        {
            _current?.Close();

            var segments = new List<PhaseSegment>();

            foreach (var window in _windows)
            {
                segments.Add(window.ToProfile(samples));
            }

            var peakWs = 0L;
            var peakPriv = 0L;
            var gen0 = 0;
            var gen1 = 0;
            var gen2 = 0;
            var allocatedEnd = 0L;

            foreach (var sample in samples)
            {
                peakWs = Math.Max(peakWs, sample.WorkingSetBytes);
                peakPriv = Math.Max(peakPriv, sample.PrivateBytesBytes);
                gen0 = sample.Gen0Collections;
                gen1 = sample.Gen1Collections;
                gen2 = sample.Gen2Collections;
                allocatedEnd = sample.TotalAllocatedBytes;
            }

            var allocatedStart = segments.Count > 0 ? segments[0].AllocatedStartBytes : 0L;
            return new RoundProfile
            {
                Round = round,
                ElapsedMs = elapsed.TotalMilliseconds,
                Segments = segments,
                WorkingSetPeakBytes = peakWs,
                PrivateBytesPeakBytes = peakPriv,
                DeltaAllocatedBytes = Math.Max(0, allocatedEnd - allocatedStart),
                Gen0Collections = gen0,
                Gen1Collections = gen1,
                Gen2Collections = gen2,
                PlanItems = run.Plan.ItemCount,
                CopiedFiles = run.Execution?.SucceededCount ?? 0,
                EntriesA = run.ScanA.ObservedFileCount + run.ScanA.ObservedDirectoryCount,
                EntriesB = run.ScanB.ObservedFileCount + run.ScanB.ObservedDirectoryCount,
            };
        }
    }

    private void Open(string phase, SyncProgressPhase phaseId)
    {
        var sample = _sampler.Sample();
        _current = new Window(_sampler, phase, phaseId, DateTimeOffset.UtcNow, sample);
        _windows.Add(_current);
    }

    /// <summary>一个阶段窗口。</summary>
    private sealed class Window(
        ProcessMemorySampler sampler,
        string phase,
        SyncProgressPhase phaseId,
        DateTimeOffset start,
        ProcessMemorySample firstSample)
    {
        private readonly ProcessMemorySampler _sampler = sampler;

        public string Phase { get; } = phase;

        public SyncProgressPhase PhaseId { get; } = phaseId;

        public DateTimeOffset Start { get; } = start;

        public DateTimeOffset? End { get; private set; }

        public long WorkingSetStartBytes { get; } = firstSample.WorkingSetBytes;

        public long PrivateBytesEndBytes { get; private set; } = firstSample.PrivateBytesBytes;

        public long GcCommittedEndBytes { get; private set; } = firstSample.GcTotalCommittedBytes;

        public long ManagedHeapEndBytes { get; private set; } = firstSample.ManagedHeapBytes;

        public long AllocatedStartBytes { get; } = firstSample.TotalAllocatedBytes;

        public long AllocatedEndBytes { get; private set; } = firstSample.TotalAllocatedBytes;

        public long CompletedMax { get; private set; }

        public long Total { get; private set; }

        public void Note(SyncProgress value)
        {
            CompletedMax = Math.Max(CompletedMax, value.Completed);
            Total = value.Total;
        }

        public void Close()
        {
            if (End is not null)
            {
                return;
            }

            End = DateTimeOffset.UtcNow;

            var sample = _sampler.Sample();
            PrivateBytesEndBytes = sample.PrivateBytesBytes;
            GcCommittedEndBytes = sample.GcTotalCommittedBytes;
            ManagedHeapEndBytes = sample.ManagedHeapBytes;
            AllocatedEndBytes = sample.TotalAllocatedBytes;
        }

        public PhaseSegment ToProfile(IReadOnlyList<ProcessMemorySample> samples)
        {
            var end = End ?? Start;
            var max = WorkingSetStartBytes;
            var endWs = WorkingSetStartBytes;

            foreach (var sample in samples)
            {
                if (sample.Timestamp < Start || sample.Timestamp > end)
                {
                    continue;
                }

                max = Math.Max(max, sample.WorkingSetBytes);
                endWs = sample.WorkingSetBytes;
            }

            return new PhaseSegment
            {
                Phase = Phase,
                DurationMs = (end - Start).TotalMilliseconds,
                WorkingSetStartBytes = WorkingSetStartBytes,
                WorkingSetEndBytes = endWs,
                WorkingSetMaxBytes = max,
                PrivateBytesEndBytes = PrivateBytesEndBytes,
                GcCommittedEndBytes = GcCommittedEndBytes,
                ManagedHeapEndBytes = ManagedHeapEndBytes,
                AllocatedStartBytes = AllocatedStartBytes,
                DeltaAllocatedBytes = Math.Max(0, AllocatedEndBytes - AllocatedStartBytes),
                CompletedMax = CompletedMax,
                Total = Total,
            };
        }
    }
}

/// <summary>剖析作业说明（父进程写给测量进程）。</summary>
public sealed record ProfileSpec
{
    /// <summary>A 侧数据集根目录。</summary>
    public required string DatasetRoot { get; init; }

    /// <summary>B 侧数据集根目录。</summary>
    public required string TargetRoot { get; init; }

    /// <summary>引擎状态目录。</summary>
    public required string StateRoot { get; init; }

    /// <summary>结果文件路径。</summary>
    public required string ResultPath { get; init; }

    /// <summary>跑几轮。</summary>
    public int Rounds { get; init; } = 3;

    /// <summary>采样间隔（毫秒）。</summary>
    public int IntervalMilliseconds { get; init; } = 25;

    /// <summary>结果 JSON 的序列化设置。</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>写文件。</summary>
    public void Save(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));

    /// <summary>读文件。</summary>
    public static ProfileSpec Load(string path) =>
        JsonSerializer.Deserialize<ProfileSpec>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"作业说明无法解析：{path}");
}

/// <summary>一个阶段的剖析结果。</summary>
public sealed record PhaseSegment
{
    /// <summary>阶段名。</summary>
    public required string Phase { get; init; }

    /// <summary>阶段耗时（毫秒）。</summary>
    public required double DurationMs { get; init; }

    /// <summary>阶段开始时的工作集。</summary>
    public required long WorkingSetStartBytes { get; init; }

    /// <summary>阶段结束时的工作集。</summary>
    public required long WorkingSetEndBytes { get; init; }

    /// <summary>阶段内工作集峰值。</summary>
    public required long WorkingSetMaxBytes { get; init; }

    /// <summary>阶段结束时的私有提交。</summary>
    public required long PrivateBytesEndBytes { get; init; }

    /// <summary>阶段结束时的 GC 已提交。</summary>
    public required long GcCommittedEndBytes { get; init; }

    /// <summary>阶段结束时的托管堆当前占用（含未回收垃圾）。</summary>
    public required long ManagedHeapEndBytes { get; init; }

    /// <summary>阶段内的累计分配增量。</summary>
    public required long DeltaAllocatedBytes { get; init; }

    /// <summary>阶段开始时的累计分配（进程启动以来）。</summary>
    public required long AllocatedStartBytes { get; init; }

    /// <summary>阶段内上报过的最大已完成数。</summary>
    public required long CompletedMax { get; init; }

    /// <summary>阶段内上报过的总数。</summary>
    public required long Total { get; init; }
}

/// <summary>一轮同步的剖析结果。</summary>
public sealed record RoundProfile
{
    /// <summary>轮次序号（从 1 开始）。</summary>
    public required int Round { get; init; }

    /// <summary>本轮耗时（毫秒）。</summary>
    public required double ElapsedMs { get; init; }

    /// <summary>阶段窗口。</summary>
    public required IReadOnlyList<PhaseSegment> Segments { get; init; }

    /// <summary>全程工作集峰值。</summary>
    public required long WorkingSetPeakBytes { get; init; }

    /// <summary>全程私有提交峰值。</summary>
    public required long PrivateBytesPeakBytes { get; init; }

    /// <summary>全程累计分配增量。</summary>
    public required long DeltaAllocatedBytes { get; init; }

    /// <summary>Gen0 回收次数。</summary>
    public required int Gen0Collections { get; init; }

    /// <summary>Gen1 回收次数。</summary>
    public required int Gen1Collections { get; init; }

    /// <summary>Gen2 回收次数。</summary>
    public required int Gen2Collections { get; init; }

    /// <summary>计划条目数。</summary>
    public required long PlanItems { get; init; }

    /// <summary>复制成功的文件数。</summary>
    public required long CopiedFiles { get; init; }

    /// <summary>A 侧条目数（文件 + 目录）。</summary>
    public required long EntriesA { get; init; }

    /// <summary>B 侧条目数（文件 + 目录）。</summary>
    public required long EntriesB { get; init; }
}

/// <summary>剖析总结果。</summary>
public sealed record ProfileResult
{
    /// <summary>作业说明。</summary>
    public required ProfileSpec Spec { get; init; }

    /// <summary>各轮结果。</summary>
    public required IReadOnlyList<RoundProfile> Rounds { get; init; }

    /// <summary>运行时描述。</summary>
    public required string RuntimeInfo { get; init; }

    /// <summary>结果 JSON 的序列化设置。</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>写文件。</summary>
    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
    }

    /// <summary>读文件。</summary>
    public static ProfileResult Load(string path) =>
        JsonSerializer.Deserialize<ProfileResult>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"剖析结果无法解析：{path}");
}
