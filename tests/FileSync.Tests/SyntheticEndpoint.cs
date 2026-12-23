using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 合成端点：按需生成固定形状的目录树，不在内存里保存任何条目。
///
/// 用途：测量扫描器自身的内存行为（v3 低内存存储与扫描架构 §6 验收重点第 1 条：
/// 文件数增长时内存不按文件数线性增长）。真实端点或假端点自身会持有全部条目，
/// 会污染测量结果。
/// </summary>
public sealed class SyntheticEndpoint : IFileSystemEndpoint
{
    private readonly int _directoryCount;
    private readonly int _filesPerDirectory;

    public SyntheticEndpoint(int directoryCount, int filesPerDirectory)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(directoryCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(filesPerDirectory, 0);

        _directoryCount = directoryCount;
        _filesPerDirectory = filesPerDirectory;

        Descriptor = new EndpointDescriptor
        {
            EndpointId = "synthetic",
            Kind = EndpointKind.InMemory,
            OriginalRootPath = "/synthetic",
            CanonicalRootPath = "/synthetic",
            FileSystemType = "Synthetic",
            RootIdentity = "synthetic-root",
            Comparison = PathComparisonRules.WindowsNtfs,
            Timestamps = new TimestampSemantics(TimestampPrecision.Millisecond, true, false),
            Capabilities = EndpointCapabilities.AtomicCreate | EndpointCapabilities.SameDirectoryRename,
            ProbedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>目录总数（含根目录下的目录）。</summary>
    public int TotalFiles => _directoryCount * _filesPerDirectory;

    public EndpointDescriptor Descriptor { get; }

    public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => ValueTask.FromResult(new EndpointProbeResult
    {
        IsReachable = true,
        Descriptor = Descriptor,
        ProbedAtUtc = DateTimeOffset.UtcNow,
    });

    public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
        RelativePath directory,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (directory.IsRoot)
        {
            for (var i = 0; i < _directoryCount; i++)
            {
                ct.ThrowIfCancellationRequested();

                yield return new DirectoryEntry
                {
                    Path = RelativePath.Parse($"d{i:D4}"),
                    Kind = EntryKind.Directory,
                    Length = 0,
                    LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
                    Attributes = FileAttributes.Directory,
                };

                await Task.CompletedTask;
            }

            yield break;
        }

        for (var i = 0; i < _filesPerDirectory; i++)
        {
            ct.ThrowIfCancellationRequested();

            yield return new DirectoryEntry
            {
                Path = directory.Combine($"f{i:D5}.txt"),
                Kind = EntryKind.File,
                Length = 1024,
                LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
                Attributes = FileAttributes.Normal,
            };

            await Task.CompletedTask;
        }
    }

    public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();

    public string QuarantineRootPath => string.Empty;

    public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
        throw new NotSupportedException();

    public string RecycleRootPath => string.Empty;

    public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) =>
        throw new NotSupportedException();
}
