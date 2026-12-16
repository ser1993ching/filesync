using FileSync.Experiments;
using FileSync.Experiments.Memory;

namespace FileSync.Tests;

/// <summary>
/// 低内存验收测量工具的单元测试（T1.12）。
///
/// 这些用例不测「内存有多小」（那是实测报告的事），
/// 测的是**测量工具本身可信**：口径取对了没有、数值合不合理、序列有没有采到、
/// 作业结果能不能在父子进程之间完整传回去。
///
/// 测量的可信度是整个 T1.12 报告的地基：量具坏了，数字再漂亮也没有意义。
/// </summary>
public sealed class MemoryAcceptanceToolTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesync-memtool-" + Guid.NewGuid().ToString("N"));

    public MemoryAcceptanceToolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 进程内存计数_口径自洽_工作集与私有提交均为正()
    {
        var counters = ProcessMemoryProbe.GetProcessMemoryInfo();

        Assert.True(counters.WorkingSetSize.ToUInt64() > 0, "工作集不应为 0。");
        Assert.True(counters.PagefileUsage.ToUInt64() > 0, "私有提交不应为 0。");
        Assert.True(
            counters.PeakWorkingSetSize.ToUInt64() >= counters.WorkingSetSize.ToUInt64(),
            "峰值工作集不应小于当前工作集。");
    }

    [Fact]
    public void 原生堆探测_返回非负且堆个数至少一个()
    {
        // .NET 进程至少有一个原生堆（CRT 堆）。
        // 注意：本机 HeapSize 会触发 0xC0000005，逐堆字节数无法测（见 NativeHeapProbe 的口径说明），
        // 因此这里只断言「堆个数可读」，不硬编原生堆字节数。
        Assert.True(NativeHeapProbe.GetNativeHeapCount() >= 1);
    }

    [Fact]
    public void 采样器_按间隔采到样本_且时间单调递增()
    {
        using var sampler = new ProcessMemorySampler(intervalMilliseconds: 10);

        // 定时器回调是在**线程池**上跑的：全量并行跑测试时线程池被打满，10ms 的 Timer
        // 可能过了几百毫秒才拿到第一个回调（实测出现过 0 个样本）。这里改成「等到够用为止」，
        // 断言一条都不放松：还是要 ≥2 个样本、还是要时间单调不减，只是不再假设
        // 「睡 200ms 就一定调度过」。
        var deadline = Environment.TickCount64 + 30_000;
        while (sampler.Samples.Count < 2 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
        }

        var samples = sampler.Samples;

        Assert.True(samples.Count >= 2, $"采样点太少：{samples.Count}");
        Assert.True(
            samples.Zip(samples.Skip(1), (a, b) => a.Timestamp <= b.Timestamp).All(x => x),
            "采样时间必须单调不减。");
    }

    [Fact]
    public void 采样器_单点样本的六口径齐全_句柄与线程为正()
    {
        using var sampler = new ProcessMemorySampler(intervalMilliseconds: 10);

        var sample = sampler.Sample();

        Assert.True(sample.WorkingSetBytes > 0);
        Assert.True(sample.PrivateBytesBytes > 0);
        Assert.True(sample.PeakWorkingSetBytes >= sample.WorkingSetBytes);
        Assert.True(sample.NativeHeapCount >= 1, "原生堆个数不应为 0。");
        Assert.True(sample.NonManagedPrivateBytes >= 0);
        Assert.True(sample.HandleCount > 0, "句柄数不应为 0。");
        Assert.True(sample.ThreadCount > 0, "线程数不应为 0。");
        Assert.True(sample.TotalAllocatedBytes > 0);
        Assert.True(sample.TotalPauseDuration >= TimeSpan.Zero);
    }

    [Fact]
    public void 采样器_连续采样中峰值守卫恒成立_来自单次快照()
    {
        // Card M §5 回归钉：采样器**不许**把「当前工作集」与「峰值工作集」分两次读。
        //
        // 旧实现先 _process.Refresh() 再单独 GetProcessMemoryInfo()：两次读取之间
        // 工作集可能在回升（全量并行负载下尤其如此），于是偶尔出现 Peak < Current，
        // 实测 1/15 轮把本类弄红。修法是单次快照（一个 PROCESS_MEMORY_COUNTERS_EX
        // 同时给出两者），而**不是**把断言放宽成「允许负向抖动」。
        //
        // 这条用「大量连续采样 + 真实的分配抖动」把窗口撞上去：不靠运气，
        // 200 次采样里每次都必须满足 Peak ≥ Current。
        using var sampler = new ProcessMemorySampler(intervalMilliseconds: 10);

        var churn = new List<byte[]>();

        for (var i = 0; i < 200; i++)
        {
            // 制造真实的工作集涨落：每次采一个 256 KB 的块，攒够就丢掉一半。
            churn.Add(new byte[256 * 1024]);
            if (churn.Count > 16)
            {
                churn.RemoveRange(0, churn.Count / 2);
            }

            var sample = sampler.Sample();

            Assert.True(
                sample.PeakWorkingSetBytes >= sample.WorkingSetBytes,
                $"第 {i} 次采样：峰值 {sample.PeakWorkingSetBytes} < 当前 {sample.WorkingSetBytes} ——"
                + "两者必须来自同一次 GetProcessMemoryInfo 快照。");

            Assert.True(sample.WorkingSetBytes > 0);
        }

        GC.KeepAlive(churn);
    }

    [Fact]
    public void 存活托管堆测量_强制GC后返回正数且不大于原始堆()
    {
        var live = ProcessMemorySampler.MeasureLiveManagedHeap();

        Assert.True(live > 0);
        Assert.True(live <= GC.GetTotalMemory(forceFullCollection: false));
    }

    [Fact]
    public void 作业结果_经JSON往返后字段不丢()
    {
        var path = Path.Combine(_root, "result.json");
        var sample = new ProcessMemorySample(
            DateTimeOffset.UtcNow,
            ManagedHeapBytes: 1024,
            LiveManagedHeapBytes: 512,
            WorkingSetBytes: 4096,
            PeakWorkingSetBytes: 8192,
            PrivateBytesBytes: 2048,
            NonManagedPrivateBytes: 1024,
            GcTotalCommittedBytes: 1024,
            GcHeapSizeBytes: 4096,
            NativeHeapCount: 6,
            HandleCount: 30,
            ThreadCount: 4,
            TotalAllocatedBytes: 9999,
            TotalPauseDuration: TimeSpan.FromMilliseconds(12.5),
            Gen0Collections: 1,
            Gen1Collections: 2,
            Gen2Collections: 3);

        var result = new MemoryJobResult
        {
            Kind = "Scan",
            Label = "样例",
            Ok = true,
            Baseline = sample,
            After = sample,
            Samples = [sample],
            ElapsedSeconds = 1.5,
            Files = 1234,
            Bytes = 5678,
            IndexBytes = 90,
            StateBytes = 100,
        };

        result.Save(path);
        var loaded = MemoryJobResult.Load(path);

        Assert.True(loaded.Ok);
        Assert.Equal("Scan", loaded.Kind);
        Assert.Equal(1234, loaded.Files);
        Assert.Single(loaded.Samples);
        Assert.Equal(8192, loaded.Samples[0].PeakWorkingSetBytes);
        Assert.Equal(12.5, loaded.Samples[0].TotalPauseDuration.TotalMilliseconds);
        Assert.Equal(3, loaded.Samples[0].Gen2Collections);
    }

    [Fact]
    public void 合成数据集_形状符合规范_宽目录加深层目录加大文件()
    {
        var tree = Path.Combine(_root, "tree");

        var created = SyntheticTree.Create(tree, fileCount: 200, dirs: 10, deepDepth: 5, largeFiles: 1, largeSizeMb: 2, TextWriter.Null);

        // 200 个小文件 + 5 层深层目录各 1 个叶子文件 = 205。
        Assert.Equal(205, created);

        // 宽目录：10 个 dXXXX 目录，每个 20 个文件。
        Assert.Equal(10, Directory.GetDirectories(tree, "d*").Length);
        Assert.Equal(20, Directory.GetFiles(Path.Combine(tree, "d0000")).Length);

        // 深层目录：5 层。
        var deep = tree;
        for (var level = 0; level < 5; level++)
        {
            deep = Path.Combine(deep, $"level{level:D3}");
        }

        Assert.True(File.Exists(Path.Combine(deep, "leaf.bin")));

        // 大文件：2 MB。
        Assert.Equal(2L * 1024 * 1024, new FileInfo(Path.Combine(tree, "large0.bin")).Length);
    }
}
