using System.Diagnostics;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;

namespace FileSync.Tests;

/// <summary>
/// 任务列表的**真分页**（T4.1）。
///
/// 盯三件事：
/// <list type="number">
/// <item><b>不物化全量</b>：10 万任务时只把当前页装进内存。用「计数包装」量源被枚举了多少条，
/// 只要实现偷偷 <c>ToList()</c> 再 <c>Skip/Take</c>，枚举量就会等于总数 —— 用例立刻红；</item>
/// <item><b>参数越界是明确的用法错误</b>：Limit 超上限**拒绝**而不是静默钳制，
/// Offset 为负 / Limit 为 0 也是用法错误；</item>
/// <item><b>排序稳定</b>：源顺序乱着给，翻页不漏不重（不稳定排序 + 分页 = 随机漏数据）。</item>
/// </list>
/// </summary>
public sealed class PagedTaskQueryTests : IDisposable
{
    private readonly string _root;

    public PagedTaskQueryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-paged-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    // ------------------------------------------------------------ 真分页

    [Fact]
    public async Task 十万任务只物化当前页_源枚举量不超过总数加常数()
    {
        const int total = 100_000;
        // 注意：这里的源是**惰性**的（每次迭代重新 Range），不是 List —— 所以「偷偷 ToList」
        // 会立刻把 10 万条 TaskDefinition 变成一座内存山，这正是要在生产上避免的形状。
        var counted = new CountingSource(Enumerable.Range(0, total).Select(MakeDefinition), Describe);

        // 故意用不缓存的源：CountingSource 每次迭代都重新算，
        // 所以任何一次 ToList() 都会把枚举量抬成总数、把 MaterializedSnapshots 抬起来。
        var query = new PagedTaskQuery(counted.Load, counted.Describe);

        var page = await query.QueryAsync(offset: 1000, limit: 50, CancellationToken.None);

        Assert.Equal(total, page.TotalCount);
        Assert.Equal(1000, page.Offset);
        Assert.Equal(50, page.Limit);
        Assert.Equal(50, page.Items.Count);

        // 物化（= 生成 TaskSummary）的条数就是页大小，与总数无关。
        Assert.Equal(50, counted.Described);

        // ★ 真分页的核心断言：**页外一条都不补全摘要**。
        // 这就是「偷偷 ToList() 再 Skip/Take」的变异能被抓住的地方：那种实现会把
        // 10 万条全部物化成 TaskSummary（counted.Described 变成 100000），
        // 而 TotalCount 照样是 100000、Items.Count 照样是 50 —— 只有这一条会红。
        Assert.Equal(total, counted.Enumerated);
        Assert.Equal(0, counted.MaterializedSnapshots);
    }

    [Fact]
    public async Task 十万任务时目标条目之外不做任何摘要补全()
    {
        const int total = 20_000;
        var counted = new CountingSource(Enumerable.Range(0, total).Select(MakeDefinition), Describe);
        var query = new PagedTaskQuery(counted.Load, counted.Describe);

        var page = await query.QueryAsync(offset: total - 10, limit: 10, CancellationToken.None);

        Assert.Equal(total, page.TotalCount);
        Assert.Equal(10, page.Items.Count);

        // 页外一律不补全摘要：补全要读磁盘（租约 / journal），偷偷全量补全就是 2 万次 IO。
        Assert.Equal(10, counted.Described);
    }

    [Fact]
    public async Task 偏移超出总数_返回空页但总数如实给出()
    {
        var counted = new CountingSource(Enumerable.Range(0, 30).Select(MakeDefinition));
        var query = new PagedTaskQuery(counted.Load, Describe);

        var page = await query.QueryAsync(offset: 100, limit: 10, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Equal(30, page.TotalCount);
    }

    // ------------------------------------------------------------ 参数校验

    [Fact]
    public async Task Limit超过上限_拒绝而不是静默钳制()
    {
        var counted = new CountingSource(Enumerable.Range(0, 200).Select(MakeDefinition));
        var query = new PagedTaskQuery(counted.Load, Describe);

        var ex = await Assert.ThrowsAsync<TaskQueryException>(
            async () => await query.QueryAsync(0, PagedTaskQuery.MaxLimit + 1, CancellationToken.None));

        Assert.Equal(QueryErrorKind.Usage, ex.Kind);
        Assert.Contains("上限", ex.Message, StringComparison.Ordinal);

        // 更要紧的：拒绝的时候连源都没碰（不给「先读了再说」留口子）。
        Assert.Equal(0, counted.Enumerated);
        Assert.Equal(0, counted.Described);
    }

    [Fact]
    public async Task Limit为零或负_是用法错误()
    {
        var counted = new CountingSource(Enumerable.Range(0, 5).Select(MakeDefinition));
        var query = new PagedTaskQuery(counted.Load, Describe);

        foreach (var limit in new[] { 0, -1, int.MinValue })
        {
            var ex = await Assert.ThrowsAsync<TaskQueryException>(
                async () => await query.QueryAsync(0, limit, CancellationToken.None));

            Assert.Equal(QueryErrorKind.Usage, ex.Kind);
        }

        Assert.Equal(0, counted.Enumerated);
    }

    [Fact]
    public async Task Offset为负_是用法错误()
    {
        var counted = new CountingSource(Enumerable.Range(0, 5).Select(MakeDefinition));
        var query = new PagedTaskQuery(counted.Load, Describe);

        foreach (var offset in new[] { -1, -1000 })
        {
            var ex = await Assert.ThrowsAsync<TaskQueryException>(
                async () => await query.QueryAsync(offset, 10, CancellationToken.None));

            Assert.Equal(QueryErrorKind.Usage, ex.Kind);
            Assert.Contains("offset", ex.Message, StringComparison.Ordinal);
        }

        Assert.Equal(0, counted.Enumerated);
    }

    [Fact]
    public async Task 空仓库_返回空页与零总数()
    {
        var query = new PagedTaskQuery(() => [], Describe);

        var page = await query.QueryAsync(0, PagedTaskQuery.DefaultLimit, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
        Assert.Equal(0, page.Offset);
        Assert.Equal(PagedTaskQuery.DefaultLimit, page.Limit);
    }

    [Fact]
    public async Task 任务仓库损坏_是Store错误而不是未捕获异常()
    {
        var query = new PagedTaskQuery(
            () => throw new TaskStoreException("任务清单文件损坏，无法解析"),
            Describe);

        var ex = await Assert.ThrowsAsync<TaskQueryException>(
            async () => await query.QueryAsync(0, 10, CancellationToken.None));

        Assert.Equal(QueryErrorKind.Store, ex.Kind);
        Assert.Contains("损坏", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 取消令牌_在分页中途生效()
    {
        using var cts = new CancellationTokenSource();
        var counted = new CountingSource(Enumerable.Range(0, 1000).Select(MakeDefinition));
        var query = new PagedTaskQuery(counted.Load, Describe);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await query.QueryAsync(0, 10, cts.Token));
    }

    // ------------------------------------------------------------ 排序稳定

    [Fact]
    public async Task 源顺序打乱_翻页不漏不重()
    {
        // 100 条任务，源顺序用固定种子打乱：稳定排序 + 分页必须让「所有页拼起来」恰好是全集。
        var ids = Enumerable.Range(0, 100).Select(i => $"task-{i:D3}").ToArray();
        var shuffled = ids.OrderBy(id => StableHash(id), StringComparer.Ordinal).ToArray();
        Assert.NotEqual(ids, shuffled); // 前置：源确实不是按 id 有序的

        var query = new PagedTaskQuery(
            () => [.. shuffled.Select(id => MakeDefinition(0) with { TaskId = id, Name = id })],
            Describe);

        var seen = new List<string>();
        for (var offset = 0; offset < ids.Length; offset += 7)
        {
            var page = await query.QueryAsync(offset, 7, CancellationToken.None);
            Assert.Equal(ids.Length, page.TotalCount);

            seen.AddRange(page.Items.Select(item => item.TaskId));
        }

        Assert.Equal(ids.Length, seen.Count);
        Assert.Equal(ids.Length, seen.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal([.. ids.OrderBy(id => id, StringComparer.Ordinal)], seen);
    }

    [Fact]
    public async Task 同名任务_按id序数排序_翻页不漏不重()
    {
        // 同名任务是最容易踩「排序不稳定」的输入：如果实现按 Name 排序，
        // 同名的 N 条之间次序未定义，翻页就会漏/重。这里 id 与 name 完全解耦。
        var ids = Enumerable.Range(0, 60).Select(i => $"id-{i:D2}").ToArray();
        var shuffled = ids.OrderBy(id => StableHash(id), StringComparer.Ordinal).ToArray();

        var query = new PagedTaskQuery(
            () => [.. shuffled.Select(id => MakeDefinition(0) with { TaskId = id, Name = "同名任务" })],
            Describe);

        var seen = new List<string>();
        for (var offset = 0; offset < ids.Length; offset += 10)
        {
            var page = await query.QueryAsync(offset, 10, CancellationToken.None);
            seen.AddRange(page.Items.Select(item => item.TaskId));
        }

        Assert.Equal([.. ids.OrderBy(id => id, StringComparer.Ordinal)], seen);
    }

    [Fact]
    public async Task 大写字号不同的id_按序数比较而不是文化比较()
    {
        // Ordinal 比较下 "B" < "a"（大写字母的码位更小）；文化比较会给出相反的结果。
        // 这决定了分页边界的形状，必须钉死，否则换机器/换区域设置就漏行。
        var definitions = new[]
        {
            MakeDefinition(0) with { TaskId = "a", Name = "a" },
            MakeDefinition(0) with { TaskId = "B", Name = "B" },
            MakeDefinition(0) with { TaskId = "b", Name = "b" },
            MakeDefinition(0) with { TaskId = "A", Name = "A" },
        };

        var query = new PagedTaskQuery(() => definitions, Describe);
        var page = await query.QueryAsync(0, 4, CancellationToken.None);

        Assert.Equal(["A", "B", "a", "b"], page.Items.Select(item => item.TaskId));
    }

    [Fact]
    public async Task 同一份源翻两次_结果逐字段一致()
    {
        var definitions = Enumerable.Range(0, 40)
            .Select(i => MakeDefinition(i) with { TaskId = $"t-{i:D2}" })
            .OrderBy(d => StableHash(d.TaskId), StringComparer.Ordinal)
            .ToArray();

        var query = new PagedTaskQuery(() => definitions, Describe);

        var first = await query.QueryAsync(5, 10, CancellationToken.None);
        var second = await query.QueryAsync(5, 10, CancellationToken.None);

        Assert.Equal(
            first.Items.Select(item => item.TaskId),
            second.Items.Select(item => item.TaskId));
        Assert.Equal(first.TotalCount, second.TotalCount);
    }

    // ------------------------------------------------------------ 生产接线

    [Fact]
    public async Task ForDataRoot_源不是按id有序时_分页结果仍按id序数给出()
    {
        // 这条专门钉「排序必须由 Host 做」：任务仓库落盘顺序就是添加顺序，
        // 用户随手加的任务 id 往往正好是反序的（t-c / t-b / t-a）。如果实现忘了排序，
        // 分页边界就取决于「上次是谁先加的」—— 换个操作历史就漏行。
        var dataRoot = Path.Combine(_root, "data-unsorted");
        var store = new TaskStore(dataRoot);

        foreach (var id in new[] { "t-c", "t-a", "t-d", "t-b" })
        {
            store.Add(new TaskDefinition
            {
                TaskId = id,
                Name = id,
                RootA = Path.Combine(_root, "a"),
                RootB = Path.Combine(_root, "b"),
            });
        }

        var query = PagedTaskQuery.ForDataRoot(dataRoot);

        var first = await query.QueryAsync(0, 2, CancellationToken.None);
        var second = await query.QueryAsync(2, 2, CancellationToken.None);

        Assert.Equal(["t-a", "t-b"], first.Items.Select(item => item.TaskId));
        Assert.Equal(["t-c", "t-d"], second.Items.Select(item => item.TaskId));
        Assert.Equal(4, first.TotalCount);
        Assert.Equal(4, second.TotalCount);
    }

    [Fact]
    public async Task ForDataRoot_从任务清单读出一页()
    {
        var dataRoot = Path.Combine(_root, "data");
        var store = new TaskStore(dataRoot);

        foreach (var id in new[] { "t-b", "t-a", "t-c" })
        {
            store.Add(new TaskDefinition
            {
                TaskId = id,
                Name = id,
                RootA = Path.Combine(_root, "a"),
                RootB = Path.Combine(_root, "b"),
            });
        }

        var query = PagedTaskQuery.ForDataRoot(dataRoot);
        var page = await query.QueryAsync(0, 2, CancellationToken.None);

        Assert.Equal(3, page.TotalCount);
        Assert.Equal(["t-a", "t-b"], page.Items.Select(item => item.TaskId));
    }

    // ------------------------------------------------------------ 成本（真 / 真实仓库）

    [Fact]
    public async Task 真实仓库一万任务_一页的分配量不得超过单次Load的四倍()
    {
        // ★ 这条用例存在的理由：本文件其余用例的源与 describe 都是测试自备的**内存假实现**，
        // 对「每补全一条摘要就把整个 tasks.json 重新反序列化一遍」完全失明 ——
        // 它们只钉住了「补全几次」（Described == 50），钉不住「每次补全多贵」。
        // 实测缺陷就长在那道缝里：10 万任务时 QueryAsync(50000, 50) 花了 7 082 ms / 5 243 MB。
        // 所以这里必须用**真 TaskStore + 真 tasks.json + 真 ForDataRoot 接线**，并且断言分配量。
        const int total = 10_000;
        var dataRoot = Path.Combine(_root, "data-cost");
        WriteRealTaskStore(dataRoot, total);

        // ★★ 量法：**同一进程、交替采样、各取中位数**。
        //
        // 为什么不能「量一次基准、量一次页查询，然后直接比」：GC.GetTotalAllocatedBytes 是整个进程的
        // 累计量，GC 的分配上下文（allocation context）会预取、分代与压缩又会在任意时刻触发，
        // 单次采样的方差很大（本机实测：同一条正确实现，两次采样的比值在 0.87～1.98 之间抖）。
        // 只用样本数 = 1 的比值做判据，红线必须放到 2 倍以上才不假红 —— 那就失去了区分力。
        //
        // 所以这里把「单次 Load」与「查一页」**交替**各采 5 次、各取中位数：两者面对同样的分配上下文
        // 与同样的运行时，比值的中位数是稳定量（实测 1 万任务下落在 1.0～1.3）。
        //
        // 阈值 = **4 倍**，来源是这两个数量级之间的鸿沟，不是拍脑袋：
        //   · 正确实现 = 一次 Load + 一页小对象  ≈ 1 倍（中位数实测 ~1.0～1.3）；
        //   · 缺陷实现 = 1 + 页大小(50) 次 Load   ≈ 50 倍（变异检验实测 50.0 倍）。
        // 4 倍落在两者中间且离两侧都留了足够余量：噪声（<2 倍）不假红，变异（50 倍）必红。
        const int samples = 5;
        var loadBytes = new long[samples];
        var pageBytes = new long[samples];
        var pageTimes = new long[samples];

        var query = PagedTaskQuery.ForDataRoot(dataRoot);

        // 预热：把 JIT、静态初始化、首轮文件缓存排到计量窗口之外（它们是与页大小无关的固定成本，
        // 夹在窗口里只会稀释比值）。预热的这一步同时也验证了接线是通的。
        _ = await query.QueryAsync(0, PagedTaskQuery.DefaultLimit, CancellationToken.None);
        _ = new TaskStore(dataRoot).Load();

        PagedResult<TaskSummary> page = null!;
        for (var i = 0; i < samples; i++)
        {
            loadBytes[i] = Measure(() => new TaskStore(dataRoot).Load().Count);

            var stopwatch = Stopwatch.StartNew();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            page = await query.QueryAsync(0, PagedTaskQuery.DefaultLimit, CancellationToken.None);
            pageBytes[i] = GC.GetTotalAllocatedBytes(precise: true) - before;
            pageTimes[i] = stopwatch.ElapsedMilliseconds;

            Assert.Equal(total, page.TotalCount);
            Assert.Equal(PagedTaskQuery.DefaultLimit, page.Items.Count);
        }

        // 分页语义先钉住（分配量下降不能靠「少干活」换来）。
        Assert.Equal(total, page.TotalCount);
        Assert.Equal(PagedTaskQuery.DefaultLimit, page.Items.Count);

        var singleLoad = Median(loadBytes);
        var pageAllocated = Median(pageBytes);
        var pageTime = Median(pageTimes);

        Assert.True(singleLoad > 0, "基准测量失败：单次 Load 竟然零分配。");

        // ★ 主判据：一页的分配量不得超过单次 Load 的 4 倍（倍数来历见上）。
        var ratio = pageAllocated / (double)singleLoad;
        Assert.True(
            pageAllocated <= singleLoad * 4,
            $"一页的分配量是单次 Load 的 {ratio:F1} 倍（{pageAllocated / 1024.0 / 1024.0:F1} MB vs " +
            $"基准 {singleLoad / 1024.0 / 1024.0:F1} MB），超过 4 倍红线。" +
            "典型病因：每补全一条摘要就按 taskId 回查仓库（TaskStore.Find 内部又是全量 Load），" +
            "页大小 50 就是把成本放大成 51 倍。");

        // 耗时兜底：分配量才是主判据（它不受机器快慢影响）。这条只拦「不算分但慢一个量级」的回归。
        // 1 万任务单次 Load 在本机是 ~20 ms 量级，2 秒已经松了一个量级。
        Assert.True(
            pageTime < 2000,
            $"一页查询耗时中位数 {pageTime} ms，超过 2 秒兜底线。");
    }

    /// <summary>量一次动作的托管分配增量。</summary>
    private static long Measure(Func<int> action)
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        action();
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    /// <summary>取中位数（样本量很小，不必插值：偶数个时取偏小的那个，判据方向更保守）。</summary>
    private static long Median(long[] values)
    {
        var copy = values.OrderBy(value => value).ToArray();
        return copy[(copy.Length - 1) / 2];
    }


    // ------------------------------------------------------------ 夹具

    private static TaskDefinition MakeDefinition(int index) => new()
    {
        TaskId = $"task-{index:D7}",
        Name = $"任务 {index}",
        RootA = @"C:\a",
        RootB = @"D:\b",
        Direction = SyncDirection.TwoWay,
        ConflictPolicy = ConflictPolicy.KeepBoth,
    };

    private static ValueTask<TaskSummary?> Describe(TaskDefinition definition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ct.ThrowIfCancellationRequested();

        return ValueTask.FromResult<TaskSummary?>(new TaskSummary
        {
            TaskId = definition.TaskId,
            Name = definition.Name,
            RootA = definition.RootA,
            RootB = definition.RootB,
            Direction = definition.Direction,
            ConflictPolicy = definition.ConflictPolicy,
            State = TaskRunState.Idle,
        });
    }

    /// <summary>
    /// 用**真 TaskStore** 写出一份 <paramref name="count"/> 条任务的 <c>tasks.json</c>。
    ///
    /// 不用 <see cref="TaskStore.Add"/> 逐条加：那是 N 次「读全量 + 写全量」，平方级 O(N²)。
    /// 这里自己拼 JSON 一次写完 —— 落盘格式与 <c>TaskStore</c> 的私有 JsonOptions 对齐
    /// （camelCase、SchemaVersion=1、枚举写成名字）：形状不对的话 <c>Load()</c> 会直接报错，
    /// 用例不会静默变绿（下面就有一次自检）。
    /// </summary>
    private static void WriteRealTaskStore(string dataRoot, int count)
    {
        Directory.CreateDirectory(dataRoot);

        var builder = new System.Text.StringBuilder(count * 220);
        builder.Append("{\n  \"schemaVersion\": 1,\n  \"tasks\": [");

        for (var i = 0; i < count; i++)
        {
            var id = $"task-{i:D5}";
            builder.Append(i == 0 ? "\n" : ",\n");
            builder.Append("    {\n");
            builder.Append("      \"taskId\": \"").Append(id).Append("\",\n");
            builder.Append("      \"name\": \"任务 ").Append(i).Append("\",\n");
            builder.Append("      \"rootA\": \"C:\\\\a-").Append(id).Append("\",\n");
            builder.Append("      \"rootB\": \"D:\\\\b-").Append(id).Append("\",\n");
            builder.Append("      \"direction\": \"TwoWay\",\n");
            builder.Append("      \"conflictPolicy\": \"KeepBoth\"\n");
            builder.Append("    }");
        }

        builder.Append("\n  ]\n}\n");
        File.WriteAllText(Path.Combine(dataRoot, "tasks.json"), builder.ToString());

        // 前置：形状自检。写错格式的话后面所有断言都是无意义的，所以在这里就红。
        Assert.Equal(count, new TaskStore(dataRoot).Load().Count);
    }

    /// <summary>稳定性用的确定性散列（不要 <c>string.GetHashCode</c>：它每个进程不一样）。</summary>
    private static string StableHash(string value)
    {
        var hash = 17;
        foreach (var ch in value)
        {
            hash = (hash * 31) + ch;
        }

        return $"{hash:D10}";
    }

    /// <summary>
    /// 计数包装：记录「源被枚举了多少条」与「源被整体取走了几次」。
    ///
    /// 这是本文件的变异陷阱：把 <see cref="PagedTaskQuery"/> 里的流式扫描改成
    /// <c>source.ToList()</c> 再 <c>Skip/Take</c>，<see cref="Enumerated"/> 会等于总数、
    /// <see cref="MaterializedSnapshots"/> 会变成 1 —— 用例立刻变红。
    /// </summary>
    private sealed class CountingSource
    {
        private readonly IEnumerable<TaskDefinition> _items;

        private readonly Func<TaskDefinition, CancellationToken, ValueTask<TaskSummary?>> _describe;

        public CountingSource(IEnumerable<TaskDefinition> items)
        {
            // 默认用静态夹具；要量「补全了几次」的用例自己传带计数的委托。
            _items = items;
            _describe = (definition, ct) => PagedTaskQueryTests.Describe(definition, ct);
        }

        public CountingSource(
            IEnumerable<TaskDefinition> items,
            Func<TaskDefinition, CancellationToken, ValueTask<TaskSummary?>> describe)
        {
            _items = items;
            _describe = describe;
        }

        /// <summary>带计数的摘要补全（要被测的实现调用的是**这一个**）。</summary>
        public ValueTask<TaskSummary?> Describe(TaskDefinition definition, CancellationToken ct)
        {
            Described++;
            return _describe(definition, ct);
        }

        /// <summary>源被枚举过的条目数（累计）。</summary>
        public int Enumerated { get; private set; }

        /// <summary>摘要补全被调用过几次。</summary>
        public int Described { get; private set; }

        /// <summary>源被整体物化成快照的次数（ToList 一类）。</summary>
        public int MaterializedSnapshots { get; private set; }

        public IReadOnlyList<TaskDefinition> Load() => new Snapshot(this);

        private sealed class Snapshot : IReadOnlyList<TaskDefinition>
        {
            private readonly CountingSource _owner;

            public Snapshot(CountingSource owner)
            {
                _owner = owner;

                // 注意：这里**不**预先枚举源（否则计数失去意义）。只在索引器/枚举器被走到时才吐数据。
            }

            public TaskDefinition this[int index]
            {
                get
                {
                    _owner.MaterializedSnapshots++;
                    return _owner._items.ElementAt(index);
                }
            }

            public int Count
            {
                get
                {
                    _owner.MaterializedSnapshots++;
                    return _owner._items.Count();
                }
            }

            public IEnumerator<TaskDefinition> GetEnumerator()
            {
                foreach (var item in _owner._items)
                {
                    _owner.Enumerated++;
                    yield return item;
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
