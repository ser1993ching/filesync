using Xunit.Abstractions;
using FileSync.Engine.Reconcile;
using FileSync.Engine.Scan;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 扫描器内存曲线回归门禁（阶段 1 里程碑 1-2，对齐实验七）。
///
/// 验收依据：v3 低内存存储与扫描架构 §6 验收重点第 1 条
/// 「文件数增长时 Working Set 不按文件数线性增长」；
/// 实验七实测：1 万 → 100 万文件，存活托管堆 443 KB → 451 KB（1.02 倍）。
///
/// 判据：扫描完成后**存活**托管堆不得随文件数线性增长。
/// 测量用合成端点，避免端点自身的条目占用污染结果。
/// </summary>
[CollectionDefinition("MemorySensitive", DisableParallelization = true)]
public sealed class MemorySensitiveCollection
{
}

[Collection("MemorySensitive")]
public sealed class ScannerMemoryTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "filesync-mem-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    public ScannerMemoryTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_state);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_state))
            {
                Directory.Delete(_state, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private ScanOptions Options() => new()
    {
        IndexDirectory = Path.Combine(_state, "index"),
        SpillDirectory = Path.Combine(_state, "spill"),
        MaxEntriesInMemory = 1024,
    };

    private async Task<long> MeasureRetainedHeapAsync(int directoryCount, int filesPerDirectory)
    {
        var endpoint = new SyntheticEndpoint(directoryCount, filesPerDirectory);
        var scanner = new Scanner(Options());

        // 先把上一轮的状态清干净，避免把别处的对象算进来。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalMemory(forceFullCollection: true);

        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var after = GC.GetTotalMemory(forceFullCollection: true);

        Assert.Equal(endpoint.TotalFiles + directoryCount, result.ObservedEntryCount);
        Assert.True(result.IsComplete);

        return after - before;
    }

    [Fact]
    public async Task Retained_Heap_Does_Not_Grow_Linearly_With_File_Count()
    {
        // 小规模：100 个目录 × 100 个文件 = 1 万文件。
        var small = await MeasureRetainedHeapAsync(100, 100);

        // 大规模：200 个目录 × 500 个文件 = 10 万文件（文件数 10 倍）。
        var large = await MeasureRetainedHeapAsync(200, 500);

        // 存活堆必须保持在 MB 量级以内（实验七实测 450 KB 量级）。
        Assert.True(large < 8 * 1024 * 1024, $"10 万文件后存活堆 {large / 1024.0:F1} KB，超出预算。");
        Assert.True(small < 8 * 1024 * 1024, $"1 万文件后存活堆 {small / 1024.0:F1} KB，超出预算。");

        // 文件数 10 倍，存活堆不得按比例增长。
        // 实测（本机 Debug 构建）：1 万文件约 80 KB，10 万文件约 216 KB，增长约 136 KB，
        // 与实验七（100 倍文件数、存活堆 1.02 倍）形状一致。
        var growth = large - small;
        Assert.True(growth < 2 * 1024 * 1024, $"文件数 10 倍后存活堆增加 {growth / 1024.0:F1} KB，疑似按文件数增长。");
    }

    [Fact]
    public async Task Scan_Index_Holds_Every_Observed_Entry()
    {
        var endpoint = new SyntheticEndpoint(10, 50);
        var scanner = new Scanner(Options());

        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        using var reader = ScanIndexReader.Open(result.IndexPath!);
        var count = 0;
        await foreach (var _ in reader.ReadEntriesAsync(CancellationToken.None))
        {
            count++;
        }

        Assert.True(reader.IsVerified);
        Assert.Equal(510, count);
    }

    [Fact]
    public async Task Reconcile_Memory_Does_Not_Grow_With_File_Count()
    {
        // 先预热 JIT 与首次使用的运行时缓存，避免把一次性初始化内存计入规模增长。
        // 预热不参与采样；正式测量仍使用 1 万 / 10 万文件，2 MiB 增长门槛不变。
        await MeasureReconcileRetainedHeapAsync(10, 10);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 三方 merge-walk 只保留三路的当前条目，内存占用必须与文件数无关。
        var small = await MeasureReconcileRetainedHeapAsync(100, 100);
        var large = await MeasureReconcileRetainedHeapAsync(200, 500);

        Assert.True(large < 8 * 1024 * 1024, $"10 万文件判定后存活堆 {large / 1024.0:F1} KB，超出预算。");
        Assert.True(small < 8 * 1024 * 1024, $"1 万文件判定后存活堆 {small / 1024.0:F1} KB，超出预算。");

        var growth = large - small;
        Assert.True(growth < 2 * 1024 * 1024, $"文件数 10 倍后存活堆增加 {growth / 1024.0:F1} KB，疑似按文件数增长。");
    }

    /// <summary>
    /// F14：10 万 / 100 万文件扫描。
    ///
    /// 通过标准：**内存有界、结果完整性可验证**。
    ///
    /// 本轮（T1.11）只证两件事：
    /// 1. **有界**：文件数从 1 千涨到 10 万（100 倍），存活托管堆不得跟着线性增长；
    /// 2. **完整**：扫描索引里一条不少（观测条目数 = 目录数 + 文件数，索引条目数逐条核对）。
    ///
    /// 具体的内存上限数值验收属 T1.12（固定基准机 + 完整口径），
    /// 本用例只钉住「不随文件数线性增长」这条形状性质；实测曲线写进
    /// `docs/故障注入矩阵.md` §5.1。
    /// </summary>
    [Fact]
    public async Task Fault_F14_十万文件扫描_内存有界且结果完整可验证()
    {
        // 预热：JIT 与运行时的一次性缓存不参与采样（否则会把初始化开销算成"规模增长"）。
        await MeasureScanAsync(10, 10);

        var small = await MeasureScanAsync(10, 100);
        var medium = await MeasureScanAsync(100, 100);
        var large = await MeasureScanAsync(200, 500);

        _output.WriteLine(
            $"F14 存活托管堆增量（字节；负值=GC 时机噪声，与文件数无关）："
            + $"1千文件={small.RetainedHeap} 1万文件={medium.RetainedHeap} 10万文件={large.RetainedHeap}");

        // 完整性：观测条目数与索引条目数都必须是「目录数 + 文件数」，一条不少。
        Assert.Equal(100_000L + 200, large.ObservedEntryCount);
        Assert.Equal(100_000 + 200, large.IndexEntryCount);
        Assert.True(large.IsComplete);

        // 有界：10 万文件后存活堆仍在 MB 量级以内。
        Assert.True(
            large.RetainedHeap < 8 * 1024 * 1024,
            $"10 万文件后存活堆 {large.RetainedHeap / 1024.0:F1} KB，超出预算。");

        // 有界（形状）：文件数 ×100，存活堆不得跟着 ×100。
        var growth = large.RetainedHeap - small.RetainedHeap;
        Assert.True(
            growth < 4 * 1024 * 1024,
            $"文件数 ×100 后存活堆增加 {growth / 1024.0:F1} KB，疑似按文件数线性增长。");
    }

    /// <summary>扫一次并测量存活堆、观测条目数与索引条目数。</summary>
    private async Task<ScanMeasurement> MeasureScanAsync(int directoryCount, int filesPerDirectory)
    {
        var endpoint = new SyntheticEndpoint(directoryCount, filesPerDirectory);
        var scanner = new Scanner(Options());

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalMemory(forceFullCollection: true);

        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var after = GC.GetTotalMemory(forceFullCollection: true);

        var indexEntries = 0;
        using (var reader = ScanIndexReader.Open(result.IndexPath!))
        {
            await foreach (var _ in reader.ReadEntriesAsync(CancellationToken.None))
            {
                indexEntries++;
            }
        }

        return new ScanMeasurement
        {
            RetainedHeap = after - before,
            ObservedEntryCount = result.ObservedEntryCount,
            IndexEntryCount = indexEntries,
            IsComplete = result.IsComplete,
        };
    }

    /// <summary>一次扫描的测量结果。</summary>
    private sealed record ScanMeasurement
    {
        public required long RetainedHeap { get; init; }

        public required long ObservedEntryCount { get; init; }

        public required int IndexEntryCount { get; init; }

        public required bool IsComplete { get; init; }
    }

    private async Task<long> MeasureReconcileRetainedHeapAsync(int directoryCount, int filesPerDirectory)
    {
        var scanner = new Scanner(Options());
        var endpointA = new SyntheticEndpoint(directoryCount, filesPerDirectory);
        var endpointB = new SyntheticEndpoint(directoryCount, filesPerDirectory);

        var scanA = await scanner.ScanAsync(endpointA, CancellationToken.None);
        var scanB = await scanner.ScanAsync(endpointB, CancellationToken.None);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalMemory(forceFullCollection: true);

        var reconciler = new Reconciler(new ReconcileOptions());
        var decisions = 0;
        await foreach (var decision in reconciler.ReconcileAsync(scanA, scanB, null, CancellationToken.None))
        {
            decisions++;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var after = GC.GetTotalMemory(forceFullCollection: true);

        Assert.Equal(directoryCount * (filesPerDirectory + 1), decisions);

        return after - before;
    }
}
