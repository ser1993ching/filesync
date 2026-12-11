using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 文件系统端点契约（v3 NAS 适配层 §3）。
/// Core 只依赖本接口，不依赖 Windows API、SMB 细节或 UI。
/// </summary>
public interface IFileSystemEndpoint
{
    EndpointDescriptor Descriptor { get; }

    ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct);

    /// <summary>
    /// 流式枚举指定目录的直接子项。不保证排序；不得一次性物化整棵树。
    /// </summary>
    IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct);

    ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct);

    ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct);

    /// <summary>在目标同目录创建临时文件，用于写入后原子提交。</summary>
    ValueTask<Stream> CreateNewTemporaryAsync(RelativePath path, CancellationToken ct);

    ValueTask FlushFileAsync(RelativePath path, CancellationToken ct);

    ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct);

    /// <summary>移动到受控回收区，而不是直接删除。</summary>
    ValueTask MoveToRecycleAsync(RelativePath source, RelativePath recyclePath, CancellationToken ct);

    ValueTask DeleteAsync(RelativePath path, CancellationToken ct);
}
