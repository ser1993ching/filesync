using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Engine.Scan;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 枚举等价性测试（WORKLOG §151.3 / §152 的 Opt C 前置纪律）。
///
/// 背景：上一会话把枚举改成 <c>FileSystemEnumerable</c>/<c>FindData</c> 时带出 100 个测试红，
/// 根因是「枚举后文件消失不再复核 → 死文件进索引 → 执行器前置校验失败」。
/// §152 定了纪律：**要再动枚举，先把这些语义钉成测试**。
///
/// 三个必钉语义：
/// 1. <b>逐项一致</b>：端点枚举出的条目与文件系统真实内容一一对应（不多、不少、路径正确）；
/// 2. <b>消失文件必须跳过</b>：文件在「枚举到名字」与「取属性」之间消失属于正常竞态，
///    必须跳过（<see cref="WindowsFileSystemEndpoint"/> 返回 null 不产出条目），
///    绝不能把已消失的文件写进扫描索引；
/// 3. <b>身份保护不削弱</b>：<c>GetMetadataAsync</c> 的契约没变（仍返回身份，供
///    <c>CommitProtocol</c>/<c>Executor</c> 判断「目标被外部改动就拒绝覆盖」），
///    「不取身份」只存在于显式的 <c>GetMetadataWithoutIdentityAsync</c>。
/// </summary>
public sealed class EnumerationEquivalenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filesync-enum-" + Guid.NewGuid().ToString("N"));
    private readonly string _state = Path.Combine(Path.GetTempPath(), "filesync-enum-state-" + Guid.NewGuid().ToString("N"));

    public EnumerationEquivalenceTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_state);
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _root, _state })
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        GC.SuppressFinalize(this);
    }

    private WindowsFileSystemEndpoint RealEndpoint(bool resolveFileIds = false)
    {
        var descriptor = new EndpointDescriptor
        {
            EndpointId = "test-local",
            Kind = EndpointKind.LocalNtfs,
            OriginalRootPath = _root,
            CanonicalRootPath = _root,
            FileSystemType = "NTFS",
            RootIdentity = "0xTEST",
            Comparison = PathComparisonRules.WindowsNtfs,
            Timestamps = new TimestampSemantics(TimestampPrecision.Millisecond, true, false),
            Capabilities = EndpointCapabilities.AtomicCreate
                | EndpointCapabilities.SameDirectoryRename
                | EndpointCapabilities.AtomicReplace
                | (resolveFileIds ? EndpointCapabilities.StableFileId : 0),
            FileIdentity = resolveFileIds ? new FileIdentitySemantics(true, "local-test", false) : new FileIdentitySemantics(false, "Unknown", false),
            ProbedAt = DateTimeOffset.UtcNow,
        };

        return new WindowsFileSystemEndpoint(descriptor, resolveFileIds);
    }

    private ScanOptions Options(int maxInMemory = 1024) => new()
    {
        IndexDirectory = Path.Combine(_state, "index"),
        SpillDirectory = Path.Combine(_state, "spill"),
        MaxEntriesInMemory = maxInMemory,
        ComputeDigests = false,
    };

    /// <summary>递归枚举整棵树（端点的枚举是逐目录的，扫描器自己递归；测试同样手动递归）。</summary>
    private static async Task<List<DirectoryEntry>> EnumerateTreeAsync(
        IFileSystemEndpoint endpoint,
        CancellationToken ct)
    {
        var entries = new List<DirectoryEntry>();
        var pending = new Stack<RelativePath>();
        pending.Push(RelativePath.Root);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            await foreach (var entry in endpoint.EnumerateAsync(directory, ct))
            {
                entries.Add(entry);
                if (entry.Kind == EntryKind.Directory)
                {
                    pending.Push(entry.Path);
                }
            }
        }

        return entries;
    }

    /// <summary>文件系统真实内容（地面真值）：相对路径（正斜杠）→ 是否目录。</summary>
    private static Dictionary<string, bool> GroundTruth(string root)
    {
        var truth = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions { RecurseSubdirectories = true }))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            truth[relative] = Directory.Exists(path);
        }

        return truth;
    }

    [Fact]
    public async Task Enumerate_逐项一致_整棵树与文件系统真实内容一一对应()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "docs", "nested"));
        Directory.CreateDirectory(Path.Combine(_root, "empty dir"));
        File.WriteAllText(Path.Combine(_root, "root.txt"), "root");
        File.WriteAllText(Path.Combine(_root, "带 空格 和 中文.txt"), "内容");
        File.WriteAllText(Path.Combine(_root, "docs", "a.md"), new string('a', 100));
        File.WriteAllText(Path.Combine(_root, "docs", "nested", "deep.bin"), new string('b', 4096));
        File.WriteAllText(Path.Combine(_root, "empty dir", "in-empty.txt"), "x");

        var entries = await EnumerateTreeAsync(RealEndpoint(), CancellationToken.None);

        var actual = entries.ToDictionary(e => e.Path.Value, e => e.Kind, StringComparer.OrdinalIgnoreCase);
        var truth = GroundTruth(_root);

        Assert.Equal(truth.Count, actual.Count);
        foreach (var (path, isDirectory) in truth)
        {
            Assert.True(actual.ContainsKey(path), $"枚举缺少条目: {path}");
            Assert.Equal(isDirectory ? EntryKind.Directory : EntryKind.File, actual[path]);
        }

        // 文件长度逐项对上（目录长度没有语义，不比）。
        foreach (var entry in entries.Where(e => e.Kind == EntryKind.File))
        {
            var expected = new FileInfo(Path.Combine(_root, entry.Path.Value.Replace('/', '\\'))).Length;
            Assert.Equal(expected, entry.Length);
        }
    }

    [Fact]
    public async Task Enumerate_消失文件必须跳过_不产出幽灵条目()
    {
        for (var i = 0; i < 40; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"f{i:00}.txt"), i.ToString());
        }

        var enumerator = RealEndpoint().EnumerateAsync(RelativePath.Root, CancellationToken.None).GetAsyncEnumerator();
        var yielded = new List<string>();

        Assert.True(await enumerator.MoveNextAsync());
        var survivor = enumerator.Current.Path.Value;
        yielded.Add(survivor);

        // 消费第一项之后、继续取下一项之前，把其余文件全部删掉。
        foreach (var file in Directory.GetFiles(_root))
        {
            if (!string.Equals(Path.GetFileName(file), Path.GetFileName(survivor), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
            }
        }

        while (await enumerator.MoveNextAsync())
        {
            yielded.Add(enumerator.Current.Path.Value);
        }

        await enumerator.DisposeAsync();

        // 已消失的文件既不能抛异常，也不能出现在产出里。
        Assert.Equal([survivor], yielded);
    }

    [Fact]
    public async Task Enumerate_消失目录必须跳过_不产出幽灵条目()
    {
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(_root, "doomed"));
        File.WriteAllText(Path.Combine(_root, "doomed", "inner.txt"), "inner");

        var enumerator = RealEndpoint().EnumerateAsync(RelativePath.Root, CancellationToken.None).GetAsyncEnumerator();
        var yielded = new List<string>();

        Assert.True(await enumerator.MoveNextAsync());
        yielded.Add(enumerator.Current.Path.Value);

        Directory.Delete(Path.Combine(_root, "doomed"), recursive: true);

        while (await enumerator.MoveNextAsync())
        {
            yielded.Add(enumerator.Current.Path.Value);
        }

        await enumerator.DisposeAsync();

        Assert.Equal(["keep.txt"], yielded);
    }

    [Fact]
    public async Task Scan_消失文件不进扫描索引_且扫描仍完整()
    {
        for (var i = 0; i < 40; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"f{i:00}.txt"), i.ToString());
        }

        // 测试侧装饰器（生产代码零钩子）：消费第一项后删掉其余文件，
        // 复现「枚举到名字之后、写入索引之前文件消失」的竞态。
        string? survivor = null;
        var endpoint = new VanishingAfterFirstEndpoint(RealEndpoint(), first =>
        {
            survivor = first.Path.Value;
            foreach (var file in Directory.GetFiles(_root))
            {
                if (!string.Equals(Path.GetFileName(file), Path.GetFileName(first.Path.Value), StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                }
            }
        });

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(0, result.FailedDirectoryCount);

        var paths = new List<string>();
        Assert.NotNull(result.IndexPath);
        using (var reader = ScanIndexReader.Open(result.IndexPath!))
        {
            await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
            {
                paths.Add(entry.Path.Value);
            }

            Assert.True(reader.IsVerified);
        }

        // 索引里只有存活的那一个文件：已消失的文件绝不能写进索引，
        // 否则计划预期与目标端实际不符，执行器前置校验整轮拒绝（上一会话 100 个测试红的根因）。
        Assert.NotNull(survivor);
        Assert.Equal([survivor!], paths);
    }

    [Fact]
    public async Task Enumerate_身份保护不削弱_文件取身份_目录不取()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "sub", "b.txt"), "b");

        var endpoint = RealEndpoint(resolveFileIds: true);
        var entries = await EnumerateTreeAsync(endpoint, CancellationToken.None);

        Assert.Equal(3, entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Kind == EntryKind.File)
            {
                Assert.NotNull(entry.FileId);
            }
            else
            {
                Assert.Null(entry.FileId);
            }
        }

        // 枚举时取到的身份与元数据查询取到的身份一致（同一套取法）。
        var metadata = await endpoint.GetMetadataAsync(RelativePath.Parse("a.txt"), CancellationToken.None);
        Assert.NotNull(metadata);
        Assert.NotNull(metadata.FileId);
        var enumerated = entries.Single(e => e.Path.Value == "a.txt");
        Assert.Equal(metadata.FileId, enumerated.FileId);
    }

    [Fact]
    public async Task GetMetadata_默认契约仍取身份_不带身份变体不取()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "hello");
        var endpoint = RealEndpoint(resolveFileIds: true);

        var withIdentity = await endpoint.GetMetadataAsync(RelativePath.Parse("a.txt"), CancellationToken.None);
        var withoutIdentity = await endpoint.GetMetadataWithoutIdentityAsync(RelativePath.Parse("a.txt"), CancellationToken.None);

        Assert.NotNull(withIdentity);
        Assert.NotNull(withoutIdentity);

        // 契约：GetMetadataAsync 仍返回身份 —— CommitProtocol 与 Executor 的
        // 「目标被外部改动就拒绝覆盖」靠它；不取身份只存在于显式变体。
        Assert.NotNull(withIdentity.FileId);
        Assert.Null(withoutIdentity.FileId);

        // 两个变体除身份外口径一致。
        Assert.Equal(withIdentity.Length, withoutIdentity.Length);
        Assert.Equal(withIdentity.LastWriteTimeUtc, withoutIdentity.LastWriteTimeUtc);
        Assert.Equal(withIdentity.Kind, withoutIdentity.Kind);
    }

    /// <summary>
    /// 测试用装饰器：第一次产出条目后执行一次回调（用于在枚举中途删文件），其余全量委托。
    /// </summary>
    private sealed class VanishingAfterFirstEndpoint(WindowsFileSystemEndpoint inner, Action<DirectoryEntry> afterFirst)
        : DelegatingEndpoint(inner)
    {
        public override async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var first = true;
            await foreach (var entry in Inner.EnumerateAsync(directory, ct))
            {
                if (first)
                {
                    first = false;
                    afterFirst(entry);
                }

                yield return entry;
            }
        }
    }
}
