using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Scan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 排除规则在**扫描层**生效的验收（待办清单 #6）。
///
/// ### 这张卡要证明的事
///
/// <list type="number">
/// <item>被排除的文件**不算摘要**、被目录前缀规则覆盖的目录**不再枚举子树**
/// —— 排除从此真的省时间（以前只是「扫描照做、判定时忽略」）；</item>
/// <item>被排除的路径**仍然如实报出来**（索引里带排除标记）——
/// 否则用户会以为「规则没生效」；</item>
/// <item>★ **排除绝不产生删除结论**：被剪掉的子树在基线里若还有记录，
/// 判定必须把它判成「排除」而不是「不存在」；</item>
/// <item>规则改了，旧 checkpoint 必须作废（否则拿旧观察续扫会得出错误的删除结论）。</item>
/// </list>
///
/// 第 ③ 条是数据安全级别的：它由「规则匹配是路径级的、与它在不在索引里无关」保证，
/// 因此本文件里的用例既覆盖新行为，也覆盖「不许被改坏」。
/// </summary>
public sealed class ExcludeScanLayerTests : IDisposable
{
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _state;
    private readonly TaskWorkspace _workspace;

    public ExcludeScanLayerTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-exclude-scan-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        _workspace = TaskWorkspace.Create(_state, new SyncTask
        {
            TaskId = "task-exclude-scan",
            Name = "exclude-scan",
            EndpointA = Endpoint(_rootA),
            EndpointB = Endpoint(_rootB),
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
    }

    public void Dispose()
    {
        _workspace.Dispose();

        var basePath = Path.GetDirectoryName(_rootA)!;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(basePath))
                {
                    Directory.Delete(basePath, recursive: true);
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

    // ---------------------------------------------------------------- 规则语义

    [Theory]
    [InlineData("build/", "build", true)]
    [InlineData("build/", "build/x.txt", true)]
    [InlineData("build/", "builds", false)]
    [InlineData("build/", "other/build", false)]
    [InlineData("build", "build", false)] // 普通规则只匹配那一个路径
    [InlineData("**/node_modules", "a/node_modules", false)]
    public void 子树覆盖_只有目录前缀规则算数(string pattern, string path, bool expected)
    {
        var rules = new ExcludeRuleSet([pattern]);

        Assert.Equal(expected, rules.CoversSubtree(RelativePath.Parse(path)));
    }

    [Fact]
    public void 签名_规则顺序不影响_规则内容影响()
    {
        var first = new ExcludeRuleSet(["a/", "b.txt"]);
        var reordered = new ExcludeRuleSet(["b.txt", "a/"]);
        var other = new ExcludeRuleSet(["a/", "c.txt"]);

        Assert.Equal(first.Signature(), reordered.Signature());
        Assert.NotEqual(first.Signature(), other.Signature());
        Assert.NotEqual(first.Signature(), ExcludeRuleSet.Empty.Signature());
    }

    [Fact]
    public void 签名_比较规则不同则不同()
    {
        var insensitive = new ExcludeRuleSet(["Build/"], StringComparison.OrdinalIgnoreCase);
        var sensitive = new ExcludeRuleSet(["Build/"], StringComparison.Ordinal);

        Assert.NotEqual(insensitive.Signature(), sensitive.Signature());
    }

    // ---------------------------------------------------------------- 扫描层

    [Fact]
    public async Task 被排除的文件不算摘要_但仍进索引并带排除标记()
    {
        var endpoint = new CountingEndpoint(BuildTree());
        var options = Options(NewIndexDirectory()) with
        {
            ComputeDigests = true,
            Excludes = new ExcludeRuleSet(["skip.txt"]),
        };

        var entries = await ScanAsync(endpoint, options);

        var skipped = entries.Single(entry => entry.Path.Value == "skip.txt");
        Assert.True(skipped.IsExcluded, "被排除的路径必须带排除标记（否则判定层会以为它不存在了）。");
        Assert.Null(skipped.FullHash);
        Assert.Equal(0, endpoint.ReadCountOf("skip.txt"));
        Assert.Equal(1, endpoint.ReadCountOf("keep.txt"));

        // 没被排除的文件照常算摘要。
        var kept = entries.Single(entry => entry.Path.Value == "keep.txt");
        Assert.False(kept.IsExcluded);
        Assert.NotNull(kept.FullHash);
    }

    [Fact]
    public async Task 被排除的目录不再枚举_但仍进索引并带排除标记()
    {
        var inner = BuildTree();
        var endpoint = new CountingEndpoint(inner);
        var options = Options(NewIndexDirectory()) with
        {
            ComputeDigests = true,
            Excludes = new ExcludeRuleSet(["build/"]),
        };

        var entries = await ScanAsync(endpoint, options);

        // 整棵子树没有被枚举（这才叫「省时间」）。
        Assert.Equal(0, inner.EnumerationCountOf("build"));

        // 但目录本身仍在索引里，且带排除标记 —— 用户要看得见「我排掉了它」。
        var directory = entries.Single(entry => entry.Path.Value == "build");
        Assert.True(directory.IsExcluded);
        Assert.True(directory.IsDirectory);

        // 子树里的内容一个都没进索引（它们没有被观察）。
        Assert.DoesNotContain(entries, entry => entry.Path.Value.StartsWith("build/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 普通规则命中的目录仍然会被枚举_否则子项会凭空消失()
    {
        var inner = BuildTree();
        var endpoint = new CountingEndpoint(inner);

        // "build"（没有末尾斜杠）只匹配那一个路径：它下面的文件**不在**排除范围内。
        var options = Options(NewIndexDirectory()) with
        {
            ComputeDigests = true,
            Excludes = new ExcludeRuleSet(["build"]),
        };

        var entries = await ScanAsync(endpoint, options);

        // 目录被枚举了（子项仍然被观察）。
        Assert.Equal(1, inner.EnumerationCountOf("build"));

        var directory = entries.Single(entry => entry.Path.Value == "build");
        Assert.True(directory.IsExcluded);

        // 子项在索引里，且**不是**排除项。
        var child = entries.Single(entry => entry.Path.Value == "build/out.txt");
        Assert.False(child.IsExcluded);
    }

    [Fact]
    public async Task 没有规则时行为与以前完全一致()
    {
        var inner = BuildTree();
        var endpoint = new CountingEndpoint(inner);

        var entries = await ScanAsync(endpoint, Options(NewIndexDirectory()) with { ComputeDigests = true });

        Assert.Equal(1, inner.EnumerationCountOf("build"));
        Assert.All(entries, entry => Assert.False(entry.IsExcluded));
    }

    // ---------------------------------------------------------------- 续扫

    [Fact]
    public async Task 规则变了_旧checkpoint作废_整轮重扫()
    {
        // —— 对照组：规则不变时 checkpoint 必须可用（否则下面的断言是空转）。
        var controlDirectory = NewIndexDirectory();

        var interrupting = BuildResumeTree();
        interrupting.FailEnumerationAtDirectory = 4;

        var control = new Scanner(Options(controlDirectory, checkpointEvery: 1) with
        {
            Excludes = new ExcludeRuleSet(["d/"]),
        });

        var (controlResult, controlFailure, _) = await TryScanAsync(control, interrupting, CancellationToken.None);

        Assert.Null(controlResult);
        Assert.NotNull(controlFailure);
        Assert.True(File.Exists(CheckpointPath(controlDirectory)), "中断后必须留下 checkpoint。");

        var controlEndpoint = BuildResumeTree();
        var controlResuming = new Scanner(Options(controlDirectory, checkpointEvery: 1) with
        {
            Excludes = new ExcludeRuleSet(["d/"]),
        });

        await controlResuming.ScanAsync(controlEndpoint, CancellationToken.None);

        Assert.NotNull(controlResuming.LastResumeInfo);
        Assert.True(controlResuming.LastResumeInfo!.UsedCheckpoint, "规则不变时必须能续扫。");
        Assert.Equal(0, controlEndpoint.EnumerationCountOf("a/b"));

        // —— 主用例：规则变了 → checkpoint 作废 → 整轮重扫。
        var indexDirectory = NewIndexDirectory();

        var endpoint = BuildResumeTree();
        endpoint.FailEnumerationAtDirectory = 4;

        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1) with
        {
            Excludes = new ExcludeRuleSet(["d/"]),
        });

        var (result, failure, _) = await TryScanAsync(first, endpoint, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(failure);
        Assert.True(File.Exists(CheckpointPath(indexDirectory)), "中断后必须留下 checkpoint。");

        var changedEndpoint = BuildResumeTree();
        var changed = new Scanner(Options(indexDirectory, checkpointEvery: 1) with
        {
            Excludes = new ExcludeRuleSet(["other/"]),
        });

        await changed.ScanAsync(changedEndpoint, CancellationToken.None);

        Assert.Null(changed.LastResumeInfo);
        Assert.True(changedEndpoint.EnumerationCountOf("a/b") >= 1, "checkpoint 作废后必须整轮重扫（目录要重新枚举）。");
    }

    // ---------------------------------------------------------------- 引擎（真跑）

    [Fact]
    public async Task 已同步的目录被排除后_两侧文件都还在且不产生删除()
    {
        WriteFile(_rootA, "build/out.txt", "out");
        WriteFile(_rootA, "keep.txt", "keep");

        // 第一轮：正常同步，B 侧拿到文件，基线建立。
        await RunAsync(ExcludeRuleSet.Empty);

        Assert.True(FileExistsB("build/out.txt"));

        // 第二轮：把整个目录排掉。
        // 扫描层会剪掉这棵子树 —— 基线里仍有它的记录，
        // 判定必须把它判成「排除」而不是「另一侧删了它」。
        var result = await RunAsync(new ExcludeRuleSet(["build/"]));

        Assert.Equal(0, result.Plan.DeleteCount);
        Assert.True(FileExistsA("build/out.txt"), "A 侧的文件被删了 —— 排除绝不能变成删除。");
        Assert.True(FileExistsB("build/out.txt"), "B 侧的文件被删了 —— 排除绝不能变成删除。");
    }

    [Fact]
    public async Task 排除目录之后_非排除的部分照常同步()
    {
        WriteFile(_rootA, "build/out.txt", "out");
        WriteFile(_rootA, "keep.txt", "keep");

        var result = await RunAsync(new ExcludeRuleSet(["build/"]));

        Assert.Equal(1, result.Plan.CopyCount);
        Assert.True(FileExistsB("keep.txt"));
        Assert.False(FileExistsB("build/out.txt"));
    }

    [Fact]
    public async Task 摘掉规则后_目录里的文件按正常判定回来_不重复拷贝也不误删()
    {
        WriteFile(_rootA, "build/out.txt", "out");

        // 第一轮：排掉 → 不同步。
        await RunAsync(new ExcludeRuleSet(["build/"]));

        Assert.False(FileExistsB("build/out.txt"));

        // 第二轮：摘掉规则 → 文件按正常判定同步过去。
        var second = await RunAsync(ExcludeRuleSet.Empty);

        Assert.Equal(1, second.Plan.CopyCount);
        Assert.True(FileExistsB("build/out.txt"));
    }

    [Fact]
    public async Task 排除项仍然被如实报出来_计数不因扫描层剪枝而消失()
    {
        WriteFile(_rootA, "build/out.txt", "out");
        WriteFile(_rootA, "keep.txt", "keep");

        var result = await RunAsync(new ExcludeRuleSet(["build/"]));

        // 排除的是**目录**，所以报出来的是 1 项（目录本身），
        // 而不是它下面的每个文件 —— 扫描层剪枝之后下面那些文件根本没被观察。
        Assert.Equal(1, result.Plan.ExcludedCount);
        Assert.Equal(1, result.Plan.ItemCount);
        Assert.Empty(result.Plan.AttentionPaths);
    }

    /// <summary>
    /// ★ 已同步过的目录被排除后，**清单里只应该看到目录本身一行**，
    /// 而不是基线里那堆深层文件各自一行。
    ///
    /// 背景：扫描层剪枝后子树不再被观察，但基线里还有 <c>build/out.txt</c>、
    /// <c>build/deep/in.txt</c> 的记录。判定器是拿「A/B/Base 路径并集」迭代的，
    /// 这些 Base-only 路径会被逐条判成 Excluded —— 于是用户看到一坨「已排除」。
    ///
    /// 用户要的是「只看目录本身」（原话：「要改成只显示目录本身」）。
    /// </summary>
    [Fact]
    public async Task 已同步的目录被排除后_清单里只报目录本身不报子项()
    {
        WriteFile(_rootA, "build/out.txt", "out");
        WriteFile(_rootA, "build/deep/in.txt", "in");
        WriteFile(_rootA, "keep.txt", "keep");

        // 第一轮：正常同步，基线里就有 build 整棵子树。
        await RunAsync(ExcludeRuleSet.Empty);
        Assert.True(FileExistsB("build/out.txt"));
        Assert.True(FileExistsB("build/deep/in.txt"));

        // 第二轮：整目录排掉。
        var result = await RunAsync(new ExcludeRuleSet(["build/"]));

        // ★ 只报目录本身 —— 不是 1（build）+ 2（out.txt、deep/in.txt）
        //   也不是 3（build、deep、各文件）。深层文件被剪枝后不再单独立计。
        Assert.Equal(1, result.Plan.ExcludedCount);

        // 排除仍然绝不变成删除。
        Assert.Equal(0, result.Plan.DeleteCount);
        Assert.True(FileExistsA("build/out.txt"));
        Assert.True(FileExistsB("build/out.txt"));
    }

    /// <summary>
    /// 子树被剪掉之后，深层文件的排除行不再上报，但**基线不能被改** ——
    /// 不然摘掉规则后文件就回不来了。
    /// </summary>
    [Fact]
    public async Task 只报目录本身之后_摘掉规则文件仍能回来()
    {
        WriteFile(_rootA, "build/out.txt", "out");

        await RunAsync(ExcludeRuleSet.Empty);
        await RunAsync(new ExcludeRuleSet(["build/"]));

        var third = await RunAsync(ExcludeRuleSet.Empty);

        // 两边都在、内容一致 → 不需要任何动作。
        Assert.Equal(0, third.Plan.DeleteCount);
        Assert.Empty(third.Plan.AttentionPaths);
        Assert.True(FileExistsB("build/out.txt"));
    }

    /// <summary>
    /// ★ 只有「整棵子树被排除」的目录才能压下子项。
    ///
    /// 反例（非目录前缀规则 <c>node_modules</c>）：它只匹配根层那一个名字，
    /// 子项**本来就不在排除范围内** —— 如果也被当成「已剪枝祖先」压下，
    /// 就会让子项从预览清单里凭空消失，用户以为没差异了。
    /// 这条钉住「只压 CoversSubtree 为真的目录」。
    /// </summary>
    [Fact]
    public async Task 非目录前缀规则命中的目录_子项照常进清单()
    {
        WriteFile(_rootA, "node_modules/x.js", "x");
        WriteFile(_rootA, "keep.txt", "keep");

        await RunAsync(ExcludeRuleSet.Empty);

        var result = await RunAsync(new ExcludeRuleSet(["node_modules"]));

        // node_modules 目录本身 1 项；x.js **不是**被排除的（规则只匹配那一个路径），
        // 两侧一致 → 普通条目，不算排除项。
        Assert.Equal(1, result.Plan.ExcludedCount);

        // 两侧都在、内容没变 → 不该产生任何删除或冲突。
        Assert.Equal(0, result.Plan.DeleteCount);
        Assert.Empty(result.Plan.AttentionPaths);
        Assert.True(FileExistsA("node_modules/x.js"));
        Assert.True(FileExistsB("node_modules/x.js"));
    }

    // ---------------------------------------------------------------- 夹具

    private WindowsFileSystemEndpoint Endpoint(string root) =>
        WindowsFileSystemEndpoint.CreateProbed(root, resolveFileIds: false, stateRootPath: _state);

    private string NewIndexDirectory()
    {
        var directory = Path.Combine(_state, "index-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static ScanOptions Options(string indexDirectory, int checkpointEvery = 64) => new()
    {
        IndexDirectory = indexDirectory,
        SpillDirectory = Path.Combine(indexDirectory, "spill"),
        CheckpointEveryDirectories = checkpointEvery,
    };

    private static string CheckpointPath(string indexDirectory) =>
        Path.Combine(indexDirectory, "scan.ckpt");

    /// <summary>
    /// 三层固定树：
    /// <code>
    /// keep.txt
    /// skip.txt
    /// build/out.txt
    /// build/deep/in.txt
    /// </code>
    /// </summary>
    private static FakeEndpoint BuildTree()
    {
        var endpoint = new FakeEndpoint();
        var stamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        endpoint.AddFile("keep.txt", [1, 1, 1], stamp);
        endpoint.AddFile("skip.txt", [2, 2], stamp);
        endpoint.AddFile("build/out.txt", [3], stamp);
        endpoint.AddFile("build/deep/in.txt", [4, 4], stamp);

        endpoint.AddDirectory("build");
        endpoint.AddDirectory("build/deep");

        return endpoint;
    }

    /// <summary>
    /// 续扫用例的树（前序枚举序：根 → a → a/b → e；<c>d</c> 被排除，根本不会被枚举）：
    /// <code>
    /// a/a1.txt
    /// a/b/b1.txt
    /// e/e1.txt
    /// d/d1.txt   （被 "d/" 排除）
    /// </code>
    /// </summary>
    private static FakeEndpoint BuildResumeTree()
    {
        var endpoint = new FakeEndpoint();
        var stamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        endpoint.AddFile("a/a1.txt", [1, 1, 1], stamp);
        endpoint.AddFile("a/b/b1.txt", [2, 2], stamp);
        endpoint.AddFile("e/e1.txt", [3], stamp);
        endpoint.AddFile("d/d1.txt", [4], stamp);

        endpoint.AddDirectory("a");
        endpoint.AddDirectory("a/b");
        endpoint.AddDirectory("e");
        endpoint.AddDirectory("d");

        return endpoint;
    }

    /// <summary>计数端点：记录被读过（算摘要）的文件。</summary>
    private sealed class CountingEndpoint(IFileSystemEndpoint inner) : DelegatingEndpoint(inner)
    {
        private readonly List<string> _reads = [];

        public override ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct)
        {
            lock (_reads)
            {
                _reads.Add(path.Value);
            }

            return base.OpenReadAsync(path, ct);
        }

        public int ReadCountOf(string relativePath)
        {
            lock (_reads)
            {
                return _reads.Count(read => string.Equals(read, relativePath, StringComparison.Ordinal));
            }
        }
    }

    private static async Task<List<ScanEntry>> ScanAsync(IFileSystemEndpoint endpoint, ScanOptions options)
    {
        var scanner = new Scanner(options);
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        var entries = new List<ScanEntry>();

        using var reader = ScanIndexReader.Open(result.IndexPath!, requireOrdered: true);
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        Assert.True(reader.IsVerified, "索引没有通过写后回读校验。");

        return entries;
    }

    private static async Task<(ScanResult? Result, Exception? Failure, bool Canceled)> TryScanAsync(
        Scanner scanner,
        IFileSystemEndpoint endpoint,
        CancellationToken ct)
    {
        try
        {
            return (await scanner.ScanAsync(endpoint, ct), null, false);
        }
        catch (OperationCanceledException)
        {
            return (null, null, true);
        }
        catch (Exception ex)
        {
            return (null, ex, false);
        }
    }

    /// <summary>跑一轮同步（带排除规则）。</summary>
    private async Task<SyncRunResult> RunAsync(ExcludeRuleSet excludes)
    {
        var task = new SyncTask
        {
            TaskId = "task-exclude-scan",
            Name = "exclude-scan",
            EndpointA = Endpoint(_rootA),
            EndpointB = Endpoint(_rootB),
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            Excludes = excludes,
        };

        return await new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new System.Text.UTF8Encoding(false));
        File.SetLastWriteTimeUtc(absolute, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }

    private bool FileExistsA(string relative) =>
        File.Exists(Path.Combine(_rootA, relative.Replace('/', Path.DirectorySeparatorChar)));

    private bool FileExistsB(string relative) =>
        File.Exists(Path.Combine(_rootB, relative.Replace('/', Path.DirectorySeparatorChar)));
}
