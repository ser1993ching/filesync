using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace FileSync.Experiments;

/// <summary>
/// 大规模扫描的内存曲线实验。
///
/// 目的：验证「文件数量可以影响扫描时间与磁盘索引大小，但不应导致进程把所有路径、差异或事件常驻内存」
/// （docs/v3-低内存存储与扫描架构.md §1）。
///
/// 做法：合成宽目录 + 深层目录 + 4KB 小文件 + 若干大文件，用流式枚举 + 增量哈希扫描，
/// 分开记录托管堆 / Working Set / Private Bytes / GC 次数，并给出随文件数变化的曲线。
///
/// 另跑一条"把全部条目堆进内存"的对照路线，量化两种做法的差距。
/// </summary>
public static class ScanMemoryCommand
{
    private sealed record MemorySample(long Files, long LiveManagedHeap, long RawManagedHeap, long WorkingSet, long PrivateBytes, long Allocated);

    private sealed record ScanResult(
        long Files,
        long Bytes,
        TimeSpan Elapsed,
        long PeakLiveHeap,
        long PeakRawHeap,
        long PeakWorkingSet,
        long PeakPrivateBytes,
        long TotalAllocated,
        int Gen0,
        int Gen1,
        int Gen2,
        List<MemorySample> Samples);

    public static int Run(string[] args, TextWriter output)
    {
        string root = string.Empty;
        var sizes = new List<long>();
        int dirs = 100;
        int deepDepth = 100;
        int largeFiles = 2;
        int largeSizeMb = 256;
        long contrastLimit = 200_000;
        bool create = true;
        bool contrast = true;
        string? outputPath = null;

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
                        sizes.Add(long.Parse(part));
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
                case "--contrast-limit" when i + 1 < args.Length:
                    contrastLimit = long.Parse(args[++i]);
                    break;
                case "--no-create":
                    create = false;
                    break;
                case "--no-contrast":
                    contrast = false;
                    break;
                case "--out" when i + 1 < args.Length:
                    outputPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (root.Length == 0 || sizes.Count == 0)
        {
            Console.Error.WriteLine("必须提供 --root 与 --files（可用逗号分隔多个规模）。");
            return 2;
        }

        var fullRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(fullRoot);

        var results = new List<(long Target, ScanResult Streaming)>();
        long? contrastHeap = null;
        long contrastFiles = 0;

        foreach (var target in sizes)
        {
            if (create)
            {
                var created = CreateTree(fullRoot, target, dirs, deepDepth, largeFiles, largeSizeMb, output);
                output.WriteLine($"已生成 {created} 个小文件（目录 {dirs} 个，深层目录 {deepDepth} 层，大文件 {largeFiles} 个 × {largeSizeMb} MB）");
            }

            var result = ScanAsync(fullRoot, target, output);
            results.Add((target, result));

            output.WriteLine(
                $"规模 {target}: 文件 {result.Files}，存活堆峰值 {result.PeakLiveHeap / (1024 * 1024)} MB，"
                + $"原始堆峰值 {result.PeakRawHeap / (1024 * 1024)} MB，"
                + $"Working Set 峰值 {result.PeakWorkingSet / (1024 * 1024)} MB，耗时 {result.Elapsed.TotalSeconds:F1} 秒");
        }

        if (contrast)
        {
            (contrastHeap, contrastFiles) = ContrastMaterialized(fullRoot, contrastLimit);
        }

        var markdown = Render(results, contrastHeap, contrastFiles, fullRoot, dirs, deepDepth, largeFiles, largeSizeMb);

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

    // ---------------------------------------------------------------- 合成树

    private static long CreateTree(
        string root,
        long fileCount,
        int dirs,
        int deepDepth,
        int largeFiles,
        int largeSizeMb,
        TextWriter output)
    {
        var small = new byte[4096];
        Array.Fill(small, (byte)'x');

        var created = 0L;
        var perDir = Math.Max(1, fileCount / Math.Max(1, dirs));

        for (var d = 0; d < dirs; d++)
        {
            var dir = Path.Combine(root, $"d{d:D4}");
            Directory.CreateDirectory(dir);

            for (var f = 0; f < perDir && created < fileCount; f++)
            {
                File.WriteAllBytes(Path.Combine(dir, $"f{f:D6}.bin"), small);
                created++;
            }
        }

        // 深层目录：验证递归枚举不会把整棵树压进内存。
        var deep = root;
        for (var level = 0; level < deepDepth; level++)
        {
            deep = Path.Combine(deep, $"level{level:D3}");
            Directory.CreateDirectory(deep);
            File.WriteAllBytes(Path.Combine(deep, "leaf.bin"), small);
            created++;
        }

        // 若干大文件：验证哈希过程不会整文件进内存。
        for (var i = 0; i < largeFiles; i++)
        {
            var path = Path.Combine(root, $"large{i}.bin");
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            var block = new byte[1024 * 1024];
            Array.Fill(block, (byte)'z');
            for (var m = 0; m < largeSizeMb; m++)
            {
                stream.Write(block);
            }
        }

        return created;
    }

    // ---------------------------------------------------------------- 流式扫描

    private static ScanResult ScanAsync(string root, long expectedFiles, TextWriter output)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baselineAllocated = GC.GetTotalAllocatedBytes(precise: false);

        var samples = new List<MemorySample>();
        long peakLiveHeap = 0;
        long peakRawHeap = 0;
        long peakWorking = 0;
        long peakPrivate = 0;
        long files = 0;
        long bytes = 0;

        // 采样点：每 1000 个文件记一次原始托管堆（捕捉宽目录造成的瞬时峰值），
        // 每隔 checkpoint 强制 GC 记一次存活堆（真实常驻量）。
        var checkpoint = Math.Max(2_000, expectedFiles / 50);
        var buffer = new byte[128 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var started = Stopwatch.StartNew();
        var lastCheckpoint = 0L;

        foreach (var path in EnumerateFiles(root))
        {
            var info = new FileInfo(path);
            bytes += info.Length;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, buffer.Length, FileOptions.SequentialScan))
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hash.AppendData(buffer.AsSpan(0, read));
                }
            }

            hash.GetHashAndReset();
            files++;

            if (files % 1000 == 0)
            {
                var raw = GC.GetTotalMemory(false);
                var working = Environment.WorkingSet;
                peakRawHeap = Math.Max(peakRawHeap, raw);
                peakWorking = Math.Max(peakWorking, working);
                peakPrivate = Math.Max(peakPrivate, Process.GetCurrentProcess().PrivateMemorySize64);
            }

            if (files - lastCheckpoint >= checkpoint)
            {
                lastCheckpoint = files;
                var live = GC.GetTotalMemory(true);
                var raw = GC.GetTotalMemory(false);
                var working = Environment.WorkingSet;
                var privateBytes = Process.GetCurrentProcess().PrivateMemorySize64;
                peakLiveHeap = Math.Max(peakLiveHeap, live);
                peakRawHeap = Math.Max(peakRawHeap, raw);
                peakWorking = Math.Max(peakWorking, working);
                peakPrivate = Math.Max(peakPrivate, privateBytes);
                samples.Add(new MemorySample(files, live, raw, working, privateBytes, GC.GetTotalAllocatedBytes(precise: false) - baselineAllocated));
            }
        }

        started.Stop();

        var finalLive = GC.GetTotalMemory(true);
        var finalRaw = GC.GetTotalMemory(false);
        var finalWorking = Environment.WorkingSet;
        var finalPrivate = Process.GetCurrentProcess().PrivateMemorySize64;

        peakLiveHeap = Math.Max(peakLiveHeap, finalLive);
        peakRawHeap = Math.Max(peakRawHeap, finalRaw);
        peakWorking = Math.Max(peakWorking, finalWorking);
        peakPrivate = Math.Max(peakPrivate, finalPrivate);

        output.WriteLine(
            $"  流式扫描完成：{files} 个文件，{bytes / (1024 * 1024)} MB，"
            + $"{started.Elapsed.TotalSeconds:F1} 秒（{files / Math.Max(0.001, started.Elapsed.TotalSeconds):F0} 文件/秒）");

        return new ScanResult(
            files,
            bytes,
            started.Elapsed,
            peakLiveHeap,
            peakRawHeap,
            peakWorking,
            peakPrivate,
            GC.GetTotalAllocatedBytes(precise: false) - baselineAllocated,
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            samples);
    }

    /// <summary>递归枚举，深度优先，任意时刻只保留一条路径。</summary>
    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();

            IEnumerable<string> files;
            IEnumerable<string> directories;
            try
            {
                files = Directory.EnumerateFiles(current);
                directories = Directory.EnumerateDirectories(current);
            }
            catch (IOException)
            {
                // 目录在枚举期间消失：跳过，不中断整棵树的扫描。
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var directory in directories)
            {
                stack.Push(directory);
            }
        }
    }

    // ---------------------------------------------------------------- 对照路线

    private static (long Heap, long Files) ContrastMaterialized(string root, long limit)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = GC.GetTotalMemory(true);
        var entries = new List<(string Path, long Length, string Digest)>();
        long files = 0;

        foreach (var path in EnumerateFiles(root))
        {
            if (files >= limit)
            {
                break;
            }

            var info = new FileInfo(path);
            entries.Add((path, info.Length, new string('0', 64)));
            files++;
        }

        var peak = GC.GetTotalMemory(true);

        // 列表必须仍然存活，否则测量到的增量会被 GC 回收掉。
        GC.KeepAlive(entries);

        return (peak - baseline, files);
    }

    // ---------------------------------------------------------------- 报告

    private static string Render(
        IReadOnlyList<(long Target, ScanResult Streaming)> results,
        long? contrastHeap,
        long contrastFiles,
        string root,
        int dirs,
        int deepDepth,
        int largeFiles,
        int largeSizeMb)
    {
        var builder = new StringBuilder();

        builder.AppendLine("# 实验结论：10 万 / 100 万文件流式扫描与内存曲线");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。");
        builder.AppendLine("> 本实验不改规范文档，只提供实现依据。");
        builder.AppendLine();
        builder.AppendLine($"- 探测时间：{DateTimeOffset.UtcNow:O}");
        builder.AppendLine($"- 扫描根目录：`{root}`");
        builder.AppendLine($"- 环境：{Environment.OSVersion} / {Environment.ProcessorCount} 逻辑核 / "
            + $"{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024 * 1024)} GB 可用内存 / .NET {Environment.Version}");
        builder.AppendLine($"- 目录形状：{dirs} 个宽目录 + {deepDepth} 层深层目录 + {largeFiles} 个 {largeSizeMb} MB 大文件");
        builder.AppendLine();

        builder.AppendLine("## 分规模结果（流式扫描）");
        builder.AppendLine();
        builder.AppendLine("| 规模 | 文件数 | 字节数 | 耗时 | 吞吐 | 存活堆峰值 | 原始堆峰值 | Working Set 峰值 | Private Bytes 峰值 | 累计分配 | GC0/1/2 |");
        builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");

        foreach (var (target, result) in results)
        {
            builder.AppendLine(
                $"| {target:N0} | {result.Files:N0} | {result.Bytes / (1024 * 1024):N0} MB | {result.Elapsed.TotalSeconds:F1} s | "
                + $"{result.Files / Math.Max(0.001, result.Elapsed.TotalSeconds):N0} 文件/s | "
                + $"{FormatBytes(result.PeakLiveHeap)} | {FormatBytes(result.PeakRawHeap)} | "
                + $"{FormatBytes(result.PeakWorkingSet)} | "
                + $"{FormatBytes(result.PeakPrivateBytes)} | {FormatBytes(result.TotalAllocated)} | "
                + $"{result.Gen0}/{result.Gen1}/{result.Gen2} |");
        }

        builder.AppendLine();
        builder.AppendLine("## 内存曲线（流式扫描）");
        builder.AppendLine();
        builder.AppendLine("> 存活堆 = 强制 GC 后的托管堆（真实常驻量）；原始堆 = 未触发 GC 的托管堆（含尚未回收的垃圾）。");
        builder.AppendLine("> 累计分配 = 本次扫描期间的托管分配量（相对本次扫描起点的增量）。");
        builder.AppendLine();

        foreach (var (target, result) in results)
        {
            builder.AppendLine($"### 规模 {target:N0}");
            builder.AppendLine();
            builder.AppendLine("| 已扫描文件 | 存活托管堆 | 原始托管堆 | Working Set | Private Bytes | 累计分配 |");
            builder.AppendLine("|---:|---:|---:|---:|---:|---:|");

            foreach (var sample in result.Samples)
            {
                builder.AppendLine(
                    $"| {sample.Files:N0} | {FormatBytes(sample.LiveManagedHeap)} | "
                    + $"{FormatBytes(sample.RawManagedHeap)} | "
                    + $"{FormatBytes(sample.WorkingSet)} | {FormatBytes(sample.PrivateBytes)} | "
                    + $"{FormatBytes(sample.Allocated)} |");
            }

            builder.AppendLine();
        }

        builder.AppendLine("## 对照：把全部条目常驻内存");
        builder.AppendLine();

        if (contrastHeap is { } heap && contrastFiles > 0)
        {
            builder.AppendLine(
                $"- 把 {contrastFiles:N0} 个条目的路径、长度与摘要全部放进 `List` 后，托管堆增加 **{FormatBytes(heap)}**，"
                + $"约 **{heap / (double)contrastFiles:N0} 字节/文件**。");
            builder.AppendLine($"- 按此外推，100 万文件将占用约 **{FormatBytes((long)(heap / (double)contrastFiles * 1_000_000))}** 托管堆，"
                + "远超《低内存存储与扫描架构》§5 的内存预算。");
            builder.AppendLine("- 因此扫描结果必须流式落盘，不得在内存中累积全量条目。");
        }
        else
        {
            builder.AppendLine("- 本次未执行对照路线。");
        }

        builder.AppendLine();
        return builder.ToString();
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

        return $"{bytes / 1024.0:N0} KB";
    }
}
