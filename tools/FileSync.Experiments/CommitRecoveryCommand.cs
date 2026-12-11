using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FileSync.Experiments;

/// <summary>
/// 文件提交与崩溃恢复实验（阶段 0 实验八）。
///
/// 规范来源：docs/v3-文件操作事务与崩溃恢复.md §2 状态机、§3 复制提交协议、§5 启动恢复算法、§9 故障注入测试。
///
/// 每个场景都在独立目录里做一次真实的提交，用崩溃注入点强制终止子进程，
/// 然后由父进程执行启动恢复算法，并检查规范 §9 要求的四条不变量。
/// 恢复动作必须可重复执行，因此每个场景都跑两遍恢复。
/// </summary>
public static class CommitRecoveryCommand
{
    private sealed record Job
    {
        public required string OperationId { get; init; }

        public required string TaskId { get; init; }

        public required string SourcePath { get; init; }

        public required string TargetPath { get; init; }

        public required string TempPath { get; init; }

        public required string TrashPath { get; init; }

        public required string SourceDigest { get; init; }

        public string? OldTargetDigest { get; init; }

        public required bool AtomicReplace { get; init; }

        public required string CrashPoint { get; init; }

        public required string JournalPath { get; init; }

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
                OperationId = fields.GetValueOrDefault("operationId", string.Empty),
                TaskId = fields.GetValueOrDefault("taskId", "task-1"),
                SourcePath = fields.GetValueOrDefault("sourcePath", string.Empty),
                TargetPath = fields.GetValueOrDefault("targetPath", string.Empty),
                TempPath = fields.GetValueOrDefault("tempPath", string.Empty),
                TrashPath = fields.GetValueOrDefault("trashPath", string.Empty),
                SourceDigest = fields.GetValueOrDefault("sourceDigest", string.Empty),
                OldTargetDigest = fields.GetValueOrDefault("oldTargetDigest", string.Empty) is { Length: > 0 } v ? v : null,
                AtomicReplace = fields.GetValueOrDefault("atomicReplace", "1") == "1",
                CrashPoint = fields.GetValueOrDefault("crashPoint", CommitPrototype.CrashPoints.None),
                JournalPath = fields.GetValueOrDefault("journalPath", string.Empty),
            };
        }

        public void Save(string path)
        {
            var lines = new[]
            {
                $"operationId={OperationId}",
                $"taskId={TaskId}",
                $"sourcePath={SourcePath}",
                $"targetPath={TargetPath}",
                $"tempPath={TempPath}",
                $"trashPath={TrashPath}",
                $"sourceDigest={SourceDigest}",
                $"oldTargetDigest={OldTargetDigest}",
                $"atomicReplace={(AtomicReplace ? "1" : "0")}",
                $"crashPoint={CrashPoint}",
                $"journalPath={JournalPath}",
            };

            File.WriteAllLines(path, lines);
        }

        public CommitPrototype.Operation ToOperation() => new()
        {
            OperationId = OperationId,
            TaskId = TaskId,
            SourcePath = SourcePath,
            TargetPath = TargetPath,
            TempPath = TempPath,
            TrashPath = TrashPath,
            SourceDigest = SourceDigest,
            OldTargetDigest = OldTargetDigest,
            AtomicReplace = AtomicReplace,
        };
    }

    private sealed record ScenarioResult(
        string Name,
        string CrashPoint,
        bool WorkerCrashed,
        string JournalState,
        string Decision,
        string Reason,
        string Invariants,
        string SecondPassDecision,
        bool AllPassed);

    // ---------------------------------------------------------------- 父进程

    public static async Task<int> Run(string[] args, TextWriter output)
    {
        string root = string.Empty;
        bool atomic = true;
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
                case "--mode" when i + 1 < args.Length:
                    atomic = args[++i] != "degraded";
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
            root = string.Concat(@"\\", server, @"\", share, @"\commit-lab");
        }

        if (root.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --root 或 --unc-server/--unc-share。");
            return 2;
        }

        Directory.CreateDirectory(root);

        var results = new List<ScenarioResult>();

        // 先跑一次不崩溃的正常路径，确认协议本身可用。
        results.Add(await RunScenarioAsync(root, "happy-path", CommitPrototype.CrashPoints.None, atomic));
        output.WriteLine($"正常路径：{results[^1].Decision} / {results[^1].Invariants}");

        foreach (var crashPoint in CommitPrototype.CrashPoints.All)
        {
            // 覆盖两种起点：目标已存在（有旧版本）与目标不存在（首次创建）。
            results.Add(await RunScenarioAsync(root, "覆盖-旧版本存在", crashPoint, atomic));
            results.Add(await RunScenarioAsync(root, "覆盖-目标不存在", crashPoint, atomic));

            var last = results[^1];
            output.WriteLine(
                $"{crashPoint,-22} 旧版本存在: {last.Decision,-18} | 目标不存在: {results[^2].Decision,-18} "
                + $"不变量={(last.AllPassed && results[^2].AllPassed ? "全部通过" : "有失败")}");
        }

        var markdown = Render(results, root, atomic);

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

        var failures = results.Count(r => !r.AllPassed);
        return failures == 0 ? 0 : 1;
    }

    private static async Task<ScenarioResult> RunScenarioAsync(string root, string variant, string crashPoint, bool atomic)
    {
        var scenarioDir = Path.Combine(root, $"{variant}-{crashPoint}");
        if (Directory.Exists(scenarioDir))
        {
            Directory.Delete(scenarioDir, recursive: true);
        }

        Directory.CreateDirectory(scenarioDir);

        var operationId = Guid.NewGuid().ToString("N");
        var sourcePath = Path.Combine(scenarioDir, "source.bin");
        var targetPath = Path.Combine(scenarioDir, "target.bin");
        var tempPath = Path.Combine(scenarioDir, $"target.bin.filesync-tmp.{operationId}");
        var trashPath = Path.Combine(scenarioDir, ".trash", $"{operationId}-target.bin");
        var journalPath = Path.Combine(scenarioDir, "state", "journal.bin");

        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(trashPath)!);

        // 源端内容：新版本（256 KB，可辨识）。
        var newContent = CreateContent(0xA5, 256 * 1024);
        File.WriteAllBytes(sourcePath, newContent);
        var sourceDigest = CommitPrototype.DigestOf(sourcePath);

        // 目标原有内容：旧版本（64 KB）。
        string? oldDigest = null;
        if (variant.StartsWith("覆盖-旧版本存在", StringComparison.Ordinal))
        {
            var oldContent = CreateContent(0x5A, 64 * 1024);
            File.WriteAllBytes(targetPath, oldContent);
            oldDigest = CommitPrototype.DigestOf(targetPath);
        }

        var job = new Job
        {
            OperationId = operationId,
            TaskId = "task-commit",
            SourcePath = sourcePath,
            TargetPath = targetPath,
            TempPath = tempPath,
            TrashPath = trashPath,
            SourceDigest = sourceDigest,
            OldTargetDigest = oldDigest,
            AtomicReplace = atomic,
            CrashPoint = crashPoint,
            JournalPath = journalPath,
        };

        var jobPath = Path.Combine(scenarioDir, "job.txt");
        var markerPath = Path.Combine(scenarioDir, "crash.marker");
        job.Save(jobPath);

        var crashed = await RunWorkerAsync(jobPath, markerPath);

        var operation = job.ToOperation();
        var first = await CommitPrototype.RecoverAsync(operation, journalPath);
        var invariants = CommitPrototype.CheckInvariants(operation, journalPath, false);

        // 恢复必须可重复执行：再跑一遍，结果不得更差。
        var second = await CommitPrototype.RecoverAsync(operation, journalPath);
        var invariantsAfterSecond = CommitPrototype.CheckInvariants(operation, journalPath, false);

        var allPassed = invariants.All(i => i.Passed)
            && invariantsAfterSecond.All(i => i.Passed)
            && !invariantsAfterSecond.Any(i => !i.Passed && invariants.All(x => x.Passed));

        return new ScenarioResult(
            variant,
            crashPoint,
            crashed,
            first.JournalState,
            first.Decision.ToString(),
            first.Reason,
            CommitPrototype.FormatInvariantResults(invariants),
            second.Decision.ToString(),
            allPassed);
    }

    private static byte[] CreateContent(byte value, int length)
    {
        var data = new byte[length];
        Array.Fill(data, value);
        return data;
    }

    private static async Task<bool> RunWorkerAsync(string jobPath, string markerPath)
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
            startInfo.ArgumentList.Add(Path.GetFileName(Environment.GetCommandLineArgs()[0]));
        }

        startInfo.ArgumentList.Add("commit-worker");
        startInfo.ArgumentList.Add("--job");
        startInfo.ArgumentList.Add(jobPath);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("无法启动提交工作进程。");
        }

        // 工作进程到达崩溃点后会写下标记并停住；此时由父进程强制结束它，
        // 得到与真实崩溃一致的效果（不执行 finally、不刷盘、无错误对话框）。
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var crashed = false;

        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(markerPath))
            {
                crashed = true;
                break;
            }

            if (process.HasExited)
            {
                break;
            }

            await Task.Delay(20);
        }

        if (crashed && !process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        await process.StandardOutput.ReadToEndAsync();
        await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return crashed;
    }

    // ---------------------------------------------------------------- 子进程

    public static async Task<int> RunWorker(string[] args, TextWriter output)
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
        var markerPath = Path.Combine(Path.GetDirectoryName(jobPath)!, "crash.marker");
        await CommitPrototype.ExecuteAsync(job.ToOperation(), job.JournalPath, job.CrashPoint, markerPath).ConfigureAwait(false);
        return 0;
    }

    // ---------------------------------------------------------------- 报告

    private static string Render(IReadOnlyList<ScenarioResult> results, string root, bool atomic)
    {
        var builder = new StringBuilder();

        builder.AppendLine("# 实验结论：文件提交协议与崩溃恢复");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。");
        builder.AppendLine("> 本实验不改规范文档，只提供实现依据。");
        builder.AppendLine();
        builder.AppendLine($"- 工作目录：`{root}`");
        builder.AppendLine($"- 提交原语：{(atomic ? "原子替换（NTFS，FileRenameInfoEx）" : "降级协议（先移旧版本再改名）")}");
        builder.AppendLine();
        builder.AppendLine("## 场景结果");
        builder.AppendLine();
        builder.AppendLine("| 场景 | 崩溃点 | 子进程崩溃 | 日志末状态 | 恢复判定 | 判定依据 | 不变量 | 二次恢复 |");
        builder.AppendLine("|---|---|---|---|---|---|---|---|");

        foreach (var result in results)
        {
            builder.AppendLine(
                $"| {result.Name} | {result.CrashPoint} | {(result.WorkerCrashed ? "是" : "否")} | {result.JournalState} | "
                + $"{result.Decision} | {Escape(result.Reason)} | {Escape(result.Invariants)} | {result.SecondPassDecision} |");
        }

        var failed = results.Where(r => !r.AllPassed).ToArray();
        builder.AppendLine();
        builder.AppendLine("## 汇总");
        builder.AppendLine();
        builder.AppendLine($"- 场景总数：{results.Count}");
        builder.AppendLine($"- 不变量失败场景数：{failed.Length}");

        foreach (var failure in failed)
        {
            builder.AppendLine($"- 失败：`{failure.Name} / {failure.CrashPoint}` → {failure.Invariants}");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static string Escape(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);
}
