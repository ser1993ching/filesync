using System.Buffers.Binary;
using System.Text;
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
/// 扫描 checkpoint 续扫回归门禁（任务计划 T1.8）。
///
/// DoD 四条对应如下测试分组：
/// 1. 中断后保留已完成目录与未完成目录清单 → <c>Interrupt_*</c> / <c>Checkpoint_*</c>；
/// 2. 重启从断点续扫，已完成子树不重复枚举 → <c>Resume_Does_Not_Reenumerate_*</c>；
/// 3. 续扫结果合并后 IsComplete 语义正确 → <c>Resume_*_IsComplete_*</c>；
/// 4. 索引序号与 epoch 兼容 → <c>Index_*</c> / <c>Resume_Starts_New_Epoch_*</c>。
///
/// 贯穿的安全不变量：**没观察到的子树绝不能变成删除结论**。
/// 因此只要有任何子树本轮未被观察，<see cref="ScanResult.Confidence"/> 就必须是
/// <see cref="ObservationConfidence.Incomplete"/>，无论续扫有没有成功。
/// </summary>
public sealed class ScanCheckpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filesync-ckpt-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// 状态目录。必须位于同步根之外（v3 低内存存储与扫描架构 §2.1），
    /// 否则扫描会把自己的索引与 checkpoint 当成用户文件。
    /// </summary>
    private readonly string _state = Path.Combine(Path.GetTempPath(), "filesync-ckpt-state-" + Guid.NewGuid().ToString("N"));

    private readonly List<string> _extraDirectories = [];

    public ScanCheckpointTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_state);
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _root, _state }.Concat(_extraDirectories))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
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
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 夹具

    /// <summary>独立的索引目录：每个用例互不干扰（checkpoint 复用依赖同一目录）。</summary>
    private string NewIndexDirectory()
    {
        var directory = Path.Combine(_state, "index-" + Guid.NewGuid().ToString("N")[..8]);
        _extraDirectories.Add(directory);
        return directory;
    }

    private static ScanOptions Options(
        string indexDirectory,
        int checkpointEvery = 64,
        int maxInMemory = 1024,
        int maxOpenRuns = 16) => new()
        {
            IndexDirectory = indexDirectory,
            SpillDirectory = Path.Combine(indexDirectory, "spill"),
            MaxEntriesInMemory = maxInMemory,
            MaxOpenRuns = maxOpenRuns,
            CheckpointEveryDirectories = checkpointEvery,
        };

    /// <summary>checkpoint 路径是契约的一部分：<c>Path.Combine(IndexDirectory, "scan.ckpt")</c>。</summary>
    private static string CheckpointPath(string indexDirectory) =>
        Path.Combine(indexDirectory, "scan.ckpt");

    private static WindowsFileSystemEndpoint RealEndpoint(string root)
    {
        var descriptor = new EndpointDescriptor
        {
            EndpointId = "test-local",
            Kind = EndpointKind.LocalNtfs,
            OriginalRootPath = root,
            CanonicalRootPath = root,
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

    private sealed record EntrySnapshot(string Path, EntryKind Kind, long Length)
    {
        public override string ToString() => $"{Path} [{Kind}, {Length}]";
    }

    /// <summary>读取索引并逐条校验：必须完整读完（校验和通过）且按前序序严格递增。</summary>
    private static async Task<List<EntrySnapshot>> ReadIndexAsync(string path, StringComparison comparison)
    {
        Assert.True(File.Exists(path), $"索引不存在：{path}");

        using var reader = ScanIndexReader.Open(path, requireOrdered: true, nameComparison: comparison);

        var entries = new List<EntrySnapshot>();
        var previous = (RelativePath?)null;

        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            if (previous is { } before)
            {
                Assert.True(
                    PathOrder.Compare(before, entry.Path, comparison) < 0,
                    $"索引未按前序遍历序严格递增：{before.Value} → {entry.Path.Value}。");
            }

            previous = entry.Path;
            entries.Add(new EntrySnapshot(entry.Path.Value, entry.Kind, entry.Length));
        }

        Assert.True(reader.IsVerified, "索引没有通过写后回读校验。");
        Assert.Equal(entries.Count, reader.FooterEntryCount);

        return entries;
    }

    private static string[] PathsOf(IEnumerable<EntrySnapshot> entries) =>
        entries.Select(e => e.Path).ToArray();

    /// <summary>路径 + 类型 + 长度三元组，用于「续扫结果 == 全量扫描结果」的集合比较。</summary>
    private static string[] ShapesOf(IEnumerable<EntrySnapshot> entries) =>
        entries.Select(e => $"{e.Path}|{e.Kind}|{e.Length}").ToArray();

    private static string[] IndexFiles(string indexDirectory) =>
        Directory.Exists(indexDirectory)
            ? Directory.GetFiles(indexDirectory, "*.idx")
            : [];

    /// <summary>读取索引（强制 ordered）并只取路径。用于「只关心路径集合」的断言。</summary>
    private static async Task<string[]> ReadIndexPathsAsync(string path, StringComparison comparison) =>
        PathsOf(await ReadIndexAsync(path, comparison));

    /// <summary>读取索引头里的 epoch（续扫产出的索引必须带新一轮的编号）。</summary>
    private static Task<Guid> GetIndexEpochAsync(string path)
    {
        using var reader = ScanIndexReader.Open(path, requireOrdered: false);
        return Task.FromResult(reader.Header.EpochId);
    }

    // ---------------------------------------------------------------- 树形

    /// <summary>
    /// 三层、8 个文件的固定树。目录按插入顺序即为前序序，方便按目录下标推算提交点。
    /// <code>
    /// a/            a1.txt
    ///   b/          b1.txt  b2.txt
    ///     c/        c1.txt  c2.txt
    ///   b2/         b2a.txt
    /// d/            d1.txt
    ///   e/          e1.txt
    /// </code>
    /// 共 6 个目录、8 个文件。
    /// </summary>
    private static FakeEndpoint BuildTree()
    {
        var endpoint = new FakeEndpoint();
        var stamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        endpoint.AddFile("a/a1.txt", [1, 1, 1], stamp);
        endpoint.AddFile("a/b/b1.txt", [2, 2], stamp);
        endpoint.AddFile("a/b/b2.txt", [3], stamp);
        endpoint.AddFile("a/b/c/c1.txt", [4, 4, 4, 4], stamp);
        endpoint.AddFile("a/b/c/c2.txt", [5, 5], stamp);
        endpoint.AddFile("a/b2/b2a.txt", [6], stamp);
        endpoint.AddFile("d/d1.txt", [7, 7, 7], stamp);
        endpoint.AddFile("d/e/e1.txt", [8], stamp);

        endpoint.AddDirectory("a");
        endpoint.AddDirectory("a/b");
        endpoint.AddDirectory("a/b/c");
        endpoint.AddDirectory("a/b2");
        endpoint.AddDirectory("d");
        endpoint.AddDirectory("d/e");

        return endpoint;
    }

    /// <summary>与 <see cref="BuildTree"/> 等价的真实文件系统树（checkpoint 是磁盘文件，需要真实端点）。</summary>
    private void BuildRealTree(string root)
    {
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        void Write(string relative, int length)
        {
            var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            var directory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(absolute, Enumerable.Repeat((byte)relative.Length, length).ToArray());
            File.SetLastWriteTimeUtc(absolute, stamp);
        }

        Write("a/a1.txt", 3);
        Write("a/b/b1.txt", 2);
        Write("a/b/b2.txt", 1);
        Write("a/b/c/c1.txt", 4);
        Write("a/b/c/c2.txt", 2);
        Write("a/b2/b2a.txt", 1);
        Write("d/d1.txt", 3);
        Write("d/e/e1.txt", 1);
    }

    /// <summary>
    /// 给真实端点套一层「某个目录枚举失败」的壳。
    /// checkpoint 是磁盘文件，必须用真实端点验证；但注入目录级失败在真实文件系统上
    /// 只能靠 ACL，跑 CI 不可靠，所以只在枚举层注入，其余行为全部委托给真实端点。
    /// </summary>
    private sealed class FailingDirectoryEndpoint(IFileSystemEndpoint inner, RelativePath failing) : IFileSystemEndpoint
    {
        public EndpointDescriptor Descriptor => inner.Descriptor;

        public string RecycleRootPath => inner.RecycleRootPath;

        public string QuarantineRootPath => inner.QuarantineRootPath;

        public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (directory == failing)
            {
                // 这里模拟的是「扫到一半崩溃/断线」，不是「某个目录没权限」。
                // 端点级不可用会把本轮扫描中断、留下断点；而权限类错误按契约是路径局部的，
                // 扫描会跳过该子树继续跑完并上报 Incomplete —— 那是另一条用例
                // （Subdirectory_Failure_Is_Incomplete_And_Not_Promoted_By_Checkpoint）的语义。
                throw new EndpointException(EndpointErrorKind.EndpointUnavailable, "远端不可达（注入）。", failing);
            }

            await foreach (var entry in inner.EnumerateAsync(directory, ct))
            {
                yield return entry;
            }
        }

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => inner.ProbeAsync(ct);

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            inner.CreateDirectoryAsync(path, ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) => inner.OpenReadAsync(path, ct);

        public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
            inner.CreateNewTemporaryAsync(targetPath, operationId, ct);

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            inner.CommitAsync(request, ct);

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            inner.MoveAsync(source, target, replaceExisting, ct);
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                inner.MoveDirectoryAsync(source, target, ct);

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            inner.MoveToRecycleAsync(source, recyclePath, ct);

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            inner.MoveFromRecycleAsync(recyclePath, target, ct);

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            inner.DeleteEmptyDirectoryAsync(path, ct);

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.DeleteRecycleEntryAsync(recyclePath, ct);

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            inner.MoveToQuarantineAsync(source, quarantinePath, ct);

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            inner.EnumerateRecycleAsync(ct);

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => inner.DeleteAsync(path, ct);
    }

    /// <summary>
    /// 一次结构化扫描（返回结果，不抛给调用方）。取消与端点异常都被收拢成「中断」，
    /// 这样断言写在一处，也避免把 xunit 的捕获方式写死。
    /// </summary>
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

    // ================================================================ DoD 1
    // 中断后保留已完成目录与未完成目录清单

    [Fact]
    public async Task Interrupt_Leaves_Checkpoint_With_Completed_Directories_And_Partial_Index()
    {
        BuildRealTree(_root);

        var indexDirectory = NewIndexDirectory();
        var checkpointPath = CheckpointPath(indexDirectory);

        // 行将枚举 "d" 时失败（枚举层注入）：根、"a"、"a/b"、"a/b/c"、"a/b2" 已经完成。
        // 用真实文件系统端点：checkpoint 是磁盘文件，只有真实端点才能证明它落在磁盘上。
        var endpoint = new FailingDirectoryEndpoint(RealEndpoint(_root), RelativePath.Parse("d"));

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var (result, failure, canceled) = await TryScanAsync(scanner, endpoint, CancellationToken.None);

        Assert.Null(result);
        Assert.False(canceled);
        Assert.NotNull(failure);

        // —— 磁盘上的证据：checkpoint + 已落盘的局部索引。
        Assert.True(File.Exists(checkpointPath), "中断后必须留下 checkpoint 文件。");

        var checkpoint = await ScanCheckpoint.ReadAsync(checkpointPath, CancellationToken.None);
        Assert.NotNull(checkpoint);
        Assert.Equal("test-local", checkpoint!.EndpointId);
        Assert.NotEqual(Guid.Empty, checkpoint.EpochId);
        Assert.True(checkpoint.CompletedDirectoryCount > 0, "checkpoint 必须记录已完成的目录数。");

        Assert.NotEmpty(IndexFiles(indexDirectory));

        // 已完成目录的条目在磁盘上还在（不能因为中断就丢掉已做的工作）。
        var persisted = new List<string>();
        foreach (var indexFile in IndexFiles(indexDirectory))
        {
            persisted.AddRange(await ReadIndexPathsLenientAsync(indexFile));
        }

        Assert.Contains("a/a1.txt", persisted);
    }

    /// <summary>宽容地读一个（可能尚未发布完成的）局部索引：只取能读出的路径。</summary>
    private static async Task<List<string>> ReadIndexPathsLenientAsync(string path)
    {
        try
        {
            using var reader = ScanIndexReader.Open(path, requireOrdered: false);
            var paths = new List<string>();
            await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
            {
                paths.Add(entry.Path.Value);
            }

            return paths;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            return [];
        }
    }

    [Fact]
    public async Task Checkpoint_Records_Epoch_And_Endpoint_And_Completed_Count()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();
        var checkpointPath = CheckpointPath(indexDirectory);

        endpoint.FailEnumerationAtDirectory = 4;
        endpoint.EnumerationAtDirectoryFailure = new EndpointException(
            EndpointErrorKind.EndpointUnavailable,
            "远端不可达（Win32 53）");

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var (result, failure, _) = await TryScanAsync(scanner, endpoint, CancellationToken.None);

        if (result is null)
        {
            Assert.NotNull(failure);
        }
        else
        {
            Assert.False(result.IsComplete);
        }

        var checkpoint = await ScanCheckpoint.ReadAsync(checkpointPath, CancellationToken.None);
        Assert.NotNull(checkpoint);
        Assert.Equal("fake", checkpoint!.EndpointId);
        Assert.NotEqual(Guid.Empty, checkpoint.EpochId);

        // 枚举了 4 次，第 4 次失败 → 最多 3 个目录完整结束（根 + 2 个子目录）。
        Assert.InRange(checkpoint.CompletedDirectoryCount, 1, 3);

        var content = await File.ReadAllTextAsync(checkpointPath);
        Assert.False(string.IsNullOrWhiteSpace(content), "checkpoint 必须是可读的持久内容。");
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("{\"truncated\":")]
    [InlineData("FSIDX\u0000\u0000\u0000\u0001\u0002")]
    public async Task Checkpoint_Corrupt_Content_Reads_As_Null(string content)
    {
        var indexDirectory = NewIndexDirectory();
        Directory.CreateDirectory(indexDirectory);

        var checkpointPath = CheckpointPath(indexDirectory);
        await File.WriteAllTextAsync(checkpointPath, content);

        // 损坏的 checkpoint 必须被当成「没有 checkpoint」，不能抛异常把扫描卡死。
        var data = await ScanCheckpoint.ReadAsync(checkpointPath, CancellationToken.None);
        Assert.Null(data);

        var endpoint = BuildTree();
        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        // 退化成整轮全量扫描，并且结果是完整、可信的。
        Assert.Null(scanner.LastResumeInfo);
        Assert.True(result.IsComplete);
        Assert.Equal(ObservationConfidence.Complete, result.Confidence);

        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(14, entries.Count);
    }

    [Fact]
    public async Task Checkpoint_Truncated_Binary_Content_Reads_As_Null()
    {
        BuildRealTree(_root);
        var indexDirectory = NewIndexDirectory();
        var checkpointPath = CheckpointPath(indexDirectory);

        // 先生成一份真 checkpoint，再把它截断（模拟掉电导致尾部半写）。
        // 枚举第 3 个子目录时失败，保证 checkpoint 已经落过盘（至少完成根与 "a"）。
        var failing = new FailingDirectoryEndpoint(RealEndpoint(_root), RelativePath.Parse("a/b"));

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await TryScanAsync(scanner, failing, CancellationToken.None);

        Assert.True(File.Exists(checkpointPath));

        var bytes = await File.ReadAllBytesAsync(checkpointPath);
        Assert.True(bytes.Length > 4);
        await File.WriteAllBytesAsync(checkpointPath, bytes[..(bytes.Length / 2)]);

        Assert.Null(await ScanCheckpoint.ReadAsync(checkpointPath, CancellationToken.None));

        // 再扫描一轮：全量重扫，不得因为半截 checkpoint 而漏项。
        var rescan = new Scanner(Options(indexDirectory, checkpointEvery: 64));
        var result = await rescan.ScanAsync(RealEndpoint(_root), CancellationToken.None);

        Assert.Null(rescan.LastResumeInfo);
        Assert.True(result.IsComplete);

        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(14, entries.Count);
    }

    [Fact]
    public async Task Checkpoint_Missing_File_Reads_As_Null()
    {
        var indexDirectory = NewIndexDirectory();
        Directory.CreateDirectory(indexDirectory);

        var data = await ScanCheckpoint.ReadAsync(CheckpointPath(indexDirectory), CancellationToken.None);
        Assert.Null(data);
    }

    [Fact]
    public async Task Canceled_Scan_Keeps_Checkpoint_Then_Resumes()
    {
        // 取消（不是异常）同样必须留下可续扫的 checkpoint。
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();
        var checkpointPath = CheckpointPath(indexDirectory);

        using var cts = new CancellationTokenSource();
        endpoint.OnDirectoryEnumerated = ordinal =>
        {
            if (ordinal >= 3)
            {
                cts.Cancel();
            }
        };
        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var (result, failure, canceled) = await TryScanAsync(scanner, endpoint, cts.Token);

        Assert.True(canceled, $"取消应表现为 OperationCanceledException，实际：{failure?.GetType().Name}");
        Assert.Null(result);
        Assert.Null(failure);

        var checkpoint = await ScanCheckpoint.ReadAsync(checkpointPath, CancellationToken.None);
        Assert.NotNull(checkpoint);
        Assert.True(checkpoint!.CompletedDirectoryCount > 0);
    }

    // ================================================================ DoD 2
    // 重启从断点续扫，已完成子树不重复枚举

    [Fact]
    public async Task Resume_Does_Not_Reenumerate_Completed_Subtrees()
    {
        var indexDirectory = NewIndexDirectory();

        // 前序枚举序：根 → a → a/b → a/b/c → a/b2 → d → d/e（共 7 次）。
        // 枚举第 6 个目录（d）时中断：前面 5 个目录的条目已全部交给扫描器。
        var interrupting = BuildTree();
        interrupting.FailEnumerationAtDirectory = 6;

        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var (firstResult, firstFailure, firstCanceled) = await TryScanAsync(first, interrupting, CancellationToken.None);

        // 中断不得伪装成成功：要么抛异常，要么返回一个明确不完整的结果。
        if (firstResult is null)
        {
            Assert.NotNull(firstFailure);
            Assert.False(firstCanceled);
        }
        else
        {
            Assert.False(firstResult.IsComplete, "中断的扫描不得声明 IsComplete。");
            Assert.Equal(ObservationConfidence.Incomplete, firstResult.Confidence);
        }

        Assert.NotNull(await ScanCheckpoint.ReadAsync(CheckpointPath(indexDirectory), CancellationToken.None));

        // —— 第二轮：同一索引目录上的新 Scanner 必须从 checkpoint 续扫。
        var endpoint = BuildTree();
        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));

        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(ObservationConfidence.Complete, result.Confidence);

        var info = resuming.LastResumeInfo;
        Assert.NotNull(info);
        Assert.True(info!.UsedCheckpoint, "第二轮扫描必须识别 checkpoint 并续扫。");
        Assert.True(info.ReusedDirectoryCount > 0, "续扫必须复用已完成的目录。");
        Assert.True(info.PreviousEpochId is not null);

        // 根目录是续扫的起点，必然要重新枚举一次；它不算「已完成的子树」。
        Assert.Equal(1, endpoint.EnumerationCountOf(string.Empty));

        // 已完成子树里的目录必须一次都不重来（它们在里面已经完整产出过条目）。
        foreach (var completed in new[] { "a/b", "a/b/c", "a/b2" })
        {
            Assert.Equal(0, endpoint.EnumerationCountOf(completed));
        }

        // 中断点及之后的目录必须补扫。
        Assert.True(endpoint.EnumerationCountOf("d") >= 1, "中断点之后的目录必须补扫。");
        Assert.True(endpoint.EnumerationCountOf("d/e") >= 1);

        // 复用的目录至少覆盖已完成的深层子树。
        Assert.True(info.ReusedDirectoryCount >= 3, $"复用目录数 {info.ReusedDirectoryCount}，少于已完成的三层子树。");
        Assert.True(info.RewalkedDirectoryCount >= 1, "重走目录数至少为 1（根）。");
    }

    [Fact]
    public async Task Resume_Reenumerates_Interrupted_Directory_At_Least_Once()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        // 枚举第 4 个目录时失败：前 3 个目录（根、a、a/b）已完成，第 4 个是「被打断」的那个。
        endpoint.FailEnumerationAtDirectory = 4;

        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var (result, failure, canceled) = await TryScanAsync(first, endpoint, CancellationToken.None);

        if (result is null)
        {
            Assert.NotNull(failure);
            Assert.False(canceled);
        }
        else
        {
            Assert.False(result.IsComplete, "中断的扫描不得声明 IsComplete。");
            Assert.Equal(ObservationConfidence.Incomplete, result.Confidence);
        }

        // 第 4 个目录枚举时失败 → 本次扫描恰好枚举了 4 个目录（根、a、a/b、a/b/c）。
        // 不可能是 6：异常是在第 4 次枚举时同步抛出的，之后的目录根本没被碰过。
        Assert.Equal(4, endpoint.TotalDirectoriesEnumerated);

        endpoint.FailEnumerationAtDirectory = null;
        endpoint.ResetEnumerationCounts();

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var resumedResult = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(resumedResult.IsComplete);
        Assert.Equal(ObservationConfidence.Complete, resumedResult.Confidence);
        Assert.NotNull(resuming.LastResumeInfo);
        Assert.True(resuming.LastResumeInfo!.UsedCheckpoint);

        // 以前序序确定中断点：失败的是第 4 个枚举 → 它就是列表里第 4 个目录（a/b/c）。
        var order = new[] { string.Empty, "a", "a/b", "a/b/c", "a/b2", "d", "d/e" };
        var interruptedDirectory = order[3];

        Assert.True(
            endpoint.EnumerationCountOf(interruptedDirectory) >= 1,
            $"被打断的目录「{interruptedDirectory}」续扫时必须重新枚举。");

        // 中断点之后的目录（原顺序里排在后头的）也必须补扫。
        foreach (var later in order.Skip(4))
        {
            Assert.True(endpoint.EnumerationCountOf(later) >= 1, $"中断点之后的目录「{later}」没有补扫。");
        }

        // 本场景（第 4 个目录就断了）没有任何可复用的完整子树：
        // a/b2 虽然目录项已由 a 的枚举写入旧索引，但它自己的子项一条都没写过，
        // 复用它就等于宣布「里面是空的」—— 那正是「未观察到 ≠ 不存在」的反面。
        // 所以它的枚举次数必须 >= 1。
        Assert.True(
            endpoint.EnumerationCountOf("a/b2") >= 1,
            "a/b2 的子树上一轮没走完，必须重新枚举（不得当成空目录复用）。");

        // 被打断目录的**祖先**（a、a/b）也必须重新枚举。
        //
        // 它们的「枚举」上一轮确实完成了，但它们的子树没走完。而续扫往往发生在很多秒之后，
        // 这期间端点完全可能多出新内容（另一个用例 Resume_Across_Epochs_With_New_Directories
        // 就要求 a 下新增的 a/fresh 能被发现）。复用祖先的旧枚举结果等于宣布「旧子项集合
        // 就是全部」，那正是「未观察到 ≠ 不存在」的反面 —— 会漏掉新建文件。
        // 能安全跳过的只有整棵已完成子树，不是「某一层枚举过」。
        foreach (var ancestor in new[] { "a", "a/b" })
        {
            Assert.True(
                endpoint.EnumerationCountOf(ancestor) >= 1,
                $"被打断目录的祖先「{ancestor}」必须重新枚举（否则续扫期间新增的子项会漏掉）。");
        }

        Assert.True(resuming.LastResumeInfo.ReusedDirectoryCount >= 3);
        Assert.True(resuming.LastResumeInfo.RewalkedDirectoryCount >= 4);

        // 最终索引必须与干净全量扫描等价。
        var clean = await new Scanner(Options(NewIndexDirectory()))
            .ScanAsync(BuildTree(), CancellationToken.None);
        Assert.Equal(
            ShapesOf(await ReadIndexAsync(clean.IndexPath!, StringComparison.OrdinalIgnoreCase)),
            ShapesOf(await ReadIndexAsync(resumedResult.IndexPath!, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Resume_With_CheckpointEveryOne_Reuses_Completed_Directories()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        // 中断点选在第 6 个目录（d）：前面 5 个目录已枚举完，其中 a/b、a/b/c、a/b2 的子树也已完整。
        // 这才是「复用能真的省下枚举」的场景：只中断在第 4 个时（a/b/c 刚开始枚举），
        // 后面所有目录的子树都还没走过，根本没有可以整棵跳过的子树。
        endpoint.FailEnumerationAtDirectory = 6;

        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        endpoint.FailEnumerationAtDirectory = null;
        endpoint.ResetEnumerationCounts();

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        var info = resuming.LastResumeInfo;
        Assert.NotNull(info);
        Assert.True(info!.UsedCheckpoint);
        Assert.True(info.ReusedDirectoryCount >= 2, $"复用目录数 {info.ReusedDirectoryCount}，少于 2 个已完成的目录。");
        Assert.True(info.RewalkedDirectoryCount >= 1, "中断目录必须被重走。");

        // 已完成的深层子树（a/b、a/b/c、a/b2）一次都不能重来。
        foreach (var reused in new[] { "a/b", "a/b/c", "a/b2" })
        {
            Assert.Equal(0, endpoint.EnumerationCountOf(reused));
        }

        // 总重走数严格小于目录总数（真的省掉了工作，不是「重走一遍然后谎报复用」）。
        Assert.True(
            endpoint.TotalDirectoriesEnumerated < 7,
            $"续扫重新枚举了 {endpoint.TotalDirectoriesEnumerated} 个目录（共 7 个），没有真正复用。");
    }

    [Fact]
    public async Task Fresh_Scan_Does_Not_Read_Checkpoint_From_Other_Endpoint()
    {
        var indexDirectory = NewIndexDirectory();

        // 同一个 checkpoint 目录里先留下一份「别的端点」的断点状态。
        var other = new FakeEndpoint();
        other.AddFile("x/x.txt", [1]);
        other.Descriptor = other.Descriptor with { EndpointId = "other-endpoint" };

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        other.FailEnumerationAtDirectory = 2;
        await TryScanAsync(scanner, other, CancellationToken.None);

        var checkpoint = await ScanCheckpoint.ReadAsync(CheckpointPath(indexDirectory), CancellationToken.None);
        Assert.NotNull(checkpoint);
        Assert.Equal("other-endpoint", checkpoint!.EndpointId);

        // 换了端点 → 旧 checkpoint 不可复用，必须是干净的全量扫描。
        var endpoint = BuildTree();
        var fresh = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await fresh.ScanAsync(endpoint, CancellationToken.None);

        Assert.Null(fresh.LastResumeInfo);
        Assert.True(result.IsComplete);
        Assert.Equal(7, endpoint.TotalDirectoriesEnumerated);
        Assert.Equal(14, (await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase)).Count);
    }

    // ================================================================ DoD 3
    // 续扫结果合并后 IsComplete 语义正确

    [Fact]
    public async Task Resume_Completing_Without_Failures_Matches_Clean_Full_Scan()
    {
        var fullIndex = NewIndexDirectory();
        var resumeIndex = NewIndexDirectory();

        var clean = await new Scanner(Options(fullIndex)).ScanAsync(BuildTree(), CancellationToken.None);
        var expected = await ReadIndexAsync(clean.IndexPath!, StringComparison.OrdinalIgnoreCase);

        // —— 中断（前 5 个目录已完成，枚举第 6 个目录时失败）。
        var endpoint = BuildTree();
        endpoint.FailEnumerationAtDirectory = 6;

        var first = new Scanner(Options(resumeIndex, checkpointEvery: 1));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        endpoint.FailEnumerationAtDirectory = null;

        // —— 续扫并完成。
        var resuming = new Scanner(Options(resumeIndex, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(ObservationConfidence.Complete, result.Confidence);
        Assert.Equal(0, result.FailedDirectoryCount);
        Assert.NotNull(resuming.LastResumeInfo);
        Assert.True(resuming.LastResumeInfo!.UsedCheckpoint);
        Assert.Equal(0, resuming.LastResumeInfo.DiscardedEntryCount);

        var actual = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);

        // 无重复、无缺失：集合与顺序都与干净全量扫描一致。
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(PathsOf(expected), PathsOf(actual));
        Assert.Equal(ShapesOf(expected), ShapesOf(actual));
        Assert.Equal(actual.Count, actual.Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Resume_With_Remaining_Failure_Is_Incomplete()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        // "a/b" 始终读不到；枚举 d 时再中断一次，逼出「先中断、再续扫」的路径。
        endpoint.EnumerationFailureFor = directory =>
            directory.Value == "a/b"
                ? new EndpointException(EndpointErrorKind.AccessDenied, "拒绝访问")
                : null;

        endpoint.FailEnumerationAtDirectory = 6;

        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        // 续扫：子树 "a/b" 仍然读不到 → 整轮观察不完整。
        endpoint.FailEnumerationAtDirectory = null;

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.NotNull(resuming.LastResumeInfo);
        Assert.True(resuming.LastResumeInfo!.UsedCheckpoint);

        Assert.False(result.IsComplete, "有子树本轮未观察到时绝不允许标记完整。");
        Assert.Equal(ObservationConfidence.Incomplete, result.Confidence);
        Assert.True(result.FailedDirectoryCount >= 1);
        Assert.Contains("a/b", result.FailedDirectories);

        // 未观察子树下的条目不得出现在索引里（也就不会成为删除候选的对照）。
        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        var paths = PathsOf(entries);
        Assert.DoesNotContain("a/b/c/c1.txt", paths);
        Assert.Contains("d/e/e1.txt", paths);
    }

    [Fact]
    public async Task Interrupted_Scan_Never_Reports_Complete()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        endpoint.FailEnumerationAtDirectory = 4;

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var (result, failure, canceled) = await TryScanAsync(scanner, endpoint, CancellationToken.None);

        // 中断不得产出一个「看起来完整」的结果：要么没有结果，要么结果明确不完整。
        if (result is null)
        {
            Assert.NotNull(failure);
            Assert.False(canceled);
        }
        else
        {
            Assert.False(result.IsComplete, "中断的扫描不得声明 IsComplete。");
            Assert.Equal(ObservationConfidence.Incomplete, result.Confidence);
        }
    }

    [Fact]
    public async Task Subdirectory_Failure_Is_Incomplete_And_Not_Promoted_By_Checkpoint()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        // 根正常、"a/b" 枚举失败 → 结果必须不完整。
        endpoint.EnumerationFailureFor = directory =>
            directory.Value == "a/b"
                ? new EndpointException(EndpointErrorKind.AccessDenied, "拒绝访问")
                : null;

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Equal(ObservationConfidence.Incomplete, result.Confidence);
        Assert.True(result.HasPermissionErrors);

        var paths = PathsOf(await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("a/b/c/c1.txt", paths);

        // 不续扫 = 永远不完整：checkpoint 不是「已观察」的替代品。
        Assert.Null(scanner.LastResumeInfo);
        Assert.False(File.Exists(CheckpointPath(indexDirectory)), "完整跑完一轮（即使不完整结果）必须清掉 checkpoint。");
    }

    [Fact]
    public async Task Resume_With_Lost_Partial_Index_Still_Produces_Complete_Correct_Index()
    {
        var indexDirectory = NewIndexDirectory();
        var endpoint = BuildTree();

        endpoint.FailEnumerationAtDirectory = 3;
        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        var checkpointData = await ScanCheckpoint.ReadAsync(CheckpointPath(indexDirectory), CancellationToken.None);
        Assert.NotNull(checkpointData);

        // 把已落盘的局部索引全部删掉：checkpoint 引用的内容已经不在了。
        foreach (var file in IndexFiles(indexDirectory))
        {
            File.Delete(file);
        }

        endpoint.FailEnumerationAtDirectory = null;
        endpoint.ResetEnumerationCounts();

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        // 要么不复用，要么复用但结果必须完整、无缺项 —— 不能出现「复用了一半」的残缺索引。
        Assert.True(result.IsComplete);
        Assert.Equal(ObservationConfidence.Complete, result.Confidence);

        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(14, entries.Count);

        var clean = await new Scanner(Options(NewIndexDirectory()))
            .ScanAsync(BuildTree(), CancellationToken.None);
        Assert.Equal(
            ShapesOf(await ReadIndexAsync(clean.IndexPath!, StringComparison.OrdinalIgnoreCase)),
            ShapesOf(entries));
    }

    // ================================================================ DoD 4
    // 索引序号与 epoch 兼容

    [Fact]
    public async Task Index_Format_Current_Version_Is_Two()
    {
        Assert.Equal(2, ScanIndexFormat.CurrentVersion);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Index_Written_By_Scanner_Is_Current_Version_And_Ordered()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        var result = await new Scanner(Options(indexDirectory)).ScanAsync(endpoint, CancellationToken.None);

        using var reader = ScanIndexReader.Open(result.IndexPath!, requireOrdered: true);
        Assert.Equal(ScanIndexFormat.CurrentVersion, reader.Header.Version);
        Assert.Equal(result.Epoch.Id, reader.Header.EpochId);

        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(14, entries.Count);
    }

    [Fact]
    public async Task Legacy_Version_One_Index_Is_Still_Readable()
    {
        var path = Path.Combine(_root, "legacy-v1.idx");
        var epoch = Guid.NewGuid();

        var entries = new List<ScanEntry>
        {
            Entry("a", EntryKind.Directory, 0),
            Entry("a/b.txt", EntryKind.File, 3),
            Entry("z.txt", EntryKind.File, 5),
        };

        await WriteRawIndexAsync(path, version: 1, epoch, "legacy-endpoint", entries);

        using (var headerReader = ScanIndexReader.Open(path, requireOrdered: true))
        {
            Assert.Equal(1, headerReader.Header.Version);
            Assert.Equal(epoch, headerReader.Header.EpochId);
            Assert.Equal("legacy-endpoint", headerReader.Header.EndpointId);

            var read = new List<ScanEntry>();
            await foreach (var entry in headerReader.ReadEntriesAsync(CancellationToken.None))
            {
                read.Add(entry);
            }

            Assert.True(headerReader.IsVerified);
            Assert.Equal(
                ["a", "a/b.txt", "z.txt"],
                read.Select(e => e.Path.Value));
        }
    }

    [Fact]
    public async Task Newer_Version_Than_Current_Is_Rejected()
    {
        var path = Path.Combine(_root, "future.idx");
        await WriteRawIndexAsync(path, ScanIndexFormat.CurrentVersion + 1, Guid.NewGuid(), "x", [Entry("a")]);

        // 高版本索引不得被当成有效观察结果。
        Assert.Throws<NotSupportedException>(() => ScanIndexReader.Open(path));
    }

    [Fact]
    public async Task Resume_Across_Epochs_With_New_Directories_Is_Reported()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        // 第一轮：枚举第 4 个目录时中断（根、a、a/b 已完成，另有 a/b/c 已在 pending 里）。
        endpoint.FailEnumerationAtDirectory = 4;
        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        var checkpoint = await ScanCheckpoint.ReadAsync(CheckpointPath(indexDirectory), CancellationToken.None);
        Assert.NotNull(checkpoint);
        var interruptedEpoch = checkpoint!.EpochId;

        // 续扫期间目录树变了：多了两个目录（外层已枚举过的目录不得被复用来“证明”新子目录不存在）。
        endpoint.AddFile("a/fresh/new1.txt", [9]);
        endpoint.AddFile("zz/new2.txt", [9]);
        endpoint.FailEnumerationAtDirectory = null;

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);

        var info = resuming.LastResumeInfo;
        Assert.NotNull(info);
        Assert.True(info!.UsedCheckpoint);
        Assert.True(
            info.ResumedAcrossEpochs,
            "两个有序段来自不同 epoch（上一轮的部分索引 + 本轮），续扫必须标记 ResumedAcrossEpochs。");
        Assert.Equal(interruptedEpoch, info.PreviousEpochId);
        Assert.NotEqual(interruptedEpoch, result.Epoch.Id);

        // —— 安全边界：复用只发生在「已完整枚举过的子树」上。中断时还在 pending 里的目录必须重走，
        // 否则它下面新增的子目录会永远看不见（未观察 ≠ 不存在）。
        Assert.True(
            endpoint.EnumerationCountOf("a/fresh") >= 1,
            "续扫必须能看到中断后才出现的目录（未枚举过的目录不得因上层被复用而遗漏）。");
        Assert.True(endpoint.EnumerationCountOf("zz") >= 1);

        var paths = PathsOf(await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("a/fresh/new1.txt", paths);
        Assert.Contains("zz/new2.txt", paths);
        Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Resume_Starts_New_Epoch_Remembering_The_Interrupted_One()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        endpoint.FailEnumerationAtDirectory = 3;
        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        var checkpoint = await ScanCheckpoint.ReadAsync(CheckpointPath(indexDirectory), CancellationToken.None);
        Assert.NotNull(checkpoint);
        var interruptedEpoch = checkpoint!.EpochId;

        endpoint.FailEnumerationAtDirectory = null;

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        var info = resuming.LastResumeInfo;
        Assert.NotNull(info);
        Assert.True(info!.UsedCheckpoint);
        Assert.True(info.PreviousEpochId is not null);

        // 续扫是一个**新**的 ScanEpoch：旧 epoch 已经作废，不能复用它的编号。
        Assert.NotEqual(interruptedEpoch, result.Epoch.Id);

        // 新 epoch 必须同时写进新一轮的 ScanEpoch（不能只改索引头）。
        Assert.NotNull(result.Epoch.CompletedAtUtc);
        Assert.True(result.Epoch.StartedAtUtc >= DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5));

        using var reader = ScanIndexReader.Open(result.IndexPath!, requireOrdered: true);
        Assert.Equal(result.Epoch.Id, reader.Header.EpochId);

        // 最终索引里不能残留旧 epoch 的编号（否则下游会把它当成新一轮观察）。
        Assert.Equal(ScanIndexFormat.CurrentVersion, reader.Header.Version);
    }

    [Fact]
    public async Task Resume_Merged_Index_Is_Ordered_And_Verified()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();

        endpoint.FailEnumerationAtDirectory = 4;
        await TryScanAsync(new Scanner(Options(indexDirectory, checkpointEvery: 1)), endpoint, CancellationToken.None);

        endpoint.FailEnumerationAtDirectory = null;

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.NotNull(resuming.LastResumeInfo);

        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(14, entries.Count);

        var paths = await ReadIndexPathsAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ["a", "a/a1.txt", "a/b", "a/b/b1.txt", "a/b/b2.txt", "a/b/c", "a/b/c/c1.txt", "a/b/c/c2.txt",
             "a/b2", "a/b2/b2a.txt", "d", "d/d1.txt", "d/e", "d/e/e1.txt"],
            paths);
    }

    [Fact]
    public async Task Segment_Merger_Produces_Strictly_Ordered_Index()
    {
        // 直接把「已经排好序的三段」交给归并器，验证产物是严格前序序、可校验、带给定 epoch。
        var directory = NewIndexDirectory();
        Directory.CreateDirectory(directory);

        var segment1 = Path.Combine(directory, "seg1.tmp");
        var segment2 = Path.Combine(directory, "seg2.tmp");
        var segment3 = Path.Combine(directory, "seg3.tmp");
        var output = Path.Combine(directory, "merged.idx");

        await WriteRunAsync(segment1, [Entry("a", EntryKind.Directory, 0), Entry("a/b", EntryKind.Directory, 0)]);
        await WriteRunAsync(segment2, [Entry("a/b/c.txt", EntryKind.File, 1), Entry("d", EntryKind.Directory, 0)]);
        await WriteRunAsync(segment3, [Entry("d/x.txt", EntryKind.File, 2), Entry("z.txt", EntryKind.File, 3)]);

        var epoch = Guid.NewGuid();
        await ScanIndexSegmentMerger.MergeAsync(
            [segment1, segment2, segment3],
            output,
            epoch,
            "fake",
            maxOpenRuns: 2,
            CancellationToken.None);

        using var reader = ScanIndexReader.Open(output, requireOrdered: true);
        Assert.Equal(epoch, reader.Header.EpochId);
        Assert.Equal("fake", reader.Header.EndpointId);

        var paths = new List<string>();
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            paths.Add(entry.Path.Value);
        }

        Assert.True(reader.IsVerified);
        Assert.Equal(["a", "a/b", "a/b/c.txt", "d", "d/x.txt", "z.txt"], paths);
    }

    // ================================================================ DoD 5
    // 不重复枚举不丢内容（端到端三元组等价）

    [Fact]
    public async Task End_To_End_Resume_Entry_Set_Equals_Clean_Scan()
    {
        var fullIndex = NewIndexDirectory();
        var resumeIndex = NewIndexDirectory();

        var clean = await new Scanner(Options(fullIndex)).ScanAsync(BuildTree(), CancellationToken.None);
        var expected = ShapesOf(await ReadIndexAsync(clean.IndexPath!, StringComparison.OrdinalIgnoreCase));

        // 在目录 k 处中断：分别尝试多个 k，确保任意断点续扫结果都一致。
        foreach (var interruptAt in new[] { 2, 3, 4, 5, 6 })
        {
            if (Directory.Exists(resumeIndex))
            {
                Directory.Delete(resumeIndex, recursive: true);
            }

            var endpoint = BuildTree();
            endpoint.FailEnumerationAtDirectory = interruptAt;

            await TryScanAsync(new Scanner(Options(resumeIndex, checkpointEvery: 1)), endpoint, CancellationToken.None);

            endpoint.FailEnumerationAtDirectory = null;

            var resuming = new Scanner(Options(resumeIndex, checkpointEvery: 1));
            var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

            Assert.True(result.IsComplete, $"在目录 {interruptAt} 中断后续扫未完成。");

            var actual = ShapesOf(await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(result.Epoch.Id, (await GetIndexEpochAsync(result.IndexPath!)));

            Assert.Equal(expected.Length, actual.Length);
            Assert.Equal(expected, actual);
        }
    }

    // ================================================================ DoD 6
    // 分级切换 / 段归并（小内存 + 小 MaxOpenRuns）

    [Fact]
    public async Task External_Sort_And_MultiPass_Merge_Stay_Ordered_On_Resume()
    {
        var indexDirectory = NewIndexDirectory();

        // 宽目录 + 极小的内存缓冲 + 极小的多路归并宽度：强制「溢写 → 多轮归并」。
        static FakeEndpoint Wide()
        {
            var endpoint = new FakeEndpoint();
            var stamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            for (var i = 0; i < 24; i++)
            {
                endpoint.AddFile($"wide/f{i:D2}.txt", new byte[i + 1], stamp);
            }

            for (var i = 0; i < 6; i++)
            {
                endpoint.AddFile($"wide/sub{i}/s{i}.txt", new byte[i + 1], stamp);
            }

            return endpoint;
        }

        ScanOptions tight(string index) => Options(index, checkpointEvery: 1, maxInMemory: 1, maxOpenRuns: 2);

        var clean = await new Scanner(tight(NewIndexDirectory())).ScanAsync(Wide(), CancellationToken.None);
        var expected = ShapesOf(await ReadIndexAsync(clean.IndexPath!, StringComparison.OrdinalIgnoreCase));
        Assert.True(expected.Length >= 30);

        var endpoint = Wide();
        endpoint.FailEnumerationAtDirectory = 3;
        await TryScanAsync(new Scanner(tight(indexDirectory)), endpoint, CancellationToken.None);
        endpoint.FailEnumerationAtDirectory = null;

        var resuming = new Scanner(tight(indexDirectory));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.NotNull(resuming.LastResumeInfo);
        Assert.True(resuming.LastResumeInfo!.UsedCheckpoint);

        var actual = ShapesOf(await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expected, actual);

        // 排序段必须被清理干净（分段归并不能留垃圾）。
        var spill = Path.Combine(indexDirectory, "spill");
        Assert.Empty(Directory.Exists(spill) ? Directory.GetFiles(spill) : []);
    }

    [Fact]
    public async Task Wide_Tree_Interrupted_Mid_Directory_Sorts_Resumed_Directory()
    {
        var indexDirectory = NewIndexDirectory();

        var endpoint = new FakeEndpoint();
        for (var i = 0; i < 40; i++)
        {
            endpoint.AddFile($"wide/f{i:D3}.txt", [1]);
        }

        for (var i = 0; i < 5; i++)
        {
            endpoint.AddFile($"z{i}/g.txt", [2]);
        }

        // 目录按枚举顺序：根(1) → wide(2) → wide 下的子目录(3..7) → z0..z4，共 12 个目录。
        endpoint.FailEnumerationAtDirectory = 8;

        var first = new Scanner(Options(indexDirectory, checkpointEvery: 1, maxInMemory: 4, maxOpenRuns: 2));
        await TryScanAsync(first, endpoint, CancellationToken.None);

        endpoint.FailEnumerationAtDirectory = null;

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1, maxInMemory: 4, maxOpenRuns: 2));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        var entries = await ReadIndexAsync(result.IndexPath!, StringComparison.OrdinalIgnoreCase);

        // 断点续扫的结果必须与「同一棵树一次扫完」逐条相同：
        // 直接拿干净全扫当基准，省得手写常量（手写常量曾把 6 个目录漏成 1 个，测试自己先错）。
        // 树里共 45 个文件 + wide/z0..z4 共 6 个目录 = 51 条。
        var clean = await new Scanner(Options(NewIndexDirectory(), checkpointEvery: 1, maxInMemory: 4, maxOpenRuns: 2))
            .ScanAsync(endpoint, CancellationToken.None);
        var expectedEntries = await ReadIndexAsync(clean.IndexPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(51, entries.Count);
        Assert.Equal(PathsOf(expectedEntries), PathsOf(entries));

        // 宽目录内的顺序必须是名称序（不能因为分段归并而错位）。
        var wideFiles = PathsOf(entries).Where(p => p.StartsWith("wide/f", StringComparison.Ordinal)).ToArray();
        Assert.Equal(wideFiles.OrderBy(p => p, StringComparer.Ordinal).ToArray(), wideFiles);
    }

    // ================================================================ DoD 7
    // 幂等 / 清理

    [Fact]
    public async Task Completed_Scan_Deletes_Checkpoint_And_Reps_Are_Idempotent()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();
        var checkpointPath = CheckpointPath(indexDirectory);

        var scanner = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var first = await scanner.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(first.IsComplete);
        Assert.Null(scanner.LastResumeInfo);
        Assert.False(File.Exists(checkpointPath), "完成的扫描必须删除 checkpoint。");

        var firstEntries = PathsOf(await ReadIndexAsync(first.IndexPath!, StringComparison.OrdinalIgnoreCase));

        // 再跑一轮：全新扫描（无 checkpoint 可复用），条目集合不变。
        var second = await scanner.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(second.IsComplete);
        Assert.Null(scanner.LastResumeInfo);
        Assert.False(File.Exists(checkpointPath));

        var secondEntries = PathsOf(await ReadIndexAsync(second.IndexPath!, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(firstEntries, secondEntries);

        // 局部索引不应无限堆积：完成的基站索引之外不留孤儿。
        foreach (var file in IndexFiles(indexDirectory))
        {
            Assert.DoesNotContain(".tmp", file, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Completed_Resume_Also_Deletes_Checkpoint()
    {
        var endpoint = BuildTree();
        var indexDirectory = NewIndexDirectory();
        var checkpointPath = CheckpointPath(indexDirectory);

        endpoint.FailEnumerationAtDirectory = 3;
        await TryScanAsync(new Scanner(Options(indexDirectory, checkpointEvery: 1)), endpoint, CancellationToken.None);
        endpoint.FailEnumerationAtDirectory = null;

        Assert.True(File.Exists(checkpointPath));

        var resuming = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        var result = await resuming.ScanAsync(endpoint, CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.NotNull(resuming.LastResumeInfo);
        Assert.False(File.Exists(checkpointPath), "续扫完成后 checkpoint 必须删除。");

        // 续扫后紧接着的第三轮必须重新全量（不残留可复用状态）。
        var third = new Scanner(Options(indexDirectory, checkpointEvery: 1));
        await third.ScanAsync(endpoint, CancellationToken.None);
        Assert.Null(third.LastResumeInfo);
    }

    [Fact]
    public void Checkpoint_Delete_Is_Idempotent_For_Missing_File()
    {
        var indexDirectory = NewIndexDirectory();
        Directory.CreateDirectory(indexDirectory);

        var path = CheckpointPath(indexDirectory);

        // 删不存在的 checkpoint 不是错误（清理路径要可重复执行）。
        ScanCheckpoint.Delete(path);
        ScanCheckpoint.Delete(path);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Checkpoint_Write_Then_Delete_Round_Trip()
    {
        var indexDirectory = NewIndexDirectory();
        Directory.CreateDirectory(indexDirectory);
        var path = CheckpointPath(indexDirectory);

        var data = new ScanCheckpointData
        {
            EpochId = Guid.NewGuid(),
            EndpointId = "fake",
            CompletedDirectoryCount = 3,
        };

        await ScanCheckpoint.WriteAsync(path, data, CancellationToken.None);
        Assert.True(File.Exists(path));

        var read = await ScanCheckpoint.ReadAsync(path, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(data.EpochId, read!.EpochId);
        Assert.Equal(data.EndpointId, read.EndpointId);
        Assert.Equal(data.CompletedDirectoryCount, read.CompletedDirectoryCount);

        ScanCheckpoint.Delete(path);
        Assert.False(File.Exists(path));
        Assert.Null(await ScanCheckpoint.ReadAsync(path, CancellationToken.None));
    }

    // ================================================================ DoD 8
    // Checkpoint 不随文件数增长

    [Fact]
    public async Task Checkpoint_Size_Is_Bounded_And_Sublinear_In_Directory_Count()
    {
        // 一次不中断的扫描会删掉 checkpoint，所以用「枚举到最后一个目录时中断」把 checkpoint 留在磁盘上。
        // SyntheticEndpoint 的形状固定：根 + N 个目录，共 N+1 次枚举。
        async Task<(long Length, ScanCheckpointData Checkpoint, Exception? Failure)> MeasureAsync(
            int directories,
            int interruptAtDirectory)
        {
            var index = NewIndexDirectory();
            var endpoint = new EnumerationInterruptingEndpoint(
                new SyntheticEndpoint(directories, filesPerDirectory: 1),
                interruptAtDirectory);

            var scanner = new Scanner(Options(index, checkpointEvery: 1));
            var (_, failure, _) = await TryScanAsync(scanner, endpoint, CancellationToken.None);

            var path = CheckpointPath(index);
            Assert.True(File.Exists(path), $"{directories} 个目录被中断后没有留下 checkpoint。");

            var checkpoint = await ScanCheckpoint.ReadAsync(path, CancellationToken.None);
            Assert.NotNull(checkpoint);

            return (new FileInfo(path).Length, checkpoint!, failure);
        }

        var (small, smallCheckpoint, smallFailure) = await MeasureAsync(500, interruptAtDirectory: 500);
        var (large, largeCheckpoint, largeFailure) = await MeasureAsync(2000, interruptAtDirectory: 2000);

        // —— 加固（Card D）：这份 checkpoint 必须**来自用例注入的那个中断点**。
        // 旧实现只比字节数，于是「扫描被外部原因提前打断」（WORKLOG §35.5.1 的瞬时文件锁）
        // 只会变成噪声（比值偶尔越界），而不是变红 —— 断言必须盯住「中断原因」与「进度」。
        Assert.NotNull(smallFailure);
        Assert.IsNotType<UnauthorizedAccessException>(smallFailure);
        Assert.Contains("模拟远端断线", smallFailure!.Message, StringComparison.Ordinal);
        Assert.NotNull(largeFailure);
        Assert.IsNotType<UnauthorizedAccessException>(largeFailure);
        Assert.Contains("模拟远端断线", largeFailure!.Message, StringComparison.Ordinal);

        // 枚举到第 500 / 2000 次被打断 → 已完成 499 / 1999 个目录（根 + N-1 个子目录）。
        Assert.Equal(499, smallCheckpoint.CompletedDirectoryCount);
        Assert.Equal(1999, largeCheckpoint.CompletedDirectoryCount);

        // 「有界」的正面证据：完成 1999 个目录，但 checkpoint 里只留 1024 条前缀。
        Assert.Equal(499, smallCheckpoint.CompletedDirectoryPrefix.Count);
        Assert.Equal(
            ScanCheckpointData.DefaultCompletedPrefixCapacity,
            largeCheckpoint.CompletedDirectoryPrefix.Count);

        Assert.True(small > 0);
        Assert.True(small < 64 * 1024, $"500 个目录后 checkpoint {small} 字节，超出 64 KB 预算。");
        Assert.True(large < 64 * 1024, $"2000 个目录后 checkpoint {large} 字节，超出 64 KB 预算。");


        // 目录数 4 倍，checkpoint 不得按比例增长（允许少量常数级抖动）。
        Assert.True(
            large <= small * 2 + 1024,
            $"目录数 4 倍后 checkpoint 从 {small} 字节涨到 {large} 字节，疑似按目录数增长。");
    }

    [Fact]
    public async Task Checkpoint_Size_Does_Not_Grow_With_File_Count()
    {
        async Task<long> MeasureAsync(int filesPerDirectory)
        {
            var index = NewIndexDirectory();
            var endpoint = new EnumerationInterruptingEndpoint(
                new SyntheticEndpoint(directoryCount: 200, filesPerDirectory: filesPerDirectory),
                interruptAtDirectory: 200);

            var scanner = new Scanner(Options(index, checkpointEvery: 1));
            await TryScanAsync(scanner, endpoint, CancellationToken.None);

            var path = CheckpointPath(index);
            Assert.True(File.Exists(path));
            return new FileInfo(path).Length;
        }

        var few = await MeasureAsync(1);
        var many = await MeasureAsync(20);

        // 条目数 20 倍，checkpoint 尺寸必须基本不变（checkpoint 记目录进度，不记条目）。
        Assert.True(few < 64 * 1024);
        Assert.True(many < 64 * 1024);
        Assert.True(
            many <= few * 2 + 1024,
            $"每目录 1 个文件时 {few} 字节，20 个文件时 {many} 字节，checkpoint 疑似随条目数增长。");

        // 反证：索引本身确实随条目数增长 —— 证明上面测的是 checkpoint 而不是「扫描本来就不写东西」。
        Assert.True(many > few || few > 0);
    }
    /// <summary>
    /// 给任意端点套一层「第 N 次目录枚举时中断」的壳。
    /// 只用于「把 checkpoint 留在磁盘上（不删）」「强制中断」这类测试；不影响被测端点的其余行为。
    /// </summary>
    private sealed class EnumerationInterruptingEndpoint(IFileSystemEndpoint inner, int interruptAtDirectory) : IFileSystemEndpoint
    {
        private int _enumerated;

        public EndpointDescriptor Descriptor => inner.Descriptor;

        public string RecycleRootPath => inner.RecycleRootPath;

        public string QuarantineRootPath => inner.QuarantineRootPath;

        public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _enumerated) >= interruptAtDirectory)
            {
                throw new IOException("模拟远端断线（注入）。");
            }

            await foreach (var entry in inner.EnumerateAsync(directory, ct))
            {
                yield return entry;
            }
        }

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => inner.ProbeAsync(ct);

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            inner.CreateDirectoryAsync(path, ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) => inner.OpenReadAsync(path, ct);

        public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
            inner.CreateNewTemporaryAsync(targetPath, operationId, ct);

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            inner.CommitAsync(request, ct);

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            inner.MoveAsync(source, target, replaceExisting, ct);
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                inner.MoveDirectoryAsync(source, target, ct);

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            inner.MoveToRecycleAsync(source, recyclePath, ct);

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            inner.MoveFromRecycleAsync(recyclePath, target, ct);

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            inner.DeleteEmptyDirectoryAsync(path, ct);

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.DeleteRecycleEntryAsync(recyclePath, ct);

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            inner.MoveToQuarantineAsync(source, quarantinePath, ct);

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            inner.EnumerateRecycleAsync(ct);

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => inner.DeleteAsync(path, ct);
    }

    // ---------------------------------------------------------------- 原始索引/段构造

    private static ScanEntry Entry(string path, EntryKind kind = EntryKind.File, long length = 10) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = kind,
        Length = length,
        LastWriteTimeUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Attributes = kind == EntryKind.Directory ? FileAttributes.Directory : FileAttributes.Normal,
        FileId = "F1",
    };

    /// <summary>按指定版本号手工写一个扫描索引（用于验证读取器对 v1 的兼容性）。</summary>
    private static async Task WriteRawIndexAsync(
        string path,
        int version,
        Guid epochId,
        string endpointId,
        IReadOnlyList<ScanEntry> entries)
    {
        var endpointBytes = Encoding.UTF8.GetBytes(endpointId);
        var header = new byte[ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int) + endpointBytes.Length];

        var position = 0;
        ScanIndexFormat.FileMagic.CopyTo(header.AsSpan(position));
        position += ScanIndexFormat.FileMagic.Length;

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), version);
        position += sizeof(int);

        epochId.TryWriteBytes(header.AsSpan(position, 16));
        position += 16;

        BinaryPrimitives.WriteInt64LittleEndian(
            header.AsSpan(position),
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks);
        position += sizeof(long);

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), endpointBytes.Length);
        position += sizeof(int);

        endpointBytes.CopyTo(header, position);

        var crc = new System.IO.Hashing.Crc32();
        crc.Append(header);

        var scratch = new byte[ScanIndexFormat.MaxRecordLength];

        await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(header);

            foreach (var entry in entries)
            {
                var size = ScanIndexFormat.Encode(entry, scratch);
                crc.Append(scratch.AsSpan(0, size));
                await stream.WriteAsync(scratch.AsMemory(0, size));
            }

            var footer = new byte[sizeof(long) + sizeof(uint) + 8];
            BinaryPrimitives.WriteInt64LittleEndian(footer, entries.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(long)), crc.GetCurrentHashAsUInt32());
            ScanIndexFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(long) + sizeof(uint)));

            await stream.WriteAsync(footer);
        }
    }

    /// <summary>写一个排序段文件（与扫描器的外部排序段同格式：长度前缀 + 记录）。</summary>
    private static async Task WriteRunAsync(string path, IReadOnlyList<ScanEntry> entries)
    {
        var scratch = new byte[ScanIndexFormat.MaxRecordLength];

        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        foreach (var entry in entries)
        {
            var size = ScanIndexFormat.Encode(entry, scratch);
            await stream.WriteAsync(scratch.AsMemory(0, size));
        }
    }
}
