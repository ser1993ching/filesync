using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Recycle;

namespace FileSync.Tests;

/// <summary>
/// 回收区界面的 Host 侧验收（阶段 4 界面债）：查看 / 定位 / 还原。
///
/// 四条主线（对应任务书的三条铁律 + 一条失败语义）：
/// <list type="number">
/// <item><b>看一眼绝不写</b>：List / Inspect 跑完，回收区与两侧 root 的字节数、条目都没变；</item>
/// <item><b>绝不覆盖</b>：目标已存在 → 拒绝，且原因可读；</item>
/// <item><b>失败要么全成、要么全不动</b>：被拒绝之后源文件仍在回收区原处；</item>
/// <item><b>真分页</b>：TotalCount 是总数，但一页只有 limit 条。</item>
/// </list>
///
/// 用的是**真实文件系统**（Windows 端点），不是 FakeEndpoint：
/// 「绝不覆盖」这条判断写在 <c>MoveFromRecycleAsync</c> 里，用假端点测等于测自己的替身。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class HostRecycleCenterTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _stateA;
    private readonly string _stateB;

    public HostRecycleCenterTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-recycle-center-" + Guid.NewGuid().ToString("N"));

        _dataRoot = Path.Combine(_basePath, "data");
        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");
        _stateA = Path.Combine(_basePath, "state-a");
        _stateB = Path.Combine(_basePath, "state-b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_stateA);
        Directory.CreateDirectory(_stateB);
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_basePath))
                {
                    Directory.Delete(_basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 看一眼绝不写

    [Fact]
    public async Task 列表_是只读的_看一眼不产生任何写()
    {
        CreateTask("t1");
        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "payload", new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));

        var before = SnapshotTree(_basePath);

        var service = new RecycleCenterService(_dataRoot);

        var (page, summary) = await service.ListAsync("t1", null, 0, 50, CancellationToken.None);

        Assert.Single(page.Items);
        Assert.Equal(1, summary.TotalCount);

        // ★ 只读：目录树一个字节都没变（没建、没删、没改 mtime）。
        Assert.Equal(before, SnapshotTree(_basePath));

        // 回收区里的东西还在原处。
        Assert.True(File.Exists(Absolute(area, recyclePath)));
    }

    [Fact]
    public async Task 单条目_是只读的_看一眼不产生任何写()
    {
        CreateTask("t1");
        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "payload", DateTimeOffset.UtcNow);

        var before = SnapshotTree(_basePath);

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.InspectAsync("t1", "a", recyclePath.Value, CancellationToken.None);

        Assert.True(response.Ok);
        Assert.NotNull(response.Entry);
        Assert.Equal("File", response.ActualKind);
        Assert.True(response.Restorable);

        Assert.Equal(before, SnapshotTree(_basePath));
    }

    // ---------------------------------------------------------------- 真分页 + 两侧

    [Fact]
    public async Task 列表_真分页_一页只有limit条但总数是全部()
    {
        CreateTask("t1");

        var areaA = AreaOf("a");
        var areaB = AreaOf("b");

        for (var i = 0; i < 5; i++)
        {
            SeedRecycleEntry(areaA, "op-a" + i, $"a{i}.txt", "x", new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero).AddMinutes(i));
            SeedRecycleEntry(areaB, "op-b" + i, $"b{i}.txt", "y", new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero).AddMinutes(i));
        }

        var service = new RecycleCenterService(_dataRoot);

        var (firstPage, firstSummary) = await service.ListAsync("t1", null, 0, 3, CancellationToken.None);

        // ★ 总数是 10，但这一页只有 3 条 —— UI 永远只拿一页。
        Assert.Equal(10, firstPage.TotalCount);
        Assert.Equal(3, firstPage.Items.Count);
        Assert.Equal(10, firstSummary.TotalCount);

        // 前 5 条属于 A 侧，且按端点的「由旧到新」顺序。
        Assert.All(firstPage.Items, item => Assert.Equal("a", item.Side));

        var (secondPage, _) = await service.ListAsync("t1", null, 5, 3, CancellationToken.None);

        Assert.Equal(3, secondPage.Items.Count);
        Assert.All(secondPage.Items, item => Assert.Equal("b", item.Side));

        // 分页拼起来不漏不重。
        var (allPage, _) = await service.ListAsync("t1", null, 0, 50, CancellationToken.None);

        Assert.Equal(10, allPage.Items.Count);
        Assert.Equal(10, allPage.Items.Select(i => i.RecyclePath).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task 列表_只看一侧时不混入另一侧()
    {
        CreateTask("t1");

        SeedRecycleEntry(AreaOf("a"), "op-a", "a.txt", "x", DateTimeOffset.UtcNow);
        SeedRecycleEntry(AreaOf("b"), "op-b", "b.txt", "y", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        var (page, summary) = await service.ListAsync("t1", "b", 0, 50, CancellationToken.None);

        var entry = Assert.Single(page.Items);

        Assert.Equal("b", entry.Side);
        Assert.Equal("b.txt", entry.OriginalName);
        Assert.Equal(["b"], summary.AvailableSides);
    }

    [Fact]
    public async Task 列表_空回收区给空页而不是报错()
    {
        CreateTask("t1");

        var service = new RecycleCenterService(_dataRoot);

        var (page, summary) = await service.ListAsync("t1", null, 0, 50, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
        Assert.Contains("空", summary.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 列表_摘要必须写明推定目标这条限制()
    {
        CreateTask("t1");

        SeedRecycleEntry(AreaOf("a"), "op-1", "x.txt", "payload", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        var (_, summary) = await service.ListAsync("t1", null, 0, 50, CancellationToken.None);

        // ★ 不许把「推定目标」说成精确还原：这条限制必须在摘要里出现。
        Assert.Contains("推定", summary.Note, StringComparison.Ordinal);
        Assert.Contains("原名", summary.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 列表_条目给的是推定目标而不是原相对路径()
    {
        CreateTask("t1");

        // 原来在 a/sub/ 下，回收区只留 basename。
        SeedRecycleEntry(AreaOf("a"), "op-1", "x.txt", "payload", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        var (page, _) = await service.ListAsync("t1", null, 0, 50, CancellationToken.None);

        var entry = Assert.Single(page.Items);

        // 推定目标就是 basename —— 这条正是「原相对路径丢了」的实证，别改成 a/sub/x.txt。
        Assert.Equal("x.txt", entry.SuggestedTarget);
        Assert.Equal("x.txt", entry.OriginalName);
    }

    // ---------------------------------------------------------------- 还原：绝不覆盖

    [Fact]
    public async Task 还原_目标已存在时拒绝_且源文件仍在回收区()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "回收区里的版本", DateTimeOffset.UtcNow);

        // 正式路径上已经有一个文件（可能是用户后来又建的）。
        File.WriteAllText(Path.Combine(_rootA, "old.txt"), "正式路径上的版本", new UTF8Encoding(false));

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.RestoreAsync("t1", "a", recyclePath.Value, "old.txt", CancellationToken.None);

        Assert.False(response.Succeeded);
        Assert.Equal("TargetExists", response.RefusalKind);
        Assert.Contains("拒绝覆盖", response.Message!, StringComparison.Ordinal);

        // ★ 绝不覆盖：正式路径上的内容原封不动。
        Assert.Equal("正式路径上的版本", File.ReadAllText(Path.Combine(_rootA, "old.txt")));

        // ★ 失败要全不动：源文件仍在回收区原处，没被搬走、也没被删。
        var recycleAbsolute = Absolute(area, recyclePath);
        Assert.True(File.Exists(recycleAbsolute));
        Assert.Equal("回收区里的版本", File.ReadAllText(recycleAbsolute));
    }

    [Fact]
    public async Task 还原_目标已存在时拒绝_措辞要说清源文件没动()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "x", DateTimeOffset.UtcNow);

        File.WriteAllText(Path.Combine(_rootA, "old.txt"), "occupied", new UTF8Encoding(false));

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.RestoreAsync("t1", "a", recyclePath.Value, "old.txt", CancellationToken.None);

        // 用户最怕「搬一半没了」：拒绝的措辞必须写清源文件还在。
        Assert.Contains("回收区原处", response.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 还原_目标合法时把文件搬回正式路径()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "payload", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.RestoreAsync("t1", "a", recyclePath.Value, "restored.txt", CancellationToken.None);

        Assert.True(response.Succeeded);
        Assert.Equal("payload", File.ReadAllText(Path.Combine(_rootA, "restored.txt")));

        // 搬走之后回收区里就不该还有它。
        Assert.False(File.Exists(Absolute(area, recyclePath)));
    }

    // ---------------------------------------------------------------- 还原：路径校验

    [Fact]
    public async Task 还原_目标路径穿越一律拒绝()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "payload", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        foreach (var target in new[] { "../escape.txt", "..\\escape.txt", "/abs.txt", "C:/abs.txt", "sub/../x.txt", "x:*" })
        {
            var response = await service.RestoreAsync("t1", "a", recyclePath.Value, target, CancellationToken.None);

            Assert.False(response.Succeeded);
            Assert.Equal("TargetInvalid", response.RefusalKind);

            // 源文件没被动。
            Assert.True(File.Exists(Absolute(area, recyclePath)));
        }
    }

    [Fact]
    public async Task 还原_空目标不许兜底成恢复到根目录()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "payload", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.RestoreAsync("t1", "a", recyclePath.Value, "   ", CancellationToken.None);

        Assert.False(response.Succeeded);
        Assert.Equal("TargetInvalid", response.RefusalKind);

        // ★ 不许悄悄兜底成「恢复到根目录」。
        Assert.Contains("推定目标", response.Message!, StringComparison.Ordinal);
        Assert.True(File.Exists(Absolute(area, recyclePath)));
    }

    [Fact]
    public async Task 还原_目标是状态目录时拒绝()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecycleEntry(area, "op-1", "old.txt", "payload", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        // 恢复进数据目录 = 把用户数据塞进状态区（会被清理器误伤，用户也找不到）。
        // 用绝对路径：相对路径本来就出不去 root，这里测的是「想拿绝对路径钻进状态区」。
        var response = await service.RestoreAsync(
            "t1",
            "a",
            recyclePath.Value,
            Path.Combine(_stateA, "sneaky.txt"),
            CancellationToken.None);

        Assert.False(response.Succeeded);
        Assert.Equal("TargetInvalid", response.RefusalKind);
        Assert.Contains("绝对路径", response.Message!, StringComparison.Ordinal);
        Assert.True(File.Exists(Absolute(area, recyclePath)));
    }

    [Fact]
    public async Task 还原_回收区路径不合法时拒绝()
    {
        CreateTask("t1");

        var service = new RecycleCenterService(_dataRoot);

        foreach (var bad in new[] { "not-a-path", "20260102/op/x/y", "../../etc/passwd", "20260102/bad:op/x.txt" })
        {
            var response = await service.RestoreAsync("t1", "a", bad, "x.txt", CancellationToken.None);

            Assert.False(response.Succeeded);
            Assert.Equal("TargetInvalid", response.RefusalKind);
        }
    }

    [Fact]
    public async Task 还原_条目已不在回收区时拒绝且不写()
    {
        CreateTask("t1");

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.RestoreAsync(
            "t1",
            "a",
            "20260102/op-ghost/ghost.txt",
            "ghost.txt",
            CancellationToken.None);

        Assert.False(response.Succeeded);
        Assert.Equal("NotInRecycle", response.RefusalKind);

        // 拒绝之后不会凭空在 root 里造出文件。
        Assert.False(File.Exists(Path.Combine(_rootA, "ghost.txt")));
    }

    // ---------------------------------------------------------------- 占位目录

    [Fact]
    public async Task 占位目录_如实标注且可还原()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        var recyclePath = SeedRecyclePlaceholder(area, "op-dir", "emptydir", DateTimeOffset.UtcNow);

        var service = new RecycleCenterService(_dataRoot);

        var inspect = await service.InspectAsync("t1", "a", recyclePath.Value, CancellationToken.None);

        Assert.True(inspect.Ok);
        Assert.Equal("Directory", inspect.ActualKind);

        // ★ 占位目录同样需要写（Length=0 不等于「没东西」）。
        Assert.True(inspect.Restorable);
        Assert.Contains("占位", inspect.Note, StringComparison.Ordinal);

        var (page, _) = await service.ListAsync("t1", "a", 0, 50, CancellationToken.None);
        var entry = Assert.Single(page.Items);

        Assert.Equal("Directory", entry.Kind);
        Assert.Equal(0, entry.Length);
    }

    [Fact]
    public async Task 单条目_已被清理时如实说不在而不是报错()
    {
        CreateTask("t1");

        var service = new RecycleCenterService(_dataRoot);

        var response = await service.InspectAsync("t1", "a", "20260102/op-gone/gone.txt", CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Null(response.Entry);
        Assert.Equal("Missing", response.ActualKind);
        Assert.False(response.Restorable);
        Assert.Contains("不在回收区", response.Note, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 管道往返

    [Fact]
    public async Task 管道_回收区命令能往返()
    {
        CreateTask("t1");

        var area = AreaOf("a");
        SeedRecycleEntry(area, "op-1", "old.txt", "payload", DateTimeOffset.UtcNow);

        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            null,
            null,
            null,
            null,
            new RecycleCenterService(_dataRoot));

        var (listed, _) = await host.DispatchAsync(
            "{\"kind\":\"ListRecycle\",\"taskId\":\"t1\",\"offset\":0,\"limit\":50}",
            CancellationToken.None);

        Assert.True(listed.Ok, listed.Error);

        var (inspected, _) = await host.DispatchAsync(
            "{\"kind\":\"GetRecycleEntry\",\"taskId\":\"t1\",\"side\":\"a\","
                + "\"recyclePath\":\"" + SeedPathOf(area) + "\"}",
            CancellationToken.None);

        Assert.True(inspected.Ok, inspected.Error);
    }

    [Fact]
    public async Task 管道_还原命令缺targetPath时拒绝()
    {
        CreateTask("t1");

        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            null,
            null,
            null,
            null,
            new RecycleCenterService(_dataRoot));

        var (response, _) = await host.DispatchAsync(
            "{\"kind\":\"RestoreRecycleEntry\",\"taskId\":\"t1\",\"side\":\"a\",\"recyclePath\":\"20260102/op/x.txt\"}",
            CancellationToken.None);

        Assert.False(response.Ok);
        Assert.Contains("targetPath", response.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 管道_未装配回收区服务时明说不支持()
    {
        CreateTask("t1");

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot));

        var (response, _) = await host.DispatchAsync(
            "{\"kind\":\"ListRecycle\",\"taskId\":\"t1\",\"offset\":0,\"limit\":50}",
            CancellationToken.None);

        Assert.False(response.Ok);
        Assert.Contains("未装配", response.Error!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 夹具

    private WindowsFileSystemEndpoint AreaOf(string side) =>
        WindowsFileSystemEndpoint.CreateProbed(
            side == "a" ? _rootA : _rootB,
            resolveFileIds: false,
            stateRootPath: side == "a" ? _stateA : _stateB);

    private static RecyclePath SeedRecycleEntry(
        WindowsFileSystemEndpoint endpoint,
        string operationId,
        string originalName,
        string content,
        DateTimeOffset createdAt)
    {
        var path = RecyclePath.ForOperation(createdAt, operationId, originalName);
        var absolute = Absolute(endpoint, path);

        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new UTF8Encoding(false));

        return path;
    }

    private static RecyclePath SeedRecyclePlaceholder(
        WindowsFileSystemEndpoint endpoint,
        string operationId,
        string originalName,
        DateTimeOffset createdAt)
    {
        var path = RecyclePath.ForOperation(createdAt, operationId, originalName);
        var absolute = Absolute(endpoint, path);

        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        Directory.CreateDirectory(absolute);

        return path;
    }

    private static string Absolute(IFileSystemEndpoint endpoint, RecyclePath path) =>
        Path.Combine(
            endpoint.RecycleRootPath,
            path.Value.Replace('/', Path.DirectorySeparatorChar));

    private string SeedPathOf(WindowsFileSystemEndpoint endpoint)
    {
        var root = endpoint.RecycleRootPath;
        var buckets = Directory.GetDirectories(root);

        foreach (var bucket in buckets)
        {
            foreach (var op in Directory.GetDirectories(bucket))
            {
                foreach (var entry in Directory.GetFileSystemEntries(op))
                {
                    var dateBucket = Path.GetFileName(bucket);

                    if (RecyclePath.TryCreate(dateBucket, Path.GetFileName(op), Path.GetFileName(entry), out var path, out _))
                    {
                        return path.Value;
                    }
                }
            }
        }

        throw new InvalidOperationException("夹具里没有回收区条目。");
    }

    /// <summary>
    /// 目录树快照（路径 + 类型/长度 + 最后写入时间），用来断言「一眼看去什么都没变」。
    ///
    /// 目录只记类型、**不记 mtime**：目录的 mtime 会被子项创建/改名带动，
    /// 它既不能证明写也不能证明没写，拿它做断言只会造出假红。文件则连 mtime 一起记。
    /// </summary>
    private static string SnapshotTree(string root)
    {
        var builder = new StringBuilder();

        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            builder.Append(path).Append('|');

            if (Directory.Exists(path))
            {
                builder.Append("D\n");
                continue;
            }

            var info = new FileInfo(path);

            builder.Append(info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append('|')
                .Append(info.LastWriteTimeUtc.Ticks)
                .Append('\n');
        }

        return builder.ToString();
    }

    private void CreateTask(string taskId)
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = "回收区测试",
            RootA = _rootA,
            RootB = _rootB,
            StateRootA = _stateA,
            StateRootB = _stateB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
    }
}
