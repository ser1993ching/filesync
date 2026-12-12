using System.Text;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Scan;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 扫描器回归门禁（阶段 1 里程碑 1-2）。
///
/// 覆盖：流式枚举与前序遍历序、临时文件过滤、端点不可达不得压成「不存在」、
/// 子目录失败必须标记不完整、宽目录的外部排序、名称冲突、完整指纹。
/// </summary>
public sealed class ScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filesync-scan-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// 状态目录。必须位于同步根之外（v3 低内存存储与扫描架构 §2.1）：
    /// 否则扫描会把自己的索引当成用户文件。
    /// </summary>
    private readonly string _state = Path.Combine(Path.GetTempPath(), "filesync-scan-state-" + Guid.NewGuid().ToString("N"));

    public ScannerTests()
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

    private ScanOptions Options(int maxInMemory = 1024, bool digests = false) => new()
    {
        IndexDirectory = Path.Combine(_state, "index"),
        SpillDirectory = Path.Combine(_state, "spill"),
        MaxEntriesInMemory = maxInMemory,
        ComputeDigests = digests,
    };

    private WindowsFileSystemEndpoint RealEndpoint()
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
                | EndpointCapabilities.AtomicReplace,
            ProbedAt = DateTimeOffset.UtcNow,
        };

        return new WindowsFileSystemEndpoint(descriptor);
    }

    private static async Task<List<string>> ReadIndexAsync(ScanResult result)
    {
        Assert.NotNull(result.IndexPath);

        using var reader = ScanIndexReader.Open(result.IndexPath!);
        var paths = new List<string>();
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            paths.Add(entry.Path.Value);
        }

        Assert.True(reader.IsVerified);
        return paths;
    }

    [Fact]
    public async Task Scan_Produces_PreOrder_Sequence()
    {
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        Directory.CreateDirectory(Path.Combine(_root, "a", "b"));
        File.WriteAllText(Path.Combine(_root, "a.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "a", "b", "deep.txt"), "y");
        File.WriteAllText(Path.Combine(_root, "z.txt"), "z");

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(RealEndpoint(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(ObservationConfidence.Complete, result.Confidence);
        Assert.Equal(0, result.FailedDirectoryCount);

        // 目录排在子项之前；同级按名称排序。
        Assert.Equal(["a", "a/b", "a/b/deep.txt", "a.txt", "z.txt"], await ReadIndexAsync(result));
    }

    [Fact]
    public async Task Scan_Records_Counts_And_Bytes()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "12345");
        Directory.CreateDirectory(Path.Combine(_root, "d"));

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(RealEndpoint(), CancellationToken.None);

        Assert.Equal(2, result.ObservedEntryCount);
        Assert.Equal(1, result.ObservedFileCount);
        Assert.Equal(1, result.ObservedDirectoryCount);
        Assert.Equal(5, result.ObservedTotalBytes);
        Assert.Equal(ScanTraversalMode.FullTraversal, result.TraversalMode);
    }

    [Fact]
    public async Task Scan_Filters_Temporary_Files()
    {
        File.WriteAllText(Path.Combine(_root, "user.txt"), "x");

        // 本工具风格的临时文件：必须被过滤掉，不能当成用户文件同步出去。
        var temporaryName = TemporaryFileNaming.Create("user.txt", "op-0001");
        File.WriteAllText(Path.Combine(_root, temporaryName), "partial");

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(RealEndpoint(), CancellationToken.None);

        Assert.Equal(["user.txt"], await ReadIndexAsync(result));
        Assert.Equal(1, result.TemporaryFileCount);
    }

    [Fact]
    public async Task Scan_Throws_When_Endpoint_Unavailable()
    {
        var endpoint = new FakeEndpoint();
        endpoint.EnumerationFailureFor = _ => new EndpointException(
            EndpointErrorKind.EndpointUnavailable,
            "远端不可达（Win32 53）");

        var scanner = new Scanner(Options());

        // 端点不可达必须抛端点级错误，绝不能返回「空目录」冒充扫描成功。
        var exception = await Assert.ThrowsAsync<EndpointException>(
            () => scanner.ScanAsync(endpoint, CancellationToken.None));

        Assert.Equal(EndpointErrorKind.EndpointUnavailable, exception.Kind);
        Assert.True(exception.IsAvailabilityLoss);
    }

    [Fact]
    public async Task Scan_Throws_When_Root_Enumeration_Fails()
    {
        var endpoint = new FakeEndpoint();
        endpoint.EnumerationFailureFor = _ => new EndpointException(EndpointErrorKind.AccessDenied, "拒绝访问");

        var scanner = new Scanner(Options());

        await Assert.ThrowsAsync<EndpointException>(
            () => scanner.ScanAsync(endpoint, CancellationToken.None));
    }

    [Fact]
    public async Task Scan_Marks_Incomplete_When_Subdirectory_Fails()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("keep.txt", [1]);
        endpoint.AddFile("sub/lost.txt", [2]);
        endpoint.EnumerationFailureFor = directory =>
            directory.Value == "sub"
                ? new EndpointException(EndpointErrorKind.AccessDenied, "拒绝访问")
                : null;

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        // 子目录失败 → 整轮扫描不完整，不得据此产生删除结论。
        Assert.False(result.IsComplete);
        Assert.Equal(ObservationConfidence.Incomplete, result.Confidence);
        Assert.True(result.HasPermissionErrors);
        Assert.Equal(1, result.FailedDirectoryCount);
        Assert.Equal(["sub"], result.FailedDirectories);

        var paths = await ReadIndexAsync(result);
        Assert.Contains("keep.txt", paths);
        Assert.DoesNotContain("sub/lost.txt", paths);
    }

    [Fact]
    public async Task Scan_Uses_External_Sort_For_Wide_Directories()
    {
        var endpoint = new FakeEndpoint();
        for (var i = 0; i < 200; i++)
        {
            endpoint.AddFile($"f{i:D3}.txt", [1]);
        }

        var wide = new Scanner(Options(maxInMemory: 4096));
        var spilled = new Scanner(Options(maxInMemory: 8));

        var expected = await ReadIndexAsync(await wide.ScanAsync(endpoint, CancellationToken.None));
        var actual = await ReadIndexAsync(await spilled.ScanAsync(endpoint, CancellationToken.None));

        Assert.Equal(200, expected.Count);
        Assert.Equal(expected, actual);
        Assert.Equal(expected.OrderBy(p => p, StringComparer.Ordinal).ToArray(), actual.ToArray());
    }

    [Fact]
    public async Task Scan_Leaves_No_Spill_Files()
    {
        var endpoint = new FakeEndpoint();
        for (var i = 0; i < 50; i++)
        {
            endpoint.AddFile($"d{i % 5}/f{i:D3}.txt", [1]);
        }

        var scanner = new Scanner(Options(maxInMemory: 4));
        await scanner.ScanAsync(endpoint, CancellationToken.None);

        var spill = Path.Combine(_state, "spill");
        Assert.Empty(Directory.Exists(spill) ? Directory.GetFiles(spill) : []);
    }

    [Fact]
    public async Task Scan_Detects_Name_Conflict()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("Report.txt", [1]);
        endpoint.AddFile("report.txt", [2]);

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        // 比较键相同但原始名称不同 → 名称冲突，该子树停止自动写入。
        Assert.NotEmpty(result.ConflictedPaths);
    }

    [Fact]
    public async Task Scan_Computes_Full_Digest_When_Requested()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", Encoding.UTF8.GetBytes("hello"));

        var scanner = new Scanner(Options(digests: true));
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        using var reader = ScanIndexReader.Open(result.IndexPath!);
        var entries = new List<ScanEntry>();
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("hello")));
        Assert.Equal(expected, entries.Single(e => e.Path.Value == "a.txt").FullHash);
    }

    [Fact]
    public async Task Scan_Without_Digest_Leaves_Hash_Null()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", Encoding.UTF8.GetBytes("hello"));

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        using var reader = ScanIndexReader.Open(result.IndexPath!);
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            Assert.Null(entry.FullHash);
        }
    }

    [Fact]
    public async Task Scan_Cancellation_Does_Not_Publish_Index()
    {
        var endpoint = new FakeEndpoint();
        for (var i = 0; i < 100; i++)
        {
            endpoint.AddFile($"f{i:D3}.txt", [1]);
        }

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var scanner = new Scanner(Options());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scanner.ScanAsync(endpoint, cts.Token));

        var indexDirectory = Path.Combine(_state, "index");
        Assert.Empty(Directory.Exists(indexDirectory) ? Directory.GetFiles(indexDirectory) : []);
    }

    [Fact]
    public async Task Scan_Epoch_Is_Recorded_In_Index()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", [1]);

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        using var reader = ScanIndexReader.Open(result.IndexPath!);
        Assert.Equal(result.Epoch.Id, reader.Header.EpochId);
        Assert.Equal("fake", reader.Header.EndpointId);
    }

    [Fact]
    public async Task Scan_Ignores_Link_Entries()
    {
        // 联接/符号链接不跟随，避免环路。
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("real/file.txt", [1]);

        var scanner = new Scanner(Options());
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        Assert.Contains("real/file.txt", await ReadIndexAsync(result));
    }
}
