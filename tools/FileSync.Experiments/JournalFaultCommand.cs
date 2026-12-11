using System.Diagnostics;
using FileSync.Abstractions.State;
using FileSync.Storage.Journal;
using FileSync.Storage.Layout;
using FileSync.Storage.Snapshots;

namespace FileSync.Experiments;

/// <summary>单个故障注入场景的结论。</summary>
public sealed record ScenarioResult
{
    public required string Name { get; init; }

    public required bool Passed { get; init; }

    public required string Evidence { get; init; }
}

/// <summary>
/// Journal 半写 / 崩溃恢复实验。
///
/// 目标：证明"尾部半写可截断、中间损坏停机诊断、提交顺序不丢数据"这些结论，
/// 而不是把它们当作假设。
/// </summary>
public static class JournalFaultCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string? root = null;
        string? outputPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outputPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        root ??= Path.Combine(Path.GetTempPath(), "filesync-experiments", "journal");

        var workRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);

        var results = new List<ScenarioResult>
        {
            await TailTruncationIsRecoverableAsync(workRoot).ConfigureAwait(false),
            await MidFileCorruptionStopsReplayAsync(workRoot).ConfigureAwait(false),
            await LostRecordIsDetectedAsync(workRoot).ConfigureAwait(false),
            await AppendNeverRewritesHistoryAsync(workRoot).ConfigureAwait(false),
            await CrashMidWriteYieldsCleanPrefixAsync(workRoot).ConfigureAwait(false),
            await SnapshotCommitIsAtomicAsync(workRoot).ConfigureAwait(false),
            await ReplayMemoryIsBoundedAsync(workRoot).ConfigureAwait(false),
        };

        try
        {
            Directory.Delete(workRoot, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        var markdown = Render(results);
        if (outputPath is null)
        {
            output.Write(markdown);
        }
        else
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(outputPath, markdown, new System.Text.UTF8Encoding(false));
            output.WriteLine($"报告已写入: {Path.GetFullPath(outputPath)}");
        }

        return results.All(r => r.Passed) ? 0 : 1;
    }

    // ---------------------------------------------------------------- 场景

    private static async Task<ScenarioResult> TailTruncationIsRecoverableAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "tail");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "segment-000001.log");

        var expected = new List<long>();
        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 20; i++)
            {
                var record = await writer.AppendAsync(StateRecordType.OperationCompleted, "task-tail", new byte[64], CancellationToken.None);
                expected.Add(record.Sequence);
            }
        }

        var fullLength = new FileInfo(path).Length;
        var boundaries = new HashSet<int>(ComputeRecordBoundaries(await File.ReadAllBytesAsync(path))) { 0 };
        var failures = new List<string>();
        var truncatedOffsets = 0;
        var boundaryOffsets = 0;

        // 遍历每一个可能的截断偏移：文件很短，全覆盖比抽样更有说服力。
        for (var offset = 0; offset <= fullLength; offset++)
        {
            var copy = Path.Combine(directory, "probe.log");
            File.Copy(path, copy, overwrite: true);
            using (var stream = new FileStream(copy, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(offset);
            }

            var reader = new JournalReader(copy);
            var sequences = new List<long>();
            await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
            {
                sequences.Add(record.Sequence);
            }

            var diagnosis = reader.Diagnosis;

            if (!IsPrefix(sequences, expected))
            {
                failures.Add($"偏移 {offset}: 重放结果不是原始序列的前缀");
                continue;
            }

            // 截断点落在记录边界时，尾部没有半条记录，文件本身就是完整的。
            var onBoundary = boundaries.Contains(offset);
            if (onBoundary)
            {
                boundaryOffsets++;
                if (!diagnosis.IsHealthy)
                {
                    failures.Add($"偏移 {offset}: 落在记录边界却报告不健康（{diagnosis.CorruptReason}）");
                    continue;
                }
            }
            else
            {
                truncatedOffsets++;
                if (diagnosis.TruncatedBytes == 0)
                {
                    failures.Add($"偏移 {offset}: 记录中间截断却未报告 TruncatedBytes");
                    continue;
                }
            }

            var recovery = await new JournalReader(copy).RecoverAsync(CancellationToken.None);
            if (!recovery.IsHealthy)
            {
                failures.Add($"偏移 {offset}: 截断恢复后仍不健康（{recovery.CorruptReason}）");
                continue;
            }

            var afterRecovery = new JournalReader(copy);
            var recoveredSequences = new List<long>();
            await foreach (var record in afterRecovery.ReplayAsync(0, CancellationToken.None))
            {
                recoveredSequences.Add(record.Sequence);
            }

            if (!IsPrefix(recoveredSequences, expected) || !afterRecovery.Diagnosis.IsHealthy)
            {
                failures.Add($"偏移 {offset}: 截断恢复后重放仍不健康");
            }
        }

        return new ScenarioResult
        {
            Name = "尾部半写可截断到最后一条完整记录",
            Passed = failures.Count == 0,
            Evidence = failures.Count == 0
                ? $"对 {fullLength + 1} 个截断偏移逐一验证：{truncatedOffsets} 个落在记录中间的偏移全部报告 TruncatedBytes 并可截断恢复，{boundaryOffsets} 个落在记录边界的偏移报告健康；恢复后重放结果始终是原始序列的前缀。"
                : $"失败 {failures.Count} 项：{string.Join("；", failures.Take(3))}",
        };
    }

    private static async Task<ScenarioResult> MidFileCorruptionStopsReplayAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "corrupt");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "segment-000001.log");

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 20; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task-corrupt", new byte[64], CancellationToken.None);
            }
        }

        var bytes = await File.ReadAllBytesAsync(path);
        var boundaries = ComputeRecordBoundaries(bytes);

        // 破坏第 6 条记录的 payload 中间的一个字节。
        var targetRecordStart = boundaries[4];
        var targetOffset = targetRecordStart + JournalFormat.HeaderSize + 8;
        bytes[targetOffset] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes);

        var reader = new JournalReader(path);
        var sequences = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            sequences.Add(record.Sequence);
        }

        var diagnosis = reader.Diagnosis;
        var stoppedAtCorruption = diagnosis.CorruptAtOffset == targetRecordStart
            && diagnosis.RequiresReadOnlyDiagnosis
            && sequences.Count == 5;

        // 恢复动作不得在中间损坏时截断文件。
        var lengthBefore = new FileInfo(path).Length;
        var recovery = await new JournalReader(path).RecoverAsync(CancellationToken.None);
        var lengthAfter = new FileInfo(path).Length;

        return new ScenarioResult
        {
            Name = "中间损坏停机并要求只读诊断（不得跳过继续写）",
            Passed = stoppedAtCorruption && lengthBefore == lengthAfter,
            Evidence =
                $"在第 6 条记录 payload 内翻转一个字节：重放停在偏移 {diagnosis.CorruptAtOffset}（期望 {targetRecordStart}），" +
                $"已产出 {sequences.Count} 条记录（期望 5），损坏原因『{diagnosis.CorruptReason}』；" +
                $"恢复前后文件长度 {lengthBefore} → {lengthAfter}（中间损坏不得截断）。",
        };
    }

    private static async Task<ScenarioResult> LostRecordIsDetectedAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "lost");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "segment-000001.log");

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 10; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task-lost", new byte[32], CancellationToken.None);
            }
        }

        var bytes = await File.ReadAllBytesAsync(path);
        var boundaries = ComputeRecordBoundaries(bytes);

        // 物理删除第 4 条记录，模拟记录丢失（不是半写）。
        var start = boundaries[2];
        var end = boundaries[3];
        var withoutRecord = bytes.AsSpan(0, start).ToArray()
            .Concat(bytes.AsSpan(end).ToArray())
            .ToArray();
        await File.WriteAllBytesAsync(path, withoutRecord);

        var reader = new JournalReader(path);
        var sequences = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            sequences.Add(record.Sequence);
        }

        var diagnosis = reader.Diagnosis;

        return new ScenarioResult
        {
            Name = "记录丢失导致序号不连续时必须停机",
            Passed = diagnosis.RequiresReadOnlyDiagnosis && diagnosis.CorruptAtOffset == start && sequences.Count == 3,
            Evidence =
                $"物理删除第 4 条记录后重放：停在偏移 {diagnosis.CorruptAtOffset}（期望 {start}），已产出 {sequences.Count} 条（期望 3），原因『{diagnosis.CorruptReason}』。",
        };
    }

    private static async Task<ScenarioResult> AppendNeverRewritesHistoryAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "appendonly");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "segment-000001.log");

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 10; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task-append", new byte[128], CancellationToken.None);
            }
        }

        var lengthAfterFirst = new FileInfo(path).Length;
        var prefixHash = HashPrefix(path, lengthAfterFirst);

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 10; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task-append", new byte[128], CancellationToken.None);
            }
        }

        var finalLength = new FileInfo(path).Length;
        var prefixHashAfter = HashPrefix(path, lengthAfterFirst);

        return new ScenarioResult
        {
            Name = "追加式写入：不原地改写历史记录",
            Passed = prefixHash == prefixHashAfter && finalLength > lengthAfterFirst,
            Evidence =
                $"前 {lengthAfterFirst} 字节的哈希在追加 10 条记录前后均为 {prefixHash}；文件长度 {lengthAfterFirst} → {finalLength}。",
        };
    }

    private static async Task<ScenarioResult> CrashMidWriteYieldsCleanPrefixAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "crash");
        Directory.CreateDirectory(directory);

        var exitCode = await RunCrashWorkerAsync(directory, "journal", TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        if (exitCode != 0)
        {
            return new ScenarioResult
            {
                Name = "进程被强杀后重放得到干净前缀",
                Passed = false,
                Evidence = $"崩溃模拟子进程未能按预期运行（退出码 {exitCode}）。",
            };
        }

        var path = Path.Combine(directory, "journal", "segment-000001.log");
        if (!File.Exists(path))
        {
            return new ScenarioResult
            {
                Name = "进程被强杀后重放得到干净前缀",
                Passed = false,
                Evidence = "子进程未留下 journal 文件。",
            };
        }

        var length = new FileInfo(path).Length;
        var reader = new JournalReader(path);
        var sequences = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            sequences.Add(record.Sequence);
        }

        var diagnosis = reader.Diagnosis;

        var contiguous = true;
        for (var i = 0; i < sequences.Count; i++)
        {
            if (sequences[i] != i + 1)
            {
                contiguous = false;
                break;
            }
        }

        var recovery = await new JournalReader(path).RecoverAsync(CancellationToken.None);
        var afterRecovery = new JournalReader(path);
        var recoveredCount = 0;
        await foreach (var record in afterRecovery.ReplayAsync(0, CancellationToken.None))
        {
            recoveredCount++;
        }

        return new ScenarioResult
        {
            Name = "进程被强杀后重放得到干净前缀",
            Passed = contiguous && sequences.Count > 0 && afterRecovery.Diagnosis.IsHealthy && recoveredCount == sequences.Count,
            Evidence =
                $"强杀后 journal 长度 {length} 字节；重放得到 {sequences.Count} 条记录，序号连续={contiguous}，" +
                $"诊断『{string.Join("；", diagnosis.Diagnostics)}』；截断恢复后重放 {recoveredCount} 条且状态健康={afterRecovery.Diagnosis.IsHealthy}。",
        };
    }

    private static async Task<ScenarioResult> SnapshotCommitIsAtomicAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "snapshot");
        Directory.CreateDirectory(directory);

        var layout = new StateLayout { DataRoot = directory };
        var store = new SnapshotStore(layout);

        var first = await store.WriteSnapshotAsync(1, new byte[4096], CancellationToken.None).ConfigureAwait(false);
        var manifestBefore = await store.ReadManifestAsync(CancellationToken.None).ConfigureAwait(false);

        // 子进程写到"临时 snapshot 已落盘、manifest 尚未更新"就停住，然后被强杀。
        var exitCode = await RunCrashWorkerAsync(directory, "snapshot", TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        if (exitCode != 0)
        {
            return new ScenarioResult
            {
                Name = "Snapshot 提交中断时 manifest 仍指向旧快照",
                Passed = false,
                Evidence = $"崩溃模拟子进程未能按预期运行（退出码 {exitCode}）。",
            };
        }

        var manifestAfterCrash = await store.ReadManifestAsync(CancellationToken.None).ConfigureAwait(false);
        var oldSnapshotStillExists = File.Exists(layout.SnapshotPath(1));

        var orphans = Directory.Exists(layout.SnapshotDirectory)
            ? Directory.GetFiles(layout.SnapshotDirectory, "*.tmp")
            : [];

        // 正常提交：先写临时 snapshot → 校验 → 发布 → 原子替换 manifest。
        var second = await store.WriteSnapshotAsync(2, new byte[4096], CancellationToken.None).ConfigureAwait(false);
        var manifestAfterCommit = await store.ReadManifestAsync(CancellationToken.None).ConfigureAwait(false);

        var removed = await store.CleanupOldSnapshotsAsync(manifestAfterCommit!.CurrentSnapshotSequence, CancellationToken.None).ConfigureAwait(false);

        var manifestUnchangedByCrash = manifestAfterCrash?.CurrentSnapshotSequence == manifestBefore?.CurrentSnapshotSequence
            && manifestAfterCrash?.CurrentSnapshotFile == manifestBefore?.CurrentSnapshotFile;

        return new ScenarioResult
        {
            Name = "Snapshot 提交中断时 manifest 仍指向旧快照",
            Passed = manifestUnchangedByCrash
                && oldSnapshotStillExists
                && second.ContentVerified
                && second.ManifestVerified
                && manifestAfterCommit?.CurrentSnapshotSequence == 2
                && removed == 1,
            Evidence =
                $"崩溃前 manifest 指向序号 {manifestBefore?.CurrentSnapshotSequence}；崩溃后仍指向 {manifestAfterCrash?.CurrentSnapshotSequence}" +
                $"（文件 {manifestAfterCrash?.CurrentSnapshotFile}），旧快照文件仍存在={oldSnapshotStillExists}，遗留临时文件 {orphans.Length} 个（未被 manifest 引用）。" +
                $"正常提交后 manifest 指向 {manifestAfterCommit?.CurrentSnapshotSequence}，内容校验={second.ContentVerified}，manifest 校验={second.ManifestVerified}，" +
                $"清理旧快照 {removed} 个（发生在 manifest 更新之后）。",
        };
    }

    private static async Task<ScenarioResult> ReplayMemoryIsBoundedAsync(string workRoot)
    {
        var directory = Path.Combine(workRoot, "memory");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "segment-000001.log");

        const int recordCount = 40_000;
        var payload = new byte[1024];
        Array.Fill(payload, (byte)0x42);

        using (var writer = new JournalWriter(path, flushEachRecord: false))
        {
            for (var i = 0; i < recordCount; i++)
            {
                await writer.AppendAsync(StateRecordType.BaseEntryUpserted, "task-memory", payload, CancellationToken.None);
            }

            writer.FlushToDisk();
        }

        var fileSize = new FileInfo(path).Length;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var retainedBefore = GC.GetTotalMemory(true);
        var allocatedBefore = GC.GetTotalAllocatedBytes(true);

        var reader = new JournalReader(path);
        var count = 0;
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            count++;
        }

        var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var retainedAfter = GC.GetTotalMemory(true);

        var retainedDelta = Math.Max(0, retainedAfter - retainedBefore);
        var budget = 8L * 1024 * 1024;

        return new ScenarioResult
        {
            Name = "重放内存有界：保留堆不随文件大小增长",
            Passed = count == recordCount && retainedDelta < budget,
            Evidence =
                $"journal {fileSize / 1024 / 1024} MB（{recordCount} 条 × 1 KB），重放 {count} 条；" +
                $"累计分配 {allocated / 1024 / 1024} MB，强制 GC 后保留堆增量 {retainedDelta / 1024} KB（预算 {budget / 1024 / 1024} MB）。",
        };
    }

    // ---------------------------------------------------------------- 辅助

    private static bool IsPrefix(List<long> actual, List<long> expected)
    {
        if (actual.Count > expected.Count)
        {
            return false;
        }

        for (var i = 0; i < actual.Count; i++)
        {
            if (actual[i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    private static List<int> ComputeRecordBoundaries(byte[] bytes)
    {
        var boundaries = new List<int>();
        var offset = 0;

        while (offset + JournalFormat.HeaderSize <= bytes.Length)
        {
            var header = bytes.AsSpan(offset, JournalFormat.HeaderSize);
            if (JournalFormat.ReadMagic(header) != JournalFormat.Magic)
            {
                break;
            }

            var size = JournalFormat.HeaderSize
                + JournalFormat.ReadPayloadLength(header)
                + JournalFormat.ReadTaskIdLength(header);
            offset += size;
            boundaries.Add(offset);
        }

        return boundaries;
    }

    private static string HashPrefix(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(buffer, read, (int)Math.Min(int.MaxValue, length - read));
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return Convert.ToHexString(System.IO.Hashing.Crc32.Hash(buffer.AsSpan(0, read)));
    }

    private static async Task<int> RunCrashWorkerAsync(string directory, string mode, TimeSpan killDelay)
    {
        var readyMarker = Path.Combine(directory, "child-ready");
        if (File.Exists(readyMarker))
        {
            File.Delete(readyMarker);
        }

        var startInfo = BuildStartInfo(directory, mode);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return -1;
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!File.Exists(readyMarker))
        {
            if (process.HasExited)
            {
                return process.ExitCode;
            }

            if (DateTime.UtcNow > deadline)
            {
                process.Kill(entireProcessTree: true);
                return -2;
            }

            await Task.Delay(20).ConfigureAwait(false);
        }

        await Task.Delay(killDelay).ConfigureAwait(false);

        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }

        process.WaitForExit(10_000);
        return 0;
    }

    private static ProcessStartInfo BuildStartInfo(string directory, string mode)
    {
        var processPath = Environment.ProcessPath ?? string.Empty;
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory,
        };

        if (processPath.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = processPath;
            startInfo.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        }
        else
        {
            startInfo.FileName = processPath;
        }

        startInfo.ArgumentList.Add("journal-crash-worker");
        startInfo.ArgumentList.Add("--root");
        startInfo.ArgumentList.Add(directory);
        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add(mode);
        return startInfo;
    }

    private static string Render(List<ScenarioResult> results)
    {
        var builder = new System.Text.StringBuilder();

        builder.AppendLine("# 实验结论：Journal 半写与崩溃恢复");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。覆盖尾部半写、中间损坏、记录丢失、追加式写入、进程强杀、Snapshot 提交中断与内存上界。");
        builder.AppendLine();
        builder.AppendLine("| 场景 | 结论 | 证据 |");
        builder.AppendLine("|---|---|---|");

        foreach (var result in results)
        {
            builder.AppendLine($"| {result.Name} | {(result.Passed ? "通过" : "未通过")} | {result.Evidence.Replace("|", "\\|", StringComparison.Ordinal)} |");
        }

        builder.AppendLine();
        return builder.ToString();
    }
}
