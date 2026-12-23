using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 端点装饰器：默认全量委托，子类只覆盖需要伪造的部分。
///
/// 测试里经常需要「真实文件系统行为 + 伪造某一条声明」——例如让一个本地端点
/// 自称是 SMB/UNC（<see cref="RemoteKindEndpoint"/>），或者让某个目录枚举失败。
/// 手写 20 多个成员既啰嗦又容易漏，这里统一委托一次。
/// </summary>
internal class DelegatingEndpoint(IFileSystemEndpoint inner) : IFileSystemEndpoint
{
    protected IFileSystemEndpoint Inner { get; } = inner;

    public virtual EndpointDescriptor Descriptor => Inner.Descriptor;

    public virtual string RecycleRootPath => Inner.RecycleRootPath;

    public virtual string QuarantineRootPath => Inner.QuarantineRootPath;

    public virtual ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => Inner.ProbeAsync(ct);

    public virtual IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct) =>
        Inner.EnumerateAsync(directory, ct);

    public virtual ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
        Inner.GetMetadataAsync(path, ct);

    public virtual ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
        Inner.CreateDirectoryAsync(path, ct);

    public virtual ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) =>
        Inner.OpenReadAsync(path, ct);

    public virtual ValueTask<TemporaryFile> CreateNewTemporaryAsync(
        RelativePath targetPath,
        string operationId,
        CancellationToken ct) => Inner.CreateNewTemporaryAsync(targetPath, operationId, ct);

    public virtual ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => Inner.FlushFileAsync(path, ct);

    public virtual ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
        Inner.CommitAsync(request, ct);

    public virtual ValueTask<MoveResult> MoveDirectoryAsync(
        RelativePath source,
        RelativePath target,
        CancellationToken ct) => Inner.MoveDirectoryAsync(source, target, ct);

    public virtual ValueTask<MoveResult> MoveAsync(
        RelativePath source,
        RelativePath target,
        bool replaceExisting,
        CancellationToken ct) => Inner.MoveAsync(source, target, replaceExisting, ct);

    public virtual ValueTask<MoveResult> MoveToRecycleAsync(
        RelativePath source,
        RecyclePath recyclePath,
        CancellationToken ct) => Inner.MoveToRecycleAsync(source, recyclePath, ct);

    public virtual ValueTask<MoveResult> MoveFromRecycleAsync(
        RecyclePath recyclePath,
        RelativePath target,
        CancellationToken ct) => Inner.MoveFromRecycleAsync(recyclePath, target, ct);

    public virtual ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
        Inner.GetRecycleMetadataAsync(recyclePath, ct);

    public virtual ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
        Inner.OpenRecycleReadAsync(recyclePath, ct);

    public virtual ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
        Inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

    public virtual ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
        Inner.DeleteEmptyDirectoryAsync(path, ct);

    public virtual ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
        Inner.DeleteRecycleEntryAsync(recyclePath, ct);

    public virtual ValueTask<MoveResult> MoveToQuarantineAsync(
        RelativePath source,
        QuarantinePath quarantinePath,
        CancellationToken ct) => Inner.MoveToQuarantineAsync(source, quarantinePath, ct);

    public virtual ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
        Inner.GetUsageStateAsync(path, ct);

    public virtual IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
        Inner.EnumerateRecycleAsync(ct);

    public virtual ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => Inner.DeleteAsync(path, ct);

    public virtual string? GetRecycleRootPath() => Inner.RecycleRootPath;
}

/// <summary>
/// 把本地端点声明成 SMB/UNC。
///
/// 用途：验证「远端枚举成功但为空」这类保护。该保护只对远端成立
/// （本地卷看不见数据时枚举会失败、不会伪装成空），因此需要让被测端点
/// 在行为上仍是真实文件系统、只在能力声明上自称远端。
/// </summary>
internal sealed class RemoteKindEndpoint(IFileSystemEndpoint inner) : DelegatingEndpoint(inner)
{
    public override EndpointDescriptor Descriptor => Inner.Descriptor with
    {
        Kind = EndpointKind.SmbUnc,
    };
}
