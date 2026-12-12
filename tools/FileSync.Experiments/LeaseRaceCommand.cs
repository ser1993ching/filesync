using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FileSync.Experiments;

/// <summary>
/// NAS 任务租约与双客户端竞争实验。
///
/// 规范来源：docs/v3-NAS与本地文件系统适配层.md §8 多客户端任务租约。
/// 要回答的问题：
///   1. 多个客户端并发抢占同一个任务租约时，是否恰好只有一个成功？
///   2. 持有者续租时，读者会不会读到半写的租约？
///   3. 非持有者能否误删租约？
///   4. 过期租约的接管是否需要二次确认？
///
/// 竞争用多个独立进程模拟（跨客户端），因此必须把参数经由作业文件传递：
/// UNC 路径经命令行与 Git Bash 传递会被折叠掉反斜杠。
/// </summary>
public static class LeaseRaceCommand
{
    private const string LeaseVersion = "1";

    /// <summary>租约记录的固定长度。定长才能用原地覆盖续租，而不会改变文件长度。</summary>
    private const int LeaseRecordSize = 512;

    // ---------------------------------------------------------------- 租约记录

    private sealed record LeaseRecord(
        string TaskId,
        string OwnerId,
        string LeaseId,
        string Instance,
        DateTimeOffset HeartbeatUtc,
        DateTimeOffset ExpiresUtc,
        string Version);

    private static string Serialize(LeaseRecord lease) => string.Join(
        "\n",
        $"version={lease.Version}",
        $"taskId={lease.TaskId}",
        $"ownerId={lease.OwnerId}",
        $"leaseId={lease.LeaseId}",
        $"instance={lease.Instance}",
        $"heartbeatUtc={lease.HeartbeatUtc.ToUnixTimeMilliseconds()}",
        $"expiresUtc={lease.ExpiresUtc.ToUnixTimeMilliseconds()}");

    /// <summary>定长记录：内容不足时用空格补齐，保证原地覆盖不改变文件长度。</summary>
    private static byte[] SerializePadded(LeaseRecord lease)
    {
        var text = Serialize(lease);
        var size = Math.Max(LeaseRecordSize, text.Length + 1);
        return Encoding.UTF8.GetBytes(text.PadRight(size, ' '));
    }

    /// <summary>解析租约记录。任何字段缺失或格式错误都算"读到半写租约"。</summary>
    private static LeaseRecord? TryParse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in content.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                // 定长记录的填充区，忽略。
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                return null;
            }

            fields[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        if (!fields.TryGetValue("version", out var version)
            || !fields.TryGetValue("taskId", out var taskId)
            || !fields.TryGetValue("ownerId", out var ownerId)
            || !fields.TryGetValue("leaseId", out var leaseId)
            || !fields.TryGetValue("instance", out var instance)
            || !fields.TryGetValue("heartbeatUtc", out var heartbeat)
            || !fields.TryGetValue("expiresUtc", out var expires)
            || !long.TryParse(heartbeat, NumberStyles.Integer, CultureInfo.InvariantCulture, out var heartbeatMs)
            || !long.TryParse(expires, NumberStyles.Integer, CultureInfo.InvariantCulture, out var expiresMs))
        {
            return null;
        }

        return new LeaseRecord(
            taskId,
            ownerId,
            leaseId,
            instance,
            DateTimeOffset.FromUnixTimeMilliseconds(heartbeatMs),
            DateTimeOffset.FromUnixTimeMilliseconds(expiresMs),
            version);
    }

    // ---------------------------------------------------------------- 作业文件

    private sealed class Job
    {
        public string Root { get; init; } = string.Empty;

        public string LeasePath { get; init; } = string.Empty;

        public string Mode { get; init; } = string.Empty;

        public string ResultPath { get; init; } = string.Empty;

        public string TaskId { get; init; } = string.Empty;

        public string LeaseId { get; init; } = string.Empty;

        public int DurationSeconds { get; init; }

        public int GraceSeconds { get; init; }

        /// <summary>是否在退出时释放租约。释放路径本身也要被验证，因此可关闭。</summary>
        public bool ReleaseOnExit { get; init; } = true;

        /// <summary>所有竞争者等待到同一时刻再发起抢占，保证真的形成竞争。</summary>
        public long StartAtUtcTicks { get; init; }

        public static Job Load(string path)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadAllLines(path))
            {
                var separator = line.IndexOf('=');
                if (separator > 0)
                {
                    fields[line[..separator]] = line[(separator + 1)..];
                }
            }

            return new Job
            {
                Root = fields.GetValueOrDefault("root", string.Empty),
                LeasePath = fields.GetValueOrDefault("leasePath", string.Empty),
                Mode = fields.GetValueOrDefault("mode", "acquire"),
                ResultPath = fields.GetValueOrDefault("resultPath", string.Empty),
                TaskId = fields.GetValueOrDefault("taskId", string.Empty),
                LeaseId = fields.GetValueOrDefault("leaseId", string.Empty),
                DurationSeconds = int.Parse(fields.GetValueOrDefault("durationSeconds", "5"), CultureInfo.InvariantCulture),
                GraceSeconds = int.Parse(fields.GetValueOrDefault("graceSeconds", "2"), CultureInfo.InvariantCulture),
                StartAtUtcTicks = long.Parse(fields.GetValueOrDefault("startAtUtcTicks", "0"), CultureInfo.InvariantCulture),
                ReleaseOnExit = fields.GetValueOrDefault("releaseOnExit", "1") == "1",
            };
        }

        public void Save(string path)
        {
            var lines = new[]
            {
                $"root={Root}",
                $"leasePath={LeasePath}",
                $"mode={Mode}",
                $"resultPath={ResultPath}",
                $"taskId={TaskId}",
                $"leaseId={LeaseId}",
                $"durationSeconds={DurationSeconds}",
                $"graceSeconds={GraceSeconds}",
                $"startAtUtcTicks={StartAtUtcTicks}",
                $"releaseOnExit={(ReleaseOnExit ? "1" : "0")}",
            };

            File.WriteAllLines(path, lines);
        }

        /// <summary>等到约定的起跑时刻，保证多个客户端真正同时发起抢占。</summary>
        public void WaitForStart()
        {
            if (StartAtUtcTicks <= 0)
            {
                return;
            }

            while (DateTime.UtcNow.Ticks < StartAtUtcTicks)
            {
                Thread.Sleep(2);
            }
        }
    }

    // ---------------------------------------------------------------- 父进程

    public static async Task<int> Run(string[] args, TextWriter output)
    {
        string root = string.Empty;
        string leaseName = "task.lease";
        int workers = 4;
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
                case "--unc-server" when i + 1 < args.Length:
                    server = args[++i];
                    break;
                case "--unc-share" when i + 1 < args.Length:
                    share = args[++i];
                    break;
                case "--lease-name" when i + 1 < args.Length:
                    leaseName = args[++i];
                    break;
                case "--workers" when i + 1 < args.Length:
                    workers = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--out" when i + 1 < args.Length:
                    outputPath = args[++i];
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

            // 命令行里直接写 UNC 会被 shell 转义破坏，所以在进程内拼接。
            root = string.Concat(@"\\", server, @"\", share);
        }

        if (root.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --root 或 --unc-server/--unc-share。");
            return 2;
        }

        var work = Path.Combine(Path.GetTempPath(), "filesync-lease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);

        Directory.CreateDirectory(root);

        var leasePath = Path.Combine(root, leaseName);
        var taskId = Guid.NewGuid().ToString("N");
        var observations = new List<string>();

        try
        {
            // 场景一：并发抢占。
            TryDeleteLease(leasePath);
            observations.Add(RunAcquireRaceAsync(work, root, leasePath, taskId, workers));

            // 场景二：续租期间的读取一致性。
            observations.Add(await RunRenewConsistencyAsync(work, root, leasePath, taskId));

            // 场景三：非持有者释放。
            observations.Add(RunForeignRelease(leasePath));

            // 场景四：过期接管。
            observations.Add(RunTakeoverAsync(work, root, leasePath, taskId));

            TryDeleteLease(leasePath);
        }
        finally
        {
            TryDeleteDirectory(work);
        }

        var markdown = Render(observations, root);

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

    private static string RunAcquireRaceAsync(string work, string root, string leasePath, string taskId, int workers)
    {
        var results = new List<string>();
        var startAt = DateTime.UtcNow.AddSeconds(1).Ticks;

        for (var w = 0; w < workers; w++)
        {
            var resultPath = Path.Combine(work, $"acquire-{w}.txt");
            var workerJobPath = Path.Combine(work, $"job-acquire-{w}.txt");
            var job = new Job
            {
                Root = root,
                LeasePath = leasePath,
                Mode = "acquire",
                ResultPath = resultPath,
                TaskId = taskId,
                StartAtUtcTicks = startAt,
            };

            // 每个 worker 一份独立作业文件：共用一份会导致它们互相覆盖结果路径。
            job.Save(workerJobPath);
            StartWorker(workerJobPath);
        }

        for (var w = 0; w < workers; w++)
        {
            results.Add(WaitForResult(Path.Combine(work, $"acquire-{w}.txt")));
        }

        var winners = results.Count(r => r.StartsWith("WON", StringComparison.Ordinal));

        return $"并发抢占：{workers} 个独立客户端同时抢占同一个租约，成功 {winners} 个，"
            + $"失败 {results.Count - winners} 个（结果：{string.Join(" | ", results)}）";
    }

    private static async Task<string> RunRenewConsistencyAsync(string work, string root, string leasePath, string taskId)
    {
        var observations = new List<string>();

        // 两种读者共享模式都要测：
        //   read       —— 默认 File.ReadAllText（FileShare.Read），会挡住续租方的改名替换；
        //   read-share —— 显式 FileShare.ReadWrite|Delete，不挡续租方。
        foreach (var readerMode in new[] { "read", "read-share" })
        {
            TryDeleteLease(leasePath);

            var holderJob = Path.Combine(work, $"job-renew-{readerMode}.txt");
            var holderResult = Path.Combine(work, $"renew-{readerMode}.txt");
            var holder = new Job
            {
                Root = root,
                LeasePath = leasePath,
                Mode = "renew",
                ResultPath = holderResult,
                TaskId = taskId,
                DurationSeconds = 6,
                ReleaseOnExit = false,
            };

            holder.Save(holderJob);
            var holderProcess = StartWorker(holderJob);

            await Task.Delay(500);

            var readerJob = Path.Combine(work, $"job-read-{readerMode}.txt");
            var readerResult = Path.Combine(work, $"read-{readerMode}.txt");
            var reader = new Job
            {
                Root = root,
                LeasePath = leasePath,
                Mode = readerMode,
                ResultPath = readerResult,
                TaskId = taskId,
                DurationSeconds = 5,
            };

            reader.Save(readerJob);
            StartWorker(readerJob);

            var readOutcome = WaitForResult(readerResult);
            holderProcess.WaitForExit();
            var renewOutcome = WaitForResult(holderResult);

            observations.Add($"读者模式 {readerMode}：持有者 {renewOutcome}；读者 {readOutcome}");
        }

        // 租约保留给后续的"非持有者释放"场景使用。

        return $"续租一致性：{string.Join("；", observations)}";
    }

    private static string RunForeignRelease(string leasePath)
    {
        var lease = TryReadLease(leasePath);
        if (lease is null)
        {
            return "非持有者释放：租约文件不存在，无法验证";
        }

        // 模拟另一个客户端持有错误的 LeaseId 试图释放。
        var foreign = new LeaseRecord(
            lease.TaskId,
            lease.OwnerId,
            Guid.NewGuid().ToString("N"),
            lease.Instance,
            lease.HeartbeatUtc,
            lease.ExpiresUtc,
            lease.Version);

        var refused = !TryRelease(leasePath, foreign);
        var stillPresent = File.Exists(leasePath);

        return $"非持有者释放：携带不匹配的 LeaseId 释放被拒绝={refused}，租约文件仍在={stillPresent}";
    }

    private static string RunTakeoverAsync(string work, string root, string leasePath, string taskId)
    {
        TryDeleteLease(leasePath);

        // 写入一个已经过期的租约，模拟持有者失联。
        var expired = new LeaseRecord(
            taskId,
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            "dead-holder",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            DateTimeOffset.UtcNow.AddMinutes(-5),
            LeaseVersion);

        WriteLease(leasePath, expired);

        var jobPath = Path.Combine(work, "job-takeover.txt");
        var resultPath = Path.Combine(work, "takeover.txt");
        var job = new Job
        {
            Root = root,
            LeasePath = leasePath,
            Mode = "takeover",
            ResultPath = resultPath,
            TaskId = taskId,
            GraceSeconds = 2,
        };

        job.Save(jobPath);
        StartWorker(jobPath);

        var outcome = WaitForResult(resultPath);
        var after = TryReadLease(leasePath);

        TryDeleteLease(leasePath);

        return $"过期接管：{outcome}；接管后租约持有者已更替={after is not null && after.LeaseId != expired.LeaseId}";
    }

    // ---------------------------------------------------------------- 子进程

    public static int RunWorker(string[] args, TextWriter output)
    {
        string jobPath = string.Empty;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--job" && i + 1 < args.Length)
            {
                jobPath = args[++i];
            }
        }

        if (jobPath.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --job。");
            return 2;
        }

        var job = Job.Load(jobPath);
        job.WaitForStart();

        var result = job.Mode switch\n        {
            "acquire" => WorkerAcquire(job),
            "renew" => WorkerRenew(job),
            "read" or "read-share" => WorkerRead(job),
            "takeover" => WorkerTakeover(job),
            _ => "UNKNOWN_MODE",
        };

        File.WriteAllText(job.ResultPath, result);
        return 0;
    }

    private static string WorkerAcquire(Job job)
    {
        var lease = new LeaseRecord(
            job.TaskId,
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            $"{Environment.MachineName}:{Environment.ProcessId}",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5),
            LeaseVersion);

        try
        {
            // CREATE_NEW 是原子的：并发抢占时只有一个客户端能成功。
            using (var stream = new FileStream(job.LeasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = SerializePadded(lease);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            return $"WON {lease.LeaseId}";
        }
        catch (IOException ex)
        {
            return $"LOST {ex.GetType().Name} Win32={ex.HResult & 0xFFFF}";
        }
    }

    private static string WorkerRenew(Job job)
    {
        // 持有者自己先抢占租约，再在租期内反复续租。
        var lease = new LeaseRecord(
            job.TaskId,
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            $"{Environment.MachineName}:{Environment.ProcessId}",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5),
            LeaseVersion);

        try
        {
            using (var stream = new FileStream(job.LeasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = SerializePadded(lease);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
        }
        catch (IOException ex)
        {
            return $"ACQUIRE_FAILED Win32={ex.HResult & 0xFFFF}";
        }

        var renewals = 0;
        var replaceFailures = 0;
        var inPlaceWrites = 0;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(job.DurationSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            lease = lease with
            {
                HeartbeatUtc = DateTimeOffset.UtcNow,
                ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5),
            };

            // 先试原子替换（写临时文件 + 改名）。目标被读者占用时会失败。
            if (TryAtomicReplace(job.LeasePath, SerializePadded(lease)))
            {
                renewals++;
            }
            else
            {
                replaceFailures++;

                // 降级：定长原地覆盖。读者可能读到撕裂内容，必须实测。
                if (TryInPlaceWrite(job.LeasePath, SerializePadded(lease)))
                {
                    inPlaceWrites++;
                }
            }

            Thread.Sleep(50);
        }

        var released = job.ReleaseOnExit && TryRelease(job.LeasePath, lease);

        return $"RENEWED {renewals} REPLACE_FAILED {replaceFailures} INPLACE {inPlaceWrites} RELEASED {released}";
    }

    private static string WorkerRead(Job job)
    {
        var reads = 0;
        var malformed = 0;
        var missing = 0;
        var busy = 0;
        var other = 0;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(job.DurationSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            reads++;

            string content;
            try
            {
                content = job.Mode == "read-share"
                    ? ReadWithSharedAccess(job.LeasePath)
                    : File.ReadAllText(job.LeasePath);
            }
            catch (IOException ex)
            {
                var code = ex.HResult & 0xFFFF;
                if (code is 2 or 3)
                {
                    missing++;
                }
                else if (code is 5 or 32 or 33)
                {
                    busy++;
                }
                else
                {
                    other++;
                }

                continue;
            }

            if (TryParse(content) is null)
            {
                malformed++;
            }
        }

        return $"READS {reads} MALFORMED {malformed} MISSING {missing} BUSY {busy} OTHER {other}";
    }

    private static string WorkerTakeover(Job job)
    {
        var lease = TryReadLease(job.LeasePath);
        if (lease is null)
        {
            return "NO_LEASE";
        }

        if (lease.ExpiresUtc > DateTimeOffset.UtcNow)
        {
            return $"REFUSED_EXPIRED_CHECK lease still valid until {lease.ExpiresUtc:O}";
        }

        // 二次确认：等待宽限后再读一次，确认旧持有者的心跳没有推进。
        Thread.Sleep(TimeSpan.FromSeconds(job.GraceSeconds));

        var recheck = TryReadLease(job.LeasePath);
        if (recheck is null)
        {
            return "REFUSED_LEASE_VANISHED";
        }

        if (recheck.HeartbeatUtc > lease.HeartbeatUtc)
        {
            return $"REFUSED_STILL_ALIVE heartbeat advanced to {recheck.HeartbeatUtc:O}";
        }

        var taken = new LeaseRecord(
            job.TaskId,
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            $"{Environment.MachineName}:{Environment.ProcessId}",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5),
            LeaseVersion);

        return WriteLease(job.LeasePath, taken) ? $"TOOK_OVER {taken.LeaseId}" : "TAKEOVER_FAILED";
    }

    // ---------------------------------------------------------------- 辅助

    private static Process StartWorker(string jobPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty);
        if (processName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // 以 `dotnet run` 启动时需要补上托管程序集路径。
            startInfo.ArgumentList.Add(Path.GetFileName(Environment.GetCommandLineArgs()[0]));
        }

        startInfo.ArgumentList.Add("lease-worker");
        startInfo.ArgumentList.Add("--job");
        startInfo.ArgumentList.Add(jobPath);

        var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("无法启动工作进程。");
        }

        return process;
    }

    private static string WaitForResult(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    var content = File.ReadAllText(path);
                    if (content.Length > 0)
                    {
                        return content.Trim();
                    }
                }
                catch (IOException)
                {
                }
            }

            Thread.Sleep(50);
        }

        return "TIMEOUT";
    }

    /// <summary>以共享方式读取租约：允许其它进程同时改写，不挡续租方。</summary>
    private static string ReadWithSharedAccess(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static LeaseRecord? TryReadLease(string path)
    {
        try
        {
            return TryParse(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>写租约：先写临时文件再改名，避免读者看到半写内容。</summary>
    private static bool WriteLease(string path, LeaseRecord lease)
    {
        return TryAtomicReplace(path, SerializePadded(lease));
    }

    /// <summary>原子替换：写临时文件后改名覆盖。目标被打开时在 NTFS 上会失败。</summary>
    private static bool TryAtomicReplace(string path, byte[] content)
    {
        var temp = path + ".tmp." + Guid.NewGuid().ToString("N");

        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>降级续租：定长原地覆盖。读者可能读到撕裂内容。</summary>
    private static bool TryInPlaceWrite(string path, byte[] content)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(content, 0, content.Length);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>释放租约：只有 LeaseId 匹配才能删除。</summary>
    private static bool TryRelease(string path, LeaseRecord lease)
    {
        var current = TryReadLease(path);
        if (current is null || !string.Equals(current.LeaseId, lease.LeaseId, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void TryDeleteLease(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Render(IReadOnlyList<string> observations, string root)
    {
        var builder = new StringBuilder();

        builder.AppendLine("# 实验结论：NAS 任务租约与双客户端竞争");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。");
        builder.AppendLine("> 本实验不改规范文档，只提供实现依据。");
        builder.AppendLine();
        builder.AppendLine($"- 租约目录：`{root}`");
        builder.AppendLine();
        builder.AppendLine("## 观测结果");
        builder.AppendLine();
        builder.AppendLine("| 场景 | 观测 |");
        builder.AppendLine("|---|---|");

        foreach (var observation in observations)
        {
            builder.AppendLine($"| {Escape(observation)} | |");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static string Escape(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);
}
