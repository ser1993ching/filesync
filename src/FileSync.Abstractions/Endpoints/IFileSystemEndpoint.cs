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
    ///
    /// 枚举结果包含本工具创建的临时文件（临时文件与目标同目录）。
    /// 调用方必须用 TemporaryFileNaming 过滤后再当作用户文件。
    /// </summary>
    IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct);

    ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct);

    /// <summary>幂等创建目录；已存在目录视为成功，文件同路径必须报类型冲突。</summary>
    ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct);

    ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct);

    /// <summary>
    /// 在目标同目录创建临时文件，用于写入后原子提交。
    ///
    /// 临时文件名遵循 TemporaryFileNaming 约定；路径由返回的句柄给出，
    /// 调用方不需要知道端点如何生成它。operationId 标识本次尝试，
    /// 同一 operationId 的残留临时文件会被替换。
    ///
    /// 提交前必须释放返回的句柄：改名之后句柄仍指向正式路径上的文件。
    /// </summary>
    ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct);

    ValueTask FlushFileAsync(RelativePath path, CancellationToken ct);

    ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct);

    /// <summary>
    /// 把源文件移动到目标位置（同一端点内）。
    ///
    /// replaceExisting 为 true 表示允许覆盖已存在的目标：
    /// 只有端点具备原子替换能力时才真正覆盖，否则目标已存在时返回失败，
    /// 绝不静默覆盖别人刚写入的文件。
    /// </summary>
    ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct);

    /// <summary>移动到受控回收区，而不是直接删除。</summary>
    ValueTask MoveToRecycleAsync(RelativePath source, RelativePath recyclePath, CancellationToken ct);

    ValueTask DeleteAsync(RelativePath path, CancellationToken ct);
}
