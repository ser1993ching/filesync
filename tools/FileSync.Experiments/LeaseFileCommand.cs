using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FileSync.Storage.Leases;

namespace FileSync.Experiments;

/// <summary>
/// 用**产品实现**（<see cref="FileLeaseProvider"/>）做真实 SMB 上的租约验收。
///
/// 与 <c>lease-race</c> 的分工：<c>lease-race</c> 是阶段 0 的协议探针（自带一套简化记录格式），
/// 本命令跑的是**即将接进引擎的那份代码**，回答的是 T2.4 的问题：
///
/// <list type="number">
/// <item><b>CREATE_NEW 原子性</b>：N 个独立进程同时 acquire，是否**恰好一个成功**。</item>
/// <item><b>过期接管互斥</b>：种一个已过期租约，N 个进程同时接管，是否**恰好一个成功**
/// （这就是 2026-12-14 在本地复现出「两个成功」的那条路径，真机上也必须只有一个）。</item>
/// <item><b>文件锁跨进程互斥</b>：N 个进程同时以 <c>FileShare.None</c> 打开
/// <c>lease.json.lock</c>，持有时间是否**互不重叠**（SMB 不尊重共享模式 → 接管锁形同虚设 →
/// 必须按规范「强制单客户端并告知」）。</item>
/// </list>
///
/// 跨进程竞态用「开始时刻」对齐（父进程给出 <c>startAtUnixMs</c>），
/// 而不是靠进程启动顺序 —— 后者在 SMB 上抖得厉害，测出来的并发度没有意义。
/// </summary>
public static class LeaseFileCommand
{
    private const string TaskId = "task-a";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>worker 结论用**单行** JSON：父进程按行读，缩进格式会被拆成十几行。</summary>
    private static readonly JsonSerializerOptions WorkerJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public static async Task<int> Run(string[] args, TextWriter output)
    {
        string? root = null;
        string? uncServer = null;
        string? uncShare = null;
        var subdir = "night-lease";
        var rounds = 3;
        var clients = 6;
        var holdMs = 400;
        string? outPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;

                case "--unc-server" when i + 1 < args.Length:
                    uncServer = args[++i];
                    break;

                case "--unc-share" when i + 1 < args.Length:
                    uncShare = args[++i];
                    break;

                case "--subdir" when i + 1 < args.Length:
                    subdir = args[++i];
                    break;

                case "--rounds" when i + 1 < args.Length:
                    rounds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;

                case "--clients" when i + 1 < args.Length:
                    clients = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;

                case "--hold-ms" when i + 1 < args.Length:
                    holdMs = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;

                case "--out" when i + 1 < args.Length:
                    outPath = args[++i];
                    break;

                default:
                    Console.Error.WriteLine($"未知参数 '{args[i]}'。");
                    return 2;
            }
        }

        string baseRoot;
        string target;

        if (uncServer is not null || uncShare is not null)
        {
            if (uncServer is null || uncShare is null)
            {
                Console.Error.WriteLine("--unc-server 必须与 --unc-share 一起使用。");
                return 2;
            }

            baseRoot = $@"\\{uncServer}\{uncShare}";
            target = $@"{baseRoot}\{subdir}";
        }
        else if (root is not null)
        {
            baseRoot = Path.GetFullPath(root);
            target = Path.Combine(baseRoot, subdir);
        }
        else
        {
            Console.Error.WriteLine("必须提供 --root 或 --unc-server/--unc-share。");
            return 2;
        }

        if (rounds <= 0 || clients <= 1 || holdMs <= 0)
        {
            Console.Error.WriteLine("--rounds / --clients / --hold-ms 必须为正，且 clients > 1。");
            return 2;
        }

        Directory.CreateDirectory(target);

        output.WriteLine($"租约验收目标: {target}");
        output.WriteLine($"轮数 {rounds}，每轮竞争者 {clients}，锁持有 {holdMs} ms");
        output.WriteLine();

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"# 租约验收原始数据");
        report.AppendLine();
        report.AppendLine(CultureInfo.InvariantCulture, $"- 目标：`{target}`");
        report.AppendLine(CultureInfo.InvariantCulture, $"- 轮数：{rounds}；每轮竞争者：{clients}；锁持有：{holdMs} ms");
        report.AppendLine();
        report.AppendLine("| 轮 | 首次抢占成功数 | 过期接管成功数 | 锁持有区间重叠 | 失败方是否都带原因 |");
        report.AppendLine("|---:|---:|---:|:---:|:---:|");

        var allGood = true;

        for (var round = 1; round <= rounds; round++)
        {
            var dir = Path.Combine(target, $"round-{round}");
            ResetDirectory(dir);

            var leasePath = Path.Combine(dir, "lease.json");

            // ---- 场景 A：首次抢占（CREATE_NEW 原子性）----
            var acquire = await RunWorkersAsync(dir, clients, mode: "acquire", leasePath, holdMs, output)
                .ConfigureAwait(false);
            var acquireWins = acquire.Count(w => w.Acquired);
            var acquireLosersHaveReason = acquire.Where(w => !w.Acquired)
                .All(w => !string.IsNullOrWhiteSpace(w.Reason));

            // ---- 场景 B：过期租约接管 ----
            ResetDirectory(dir);
            await SeedExpiredLeaseAsync(leasePath).ConfigureAwait(false);

            var takeover = await RunWorkersAsync(dir, clients, mode: "acquire", leasePath, holdMs, output)
                .ConfigureAwait(false);
            var takeoverWins = takeover.Count(w => w.Acquired);
            var takeoverLosersHaveReason = takeover.Where(w => !w.Acquired)
                .All(w => !string.IsNullOrWhiteSpace(w.Reason));

            // ---- 场景 C：文件锁的跨进程互斥 ----
            var locks = await RunWorkersAsync(dir, clients, mode: "lock", leasePath, holdMs, output)
                .ConfigureAwait(false);
            var overlaps = CountOverlaps(locks);

            var roundGood = acquireWins == 1
                && takeoverWins == 1
                && overlaps == 0
                && acquireLosersHaveReason
                && takeoverLosersHaveReason;

            allGood &= roundGood;

            output.WriteLine(
                $"第 {round} 轮: 首次抢占 {acquireWins} 成功 / 过期接管 {takeoverWins} 成功 / "
                + $"锁重叠 {overlaps} 对 / 结论 {(roundGood ? "PASS" : "FAIL")}");

            foreach (var lost in acquire.Where(w => !w.Acquired).Take(3))
            {
                output.WriteLine($"    - 未获得（首次）: {Shorten(lost.Reason)}");
            }

            foreach (var lost in takeover.Where(w => !w.Acquired).Take(3))
            {
                output.WriteLine($"    - 未获得（接管）: {Shorten(lost.Reason)}");
            }

            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {round} | {acquireWins} | {takeoverWins} | {overlaps} | "
                + $"{(acquireLosersHaveReason && takeoverLosersHaveReason ? "是" : "**否**")} |");
        }

        report.AppendLine();
        report.AppendLine(allGood
            ? "结论：所有轮次均为「恰好一个成功」且锁持有区间无重叠。"
            : "结论：**存在不符合预期的轮次**，见上表。");

        if (outPath is not null)
        {
            var full = Path.GetFullPath(outPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllTextAsync(full, report.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);
            output.WriteLine();
            output.WriteLine($"原始数据: {full}");
        }

        return allGood ? 0 : 1;
    }

    /// <summary>worker 进程入口：按作业文件执行一次 acquire 或 lock，把结论作为 JSON 打到 stdout。</summary>
    public static async Task<int> RunWorker(string[] args)
    {
        string? specPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--spec" && i + 1 < args.Length)
            {
                specPath = args[++i];
            }
        }

        if (specPath is null)
        {
            Console.Error.WriteLine("worker 需要 --spec <文件>。");
            return 2;
        }

        var spec = JsonSerializer.Deserialize<WorkerSpec>(await File.ReadAllTextAsync(specPath).ConfigureAwait(false), Json)
            ?? throw new InvalidOperationException("作业文件为空。");

        // 对齐开始时刻：跨进程竞态靠它，而不是靠进程启动顺序。
        var wait = spec.StartAtUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (wait > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(wait)).ConfigureAwait(false);
        }

        var result = new WorkerResult { Ok = true };

        if (spec.Mode == "lock")
        {
            var lockPath = spec.LeasePath + FileLeaseProvider.LockFileSuffix;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(spec.LeasePath))!);

            try
            {
                result.EnterUtc = DateTimeOffset.UtcNow;
                using var handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                await Task.Delay(TimeSpan.FromMilliseconds(spec.HoldMs)).ConfigureAwait(false);
                result.ExitUtc = DateTimeOffset.UtcNow;
                result.Acquired = true;
            }
            catch (IOException ex)
            {
                result.Acquired = false;
                result.Reason = ex.Message;
            }
        }
        else
        {
            var provider = new FileLeaseProvider(spec.LeasePath);

            var lease = await provider
                .TryAcquireAsync(TaskId, TimeSpan.FromMinutes(10), CancellationToken.None)
                .ConfigureAwait(false);

            result.Acquired = lease.Acquired;
            result.Reason = lease.Reason;
        }

        Console.WriteLine(JsonSerializer.Serialize(result, WorkerJson));
        return 0;
    }

    // ---------------------------------------------------------------- 内部

    private sealed class WorkerSpec
    {
        public string Mode { get; set; } = "acquire";

        public string LeasePath { get; set; } = string.Empty;

        public long StartAtUnixMs { get; set; }

        public int HoldMs { get; set; }
    }

    private sealed class WorkerResult
    {
        public bool Ok { get; set; }

        public bool Acquired { get; set; }

        public string? Reason { get; set; }

        public DateTimeOffset? EnterUtc { get; set; }

        public DateTimeOffset? ExitUtc { get; set; }
    }

    private static async Task<List<WorkerResult>> RunWorkersAsync(
        string directory,
        int clients,
        string mode,
        string leasePath,
        int holdMs,
        TextWriter output)
    {
        Directory.CreateDirectory(directory);

        // 统一给 1.2 s 的准备时间：SMB 上进程启动 + 程序集加载远远超过本地，
        // 时间给短了等于「串行跑」，测不出并发。
        var startAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1200;
        var specs = new List<string>(clients);
        var processes = new List<(Process Process, Task<string> StdOut, Task<string> StdErr)>(clients);

        for (var i = 0; i < clients; i++)
        {
            var specPath = Path.Combine(directory, $"spec-{mode}-{i}.json");
            var spec = new WorkerSpec
            {
                Mode = mode,
                LeasePath = leasePath,
                StartAtUnixMs = startAt,
                HoldMs = holdMs,
            };

            await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(spec, Json)).ConfigureAwait(false);
            specs.Add(specPath);

            var (launcher, prefix) = ResolveWorkerLauncher();
            var startInfo = new ProcessStartInfo(launcher)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach (var arg in prefix)
            {
                startInfo.ArgumentList.Add(arg);
            }

            startInfo.ArgumentList.Add("lease-file-worker");
            startInfo.ArgumentList.Add("--spec");
            startInfo.ArgumentList.Add(specPath);

            var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动租约验收子进程。");

            processes.Add((process, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync()));
        }

        var results = new List<WorkerResult>(clients);

        foreach (var (process, stdoutTask, stderrTask) in processes)
        {
            using (process)
            {
                await process.WaitForExitAsync().ConfigureAwait(false);

                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);

                if (process.ExitCode != 0)
                {
                    output.WriteLine($"    ! 子进程退出码 {process.ExitCode}: {Shorten(stderr)}");
                    results.Add(new WorkerResult { Ok = false, Reason = stderr });
                    continue;
                }

                var parsed = TryParseResult(stdout);

                if (parsed is null)
                {
                    output.WriteLine($"    ! 子进程输出无法解析: {Shorten(stdout)}");
                    results.Add(new WorkerResult { Ok = false, Reason = stdout });
                    continue;
                }

                results.Add(parsed);
            }
        }

        return results;
    }

    private static WorkerResult? TryParseResult(string stdout)
    {
        // worker 输出是**一行** JSON（见 WorkerJson）。这里仍容两件事：
        // 被别的日志/shell 提示包住的输出、以及多行输出（历史格式）。
        var text = stdout.Trim();

        if (text.Length == 0)
        {
            return null;
        }

        if (text.StartsWith('{'))
        {
            var whole = TryDeserialize(text);
            if (whole is not null)
            {
                return whole;
            }
        }

        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();

            if (!trimmed.StartsWith('{'))
            {
                continue;
            }

            var parsed = TryDeserialize(trimmed);
            if (parsed is not null)
            {
                return parsed;
            }
        }

        return null;
    }

    private static WorkerResult? TryDeserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WorkerResult>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>种一个**已经过期**的租约：用过去的时钟让 <c>ExpiresAtUtc</c> 落在很久以前。</summary>
    private static async Task SeedExpiredLeaseAsync(string leasePath)
    {
        var past = new FixedTimeProvider(DateTimeOffset.UtcNow - TimeSpan.FromHours(2));
        var seeder = new FileLeaseProvider(leasePath, past, TimeSpan.Zero);

        var seeded = await seeder
            .TryAcquireAsync(TaskId, TimeSpan.FromMinutes(1), CancellationToken.None)
            .ConfigureAwait(false);

        if (!seeded.Acquired)
        {
            throw new InvalidOperationException($"种过期租约失败：{seeded.Reason}");
        }
    }

    /// <summary>只清自己建的 round 目录；调用方给的 <c>--subdir</c> 之外的东西一概不碰。</summary>
    private static void ResetDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
    }

    private static int CountOverlaps(List<WorkerResult> holds)
    {
        var intervals = holds
            .Where(h => h.Acquired && h.EnterUtc is not null && h.ExitUtc is not null)
            .OrderBy(h => h.EnterUtc)
            .ToList();

        var overlaps = 0;

        for (var i = 1; i < intervals.Count; i++)
        {
            if (intervals[i].EnterUtc < intervals[i - 1].ExitUtc)
            {
                overlaps++;
            }
        }

        return overlaps;
    }

    private static string Shorten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "（无）";
        }

        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= 120 ? single : single[..120] + "…";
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

        var entry = typeof(LeaseFileCommand).Assembly.Location;
        return ("dotnet", [entry]);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
