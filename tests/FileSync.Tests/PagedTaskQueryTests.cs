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

    private static ValueTask<TaskSummary?> Describe(string taskId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return ValueTask.FromResult<TaskSummary?>(new TaskSummary
        {
            TaskId = taskId,
            Name = taskId,
            RootA = @"C:\a",
            RootB = @"D:\b",
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            State = TaskRunState.Idle,
        });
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

        private readonly Func<string, CancellationToken, ValueTask<TaskSummary?>> _describe;

        public CountingSource(IEnumerable<TaskDefinition> items)
        {
            // 默认用静态夹具；要量「补全了几次」的用例自己传带计数的委托。
            _items = items;
            _describe = (taskId, ct) => PagedTaskQueryTests.Describe(taskId, ct);
        }

        public CountingSource(
            IEnumerable<TaskDefinition> items,
            Func<string, CancellationToken, ValueTask<TaskSummary?>> describe)
        {
            _items = items;
            _describe = describe;
        }

        /// <summary>带计数的摘要补全（要被测的实现调用的是**这一个**）。</summary>
        public ValueTask<TaskSummary?> Describe(string taskId, CancellationToken ct)
        {
            Described++;
            return _describe(taskId, ct);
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
