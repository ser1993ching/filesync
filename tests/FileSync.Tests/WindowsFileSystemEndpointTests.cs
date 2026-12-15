using System.Text;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// Windows 端点实现的回归门禁（阶段 1 里程碑 1-1）。
///
/// 每个用例独占一个临时目录：端点的提交会真的改动目标文件，
/// 共享目录会让用例之间互相污染。
///
/// 覆盖：流式枚举（含临时文件的可见性与可识别性）、元数据、读写、临时文件、
/// 提交协议（含旧版本保留）、回收区与删除、端点能力档案。
/// </summary>
public sealed class WindowsFileSystemEndpointTests : IDisposable
{
    private readonly string _root;
    private readonly string _stateRoot;
    private readonly WindowsFileSystemEndpoint _endpoint;

    public WindowsFileSystemEndpointTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-endpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        // 任务数据目录必须在同步 root 之外（F15）：回收区就落在这里。
        _stateRoot = Path.Combine(Path.GetTempPath(), "filesync-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_stateRoot);

        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "bravo");
        File.WriteAllText(Path.Combine(_root, "sub", "c.txt"), "charlie");

        _endpoint = WindowsFileSystemEndpoint.CreateProbed(_root, stateRootPath: _stateRoot);
    }

    [Fact]
    public async Task 根目录消失_枚举失败必须归为端点不可用_而不是路径局部()
    {
        // 真机标定（docs/experiments/16-smb-outage-calibration-断联标定.md）：
        // 远端目录被移走时报 Win32 3（ERROR_PATH_NOT_FOUND）。托管异常的分类把
        // DirectoryNotFoundException 归成 NotFound —— 而 NotFound 是**路径局部**的
        // （“跳过这个子树继续扫”）。对**根目录**用那个分类，正好会把
        // 「整个端点没了」说成「这个子树没了」，于是引擎不写补偿标记、
        // 监控也不把它记成「NAS 掉线」。
        //
        // 另一条硬知识：目录枚举是**惰性**的，错误在第一次 MoveNext 时才抛 ——
        // 所以错误必须在**迭代处**翻译，否则它会以裸 IOException 冒出扫描器。
        var endpoint = WindowsFileSystemEndpoint.CreateProbed(_root, stateRootPath: _stateRoot);

        Directory.Delete(_root, recursive: true);

        var exception = await Assert.ThrowsAsync<EndpointException>(async () =>
        {
            await foreach (var _ in endpoint.EnumerateAsync(RelativePath.Root, CancellationToken.None))
            {
                // 不应该有任何条目。
            }
        });

        Assert.Equal(EndpointErrorKind.EndpointUnavailable, exception.Kind);
        Assert.True(exception.IsAvailabilityLoss, "根目录读不出来 = 端点不可用，必须能触发补偿窗口。");
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _root, _stateRoot })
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
    }

    [Fact]
    public async Task Enumerate_Returns_Direct_Children_Only()
    {
        var entries = await EnumerateAsync(RelativePath.Root);

        var names = entries.Select(e => e.Path.Value).OrderBy(v => v, StringComparer.Ordinal).ToArray();

        Assert.Equal(["a.txt", "b.txt", "sub"], names);
        Assert.DoesNotContain("sub/c.txt", names);
    }

    [Fact]
    public async Task CreateNewTemporary_CreatesMissingNestedParentDirectories()
    {
        var targetPath = RelativePath.Parse("generated/deep/report.txt");

        using var temporary = await _endpoint.CreateNewTemporaryAsync(
            targetPath,
            "op-create-nested-parent",
            CancellationToken.None);

        var expectedParent = Path.Combine(_root, "generated", "deep");
        var temporaryAbsolute = Path.Combine(
            _root,
            temporary.Path.Value.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(Directory.Exists(expectedParent));
        Assert.True(File.Exists(temporaryAbsolute));
        Assert.Equal("generated/deep", temporary.Path.Parent.Value);
    }

    [Fact]
    public async Task Enumerate_Includes_Temporary_Files_And_They_Are_Identifiable()
    {
        // 端点是文件系统的忠实视图：临时文件会出现在枚举结果里，
        // 但必须能被扫描器用统一命名约定识别出来。
        using var temporary = await _endpoint.CreateNewTemporaryAsync(RelativePath.Parse("a.txt"), "op-1", CancellationToken.None);

        var entries = await EnumerateAsync(RelativePath.Root);

        var temp = entries.Single(e => e.Path.Value == temporary.Path.Value);
        Assert.Equal(EntryKind.File, temp.Kind);
        Assert.True(TemporaryFileNaming.IsTemporaryFileName(temp.Path.Name));
        Assert.True(TemporaryFileNaming.TryParse(temp.Path.Name, out var targetName, out var operationId));
        Assert.Equal("a.txt", targetName);
        Assert.Equal("op-1", operationId);
    }

    [Fact]
    public async Task Enumerate_Reports_Length_And_Kind()
    {
        var entries = await EnumerateAsync(RelativePath.Root);

        var a = entries.Single(e => e.Path.Value == "a.txt");
        var sub = entries.Single(e => e.Path.Value == "sub");

        Assert.Equal(EntryKind.File, a.Kind);
        Assert.Equal(5, a.Length);
        Assert.Equal(EntryKind.Directory, sub.Kind);
    }

    [Fact]
    public async Task GetMetadata_Returns_Null_For_Missing_File()
    {
        var metadata = await _endpoint.GetMetadataAsync(RelativePath.Parse("missing.txt"), CancellationToken.None);

        Assert.Null(metadata);
    }

    [Fact]
    public async Task GetMetadata_ReturnsNullForMissingNestedPathWhenParentDoesNotExist()
    {
        var metadata = await _endpoint.GetMetadataAsync(
            RelativePath.Parse("new-parent/deeper/empty"),
            CancellationToken.None);

        Assert.Null(metadata);
    }

    [Fact]
    public async Task CreateDirectory_CreatesNestedDirectoryAndIsIdempotent()
    {
        var path = RelativePath.Parse("new-parent/deeper/empty");

        await _endpoint.CreateDirectoryAsync(path, CancellationToken.None);
        await _endpoint.CreateDirectoryAsync(path, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_root, "new-parent", "deeper", "empty")));
        var metadata = await _endpoint.GetMetadataAsync(path, CancellationToken.None);
        Assert.Equal(EntryKind.Directory, metadata?.Kind);
    }

    [Fact]
    public async Task CreateDirectory_RejectsFileAtSamePath()
    {
        // 同一路径已有文件时必须报类型冲突，不得覆盖文件、不得默默失败。
        var path = RelativePath.Parse("a.txt");

        var exception = await Assert.ThrowsAsync<EndpointException>(
            async () => await _endpoint.CreateDirectoryAsync(path, CancellationToken.None));

        Assert.Equal(EndpointErrorKind.PermanentIo, exception.Kind);
        Assert.True(File.Exists(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public async Task GetMetadata_Returns_Length_And_FileId()
    {
        var metadata = await _endpoint.GetMetadataAsync(RelativePath.Parse("a.txt"), CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal(5, metadata!.Length);
        Assert.False(string.IsNullOrEmpty(metadata.FileId));
    }

    [Fact]
    public async Task GetMetadata_Of_Directory_Reports_Directory_Kind()
    {
        var metadata = await _endpoint.GetMetadataAsync(RelativePath.Parse("sub"), CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal(EntryKind.Directory, metadata!.Kind);
        Assert.Equal(0, metadata.Length);
    }

    [Fact]
    public async Task OpenRead_Returns_Content()
    {
        await using var stream = await _endpoint.OpenReadAsync(RelativePath.Parse("a.txt"), CancellationToken.None);
        using var reader = new StreamReader(stream);

        Assert.Equal("alpha", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task OpenRead_Of_Missing_File_Throws_NotFound()
    {
        var exception = await Assert.ThrowsAsync<EndpointException>(async () =>
            await _endpoint.OpenReadAsync(RelativePath.Parse("missing.txt"), CancellationToken.None));

        Assert.Equal(EndpointErrorKind.NotFound, exception.Kind);
    }

    [Fact]
    public async Task CreateNewTemporary_Uses_Shared_Naming_Contract()
    {
        using var temporary = await _endpoint.CreateNewTemporaryAsync(RelativePath.Parse("a.txt"), "op-1", CancellationToken.None);

        Assert.Equal(TemporaryFileNaming.Create("a.txt", "op-1"), temporary.Path.Name);
        Assert.Equal(_root, Path.GetDirectoryName(Absolute(temporary.Path)));
        Assert.True(File.Exists(Absolute(temporary.Path)));
    }

    [Fact]
    public async Task CreateNewTemporary_Replaces_Leftover_Of_Same_Operation()
    {
        // 同 operationId 的残留临时文件属于本次操作，必须能被重新创建。
        var first = await _endpoint.CreateNewTemporaryAsync(RelativePath.Parse("a.txt"), "op-1", CancellationToken.None);
        await first.Content.WriteAsync("stale"u8.ToArray());
        await first.Content.FlushAsync();
        var firstPath = first.Path;
        first.Dispose();

        using var second = await _endpoint.CreateNewTemporaryAsync(RelativePath.Parse("a.txt"), "op-1", CancellationToken.None);

        Assert.Equal(firstPath, second.Path);
        Assert.Equal(0, new FileInfo(Absolute(second.Path)).Length);
    }

    [Fact]
    public async Task Commit_Replaces_Target_And_Preserves_Old_Version_In_Recycle()
    {
        // 规范 §4.1：覆盖必须先把旧版本移入回收区，否则旧版本会被静默丢失。
        var content = Encoding.UTF8.GetBytes("new-content");
        var temporary = await CreateTemporaryAsync(content);
        var expectedHash = ContentDigest.OfFile(Absolute(temporary.Path), CancellationToken.None);

        // 提交前必须释放写入句柄：改名之后句柄仍指向正式路径上的文件。
        temporary.Dispose();

        var result = await _endpoint.CommitAsync(
            new CommitRequest
            {
                TemporaryPath = temporary.Path,
                TargetPath = RelativePath.Parse("a.txt"),
                RecyclePath = Recycle("a.txt"),
                ExpectedLength = content.Length,
                ExpectedFullHash = expectedHash,
            },
            CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("new-content", await File.ReadAllTextAsync(Path.Combine(_root, "a.txt")));
        Assert.Equal("alpha", await File.ReadAllTextAsync(RecycleAbsolute("a.txt")));
    }

    [Fact]
    public async Task Commit_Rejects_Digest_Mismatch_And_Leaves_Target_Untouched()
    {
        var content = Encoding.UTF8.GetBytes("new-content");
        var temporary = await CreateTemporaryAsync(content);
        temporary.Dispose();

        var result = await _endpoint.CommitAsync(
            new CommitRequest
            {
                TemporaryPath = temporary.Path,
                TargetPath = RelativePath.Parse("a.txt"),
                RecyclePath = Recycle("a.txt"),
                ExpectedLength = content.Length,
                ExpectedFullHash = new string('0', 64),
            },
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(EndpointErrorKind.PermanentIo, result.ErrorKind);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_root, "a.txt")));
        Assert.False(Directory.Exists(RecycleRootAbsolute()));
    }

    [Fact]
    public async Task Commit_Without_Recycle_Path_Refuses_To_Overwrite()
    {
        var content = Encoding.UTF8.GetBytes("new-content");
        var temporary = await CreateTemporaryAsync(content);
        var expectedHash = ContentDigest.OfFile(Absolute(temporary.Path), CancellationToken.None);
        temporary.Dispose();

        var result = await _endpoint.CommitAsync(
            new CommitRequest
            {
                TemporaryPath = temporary.Path,
                TargetPath = RelativePath.Parse("a.txt"),
                RecyclePath = null,
                ExpectedLength = content.Length,
                ExpectedFullHash = expectedHash,
            },
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(EndpointErrorKind.UnsupportedCapability, result.ErrorKind);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public async Task Commit_When_Recycle_Location_Unusable_Keeps_Target_And_Reports_Classified_Error()
    {
        // 回收区根被一个普通文件占住：旧版本必须留在原处，错误必须分类。
        Directory.CreateDirectory(Path.Combine(_stateRoot, "recycle"));
        File.WriteAllText(Path.Combine(_stateRoot, "recycle", "20260101"), "not-a-directory");

        var content = Encoding.UTF8.GetBytes("new-content");
        var temporary = await CreateTemporaryAsync(content);
        var expectedHash = ContentDigest.OfFile(Absolute(temporary.Path), CancellationToken.None);
        temporary.Dispose();

        var result = await _endpoint.CommitAsync(
            new CommitRequest
            {
                TemporaryPath = temporary.Path,
                TargetPath = RelativePath.Parse("a.txt"),
                RecyclePath = Recycle("a.txt"),
                ExpectedLength = content.Length,
                ExpectedFullHash = expectedHash,
            },
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.NotEqual(EndpointErrorKind.Unknown, result.ErrorKind);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public async Task MoveToRecycle_Moves_Instead_Of_Deleting()
    {
        await _endpoint.MoveToRecycleAsync(
            RelativePath.Parse("b.txt"),
            Recycle("b.txt"),
            CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_root, "b.txt")));
        Assert.Equal("bravo", await File.ReadAllTextAsync(RecycleAbsolute("b.txt")));
    }

    [Fact]
    public async Task Delete_Removes_File()
    {
        await _endpoint.DeleteAsync(RelativePath.Parse("b.txt"), CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_root, "b.txt")));
    }

    // ---------------------------------------------------------------- 回收区原语

    [Fact]
    public async Task RecycleArea_MovesFileIntoDateOperationNameLayout()
    {
        await _endpoint.MoveToRecycleAsync(RelativePath.Parse("b.txt"), Recycle("b.txt"), CancellationToken.None);

        // <state>/recycle/<yyyyMMdd>/<OperationId>/<原名>
        Assert.False(File.Exists(Path.Combine(_root, "b.txt")));
        Assert.True(File.Exists(RecycleAbsolute("b.txt")));
        Assert.Equal("bravo", await File.ReadAllTextAsync(RecycleAbsolute("b.txt")));
    }

    [Fact]
    public async Task RecycleArea_EnumeratesEntriesWithOperationAndAge()
    {
        await _endpoint.MoveToRecycleAsync(RelativePath.Parse("b.txt"), Recycle("b.txt"), CancellationToken.None);

        var entries = new List<RecycleEntry>();
        await foreach (var entry in _endpoint.EnumerateRecycleAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        var single = Assert.Single(entries);
        Assert.Equal("op-recycle-0001", single.OperationId);
        Assert.Equal("b.txt", single.Path.OriginalName);
        Assert.Equal(EntryKind.File, single.Kind);
        Assert.Equal(5, single.Length);
    }

    [Fact]
    public async Task RecycleArea_MovesFileBackToEndpoint()
    {
        await _endpoint.MoveToRecycleAsync(RelativePath.Parse("b.txt"), Recycle("b.txt"), CancellationToken.None);

        var result = await _endpoint.MoveFromRecycleAsync(Recycle("b.txt"), RelativePath.Parse("b.txt"), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(File.Exists(Path.Combine(_root, "b.txt")));
        Assert.False(File.Exists(RecycleAbsolute("b.txt")));
    }

    [Fact]
    public async Task RecycleArea_DeleteEmptyDirectoryRefusesNonEmptyDirectory()
    {
        // “仅空目录”语义：非空目录必须被拒绝，且内容不受影响。
        Directory.CreateDirectory(Path.Combine(_root, "non-empty"));
        File.WriteAllText(Path.Combine(_root, "non-empty", "keep.txt"), "keep");

        var exception = await Assert.ThrowsAsync<EndpointException>(
            async () => await _endpoint.DeleteEmptyDirectoryAsync(RelativePath.Parse("non-empty"), CancellationToken.None));

        Assert.Equal(EndpointErrorKind.PermanentIo, exception.Kind);
        Assert.True(Directory.Exists(Path.Combine(_root, "non-empty")));
        Assert.True(File.Exists(Path.Combine(_root, "non-empty", "keep.txt")));
    }

    [Fact]
    public async Task RecycleArea_DeleteEmptyDirectoryRemovesOnlyEmptyDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_root, "truly-empty"));

        await _endpoint.DeleteEmptyDirectoryAsync(RelativePath.Parse("truly-empty"), CancellationToken.None);

        Assert.False(Directory.Exists(Path.Combine(_root, "truly-empty")));

        // 其他内容不受影响。
        Assert.True(File.Exists(Path.Combine(_root, "a.txt")));
        Assert.True(Directory.Exists(Path.Combine(_root, "sub")));
    }

    [Fact]
    public async Task RecycleArea_CreatesPlaceholderIdempotently()
    {
        await _endpoint.CreateRecyclePlaceholderAsync(Recycle("sub"), CancellationToken.None);
        await _endpoint.CreateRecyclePlaceholderAsync(Recycle("sub"), CancellationToken.None);

        Assert.True(Directory.Exists(RecycleAbsolute("sub")));

        var metadata = await _endpoint.GetRecycleMetadataAsync(Recycle("sub"), CancellationToken.None);
        Assert.NotNull(metadata);
        Assert.Equal(EntryKind.Directory, metadata!.Kind);
    }

    [Fact]
    public async Task RecycleArea_DeletesOnlyEmptyPlaceholder()
    {
        await _endpoint.CreateRecyclePlaceholderAsync(Recycle("sub"), CancellationToken.None);

        await _endpoint.DeleteRecycleEntryAsync(Recycle("sub"), CancellationToken.None);

        Assert.False(Directory.Exists(RecycleAbsolute("sub")));
    }

    [Fact]
    public void Descriptor_DeclaresEmptyDirectoryRecycleCapability()
    {
        Assert.True(_endpoint.Descriptor.Capabilities.HasFlag(EndpointCapabilities.EmptyDirectoryRecycle));
        Assert.False(string.IsNullOrEmpty(_endpoint.RecycleRootPath));
    }

    [Fact]
    public void Descriptor_Reflects_Probed_Capabilities()
    {
        var descriptor = _endpoint.Descriptor;

        Assert.Equal(EndpointKind.LocalNtfs, descriptor.Kind);
        Assert.True(descriptor.Capabilities.HasFlag(EndpointCapabilities.AtomicCreate));
        Assert.True(descriptor.Capabilities.HasFlag(EndpointCapabilities.AtomicReplace));
        Assert.False(descriptor.Capabilities.HasFlag(EndpointCapabilities.DurableFlush));
        Assert.True(descriptor.Durability.AtomicReplace);
        Assert.False(descriptor.Durability.DurableFlush);
    }

    [Fact]
    public async Task Flush_Succeeds_But_Does_Not_Claim_Durability()
    {
        await _endpoint.FlushFileAsync(RelativePath.Parse("a.txt"), CancellationToken.None);

        // Flush 成功不等于掉电持久化，端点不得声明 DurableFlush。
        Assert.False(_endpoint.Descriptor.Capabilities.HasFlag(EndpointCapabilities.DurableFlush));
    }

    // ---------------------------------------------------------------- 辅助

    private async Task<List<DirectoryEntry>> EnumerateAsync(RelativePath directory)
    {
        var entries = new List<DirectoryEntry>();
        await foreach (var entry in _endpoint.EnumerateAsync(directory, CancellationToken.None))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private async Task<TemporaryFile> CreateTemporaryAsync(byte[] content)
    {
        var temporary = await _endpoint.CreateNewTemporaryAsync(RelativePath.Parse("a.txt"), "op-1", CancellationToken.None);
        await temporary.Content.WriteAsync(content);
        await temporary.Content.FlushAsync();

        return temporary;
    }

    private string Absolute(RelativePath relative) =>
        Path.Combine(_root, relative.Value.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>回收区路径（回收区命名空间）。</summary>
    private static RecyclePath Recycle(string originalName) =>
        RecyclePath.ForOperation(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "op-recycle-0001", originalName);

    /// <summary>回收区根目录的绝对路径。</summary>
    private string RecycleRootAbsolute() => Path.Combine(_stateRoot, "recycle");

    /// <summary>回收区条目的绝对路径。</summary>
    private string RecycleAbsolute(string originalName) => Path.Combine(
        RecycleRootAbsolute(),
        "20260101",
        "op-recycle-0001",
        originalName);
}
