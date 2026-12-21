using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Engine.Recovery;

/// <summary>
/// 一次恢复判定所依据的全部证据。
///
/// 判定只允许使用这里的事实，不允许根据「操作大概做到哪一步」推断
/// （docs/experiments/08-commit-and-recovery.md 结论 6：证据不足时禁止猜测）。
/// </summary>
public sealed record RecoveryEvidence
{
    /// <summary>被恢复的操作。</summary>
    public required PendingOperation Operation { get; init; }

    /// <summary>正式目标是否存在。</summary>
    public bool TargetExists { get; init; }

    /// <summary>正式目标是不是目录。</summary>
    public bool TargetIsDirectory { get; init; }

    /// <summary>正式目标长度。</summary>
    public long TargetLength { get; init; }

    /// <summary>正式目标的最后修改时间（写基线时使用）。</summary>
    public DateTimeOffset TargetLastWriteTimeUtc { get; init; }

    /// <summary>正式目标的完整摘要。</summary>
    public string? TargetHash { get; init; }

    /// <summary>临时文件是否存在。</summary>
    public bool TempExists { get; init; }

    /// <summary>临时文件路径（journal 里有就用 journal 的，否则按命名约定找回的）。</summary>
    public RelativePath? TempPath { get; init; }

    /// <summary>临时文件长度。</summary>
    public long TempLength { get; init; }

    /// <summary>临时文件的完整摘要。</summary>
    public string? TempHash { get; init; }

    /// <summary>回收区条目是否存在。</summary>
    public bool RecycleExists { get; init; }

    /// <summary>回收区条目是不是目录占位。</summary>
    public bool RecycleIsDirectory { get; init; }

    /// <summary>回收区条目长度。</summary>
    public long RecycleLength { get; init; }

    /// <summary>回收区条目的完整摘要。</summary>
    public string? RecycleHash { get; init; }

    /// <summary>源端是否仍存在。</summary>
    public bool SourceExists { get; init; }

    /// <summary>源端是不是目录。</summary>
    public bool SourceIsDirectory { get; init; }

    /// <summary>源端长度。</summary>
    public long SourceLength { get; init; }

    /// <summary>源端的完整摘要。</summary>
    public string? SourceHash { get; init; }

    /// <summary>源端是否可访问（端点不可达时为 false，判定必须停手）。</summary>
    public bool SourceAvailable { get; init; } = true;

    /// <summary>正式目标是否就是预期新内容（行 1 的判据）。</summary>
    public bool TargetIsNewVersion { get; init; }

    /// <summary>正式目标是否仍是预期旧内容（行 2 / 行 3 的判据）。</summary>
    public bool TargetIsOldVersion { get; init; }

    /// <summary>临时文件是否完整且与预期新内容一致（行 2 的判据）。</summary>
    public bool TempMatchesExpected { get; init; }

    /// <summary>源端是否仍与预期新内容一致。</summary>
    public bool SourceMatchesExpected { get; init; }

    /// <summary>回收区里的旧版本是否与预期一致（行 5 的判据）。</summary>
    public bool RecycleMatchesOldVersion { get; init; }

    /// <summary>冲突副本路径（KeepBoth 才有）。</summary>
    public RelativePath? AlternateTargetPath { get; init; }

    /// <summary>冲突副本是否存在（KeepBoth：旧版本被改名到了那里）。</summary>
    public bool AlternateExists { get; init; }

    /// <summary>冲突副本里是不是预期旧版本。</summary>
    public bool AlternateIsOldVersion { get; init; }

    /// <summary>旧路径（搬移来源）是否存在（只有 Move 操作才有）。</summary>
    public bool MoveSourceExists { get; init; }

    /// <summary>旧路径是不是目录（只有 Move 操作才有）。</summary>
    public bool MoveSourceIsDirectory { get; init; }

    /// <summary>旧路径的完整摘要（只有 Move 操作才有）。</summary>
    public string? MoveSourceHash { get; init; }
}

/// <summary>
/// 证据采集器：把文件系统与 journal 的事实收拢成 <see cref="RecoveryEvidence"/>。
/// </summary>
public static class RecoveryEvidenceCollector
{
    /// <summary>
    /// 采集一次判定的全部证据。
    ///
    /// 端点不可达时抛 <see cref="EndpointException"/>（EndpointUnavailable），
    /// 由调用方按「暂时性失败」处理：不得据此做任何删除或提交。
    /// </summary>
    public static async Task<RecoveryEvidence> CollectAsync(
        PendingOperation operation,
        IFileSystemEndpoint target,
        IFileSystemEndpoint source,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);

        var operationId = operation.OperationId;

        // 1. 正式目标。
        var targetMeta = await target.GetMetadataAsync(operation.Path, ct).ConfigureAwait(false);
        var targetHash = targetMeta is { Kind: EntryKind.File }
            ? await HashAsync(target, operation.Path, ct).ConfigureAwait(false)
            : null;

        // 2. 临时文件：journal 里没有 TempCreated 记录时按命名约定在目标同目录里找。
        var tempPath = operation.TempPath;
        if (tempPath is null)
        {
            tempPath = await LocateTemporaryAsync(target, operation, ct).ConfigureAwait(false);
        }

        long tempLength = 0;
        string? tempHash = null;
        var tempExists = false;

        if (tempPath is not null)
        {
            var tempMeta = await target.GetMetadataAsync(tempPath.Value, ct).ConfigureAwait(false);
            if (tempMeta is { Kind: EntryKind.File })
            {
                tempExists = true;
                tempLength = tempMeta.Length;
                tempHash = await HashAsync(target, tempPath.Value, ct).ConfigureAwait(false);
            }
        }

        // 3. 回收区旧版本。
        var recycleExists = false;
        var recycleIsDirectory = false;
        long recycleLength = 0;
        string? recycleHash = null;

        if (operation.RecyclePath is { } recycle)
        {
            var recycleMeta = await target.GetRecycleMetadataAsync(recycle, ct).ConfigureAwait(false);
            if (recycleMeta is not null)
            {
                recycleExists = true;
                recycleIsDirectory = recycleMeta.Kind == EntryKind.Directory;
                recycleLength = recycleMeta.Length;

                if (!recycleIsDirectory)
                {
                    recycleHash = await HashRecycleAsync(target, recycle, ct).ConfigureAwait(false);
                }
            }
        }

        // 4. 源端。
        var sourceExists = false;
        var sourceIsDirectory = false;
        long sourceLength = 0;
        string? sourceHash = null;

        var sourceMeta = await source.GetMetadataAsync(operation.Path, ct).ConfigureAwait(false);
        if (sourceMeta is not null)
        {
            sourceExists = true;
            sourceIsDirectory = sourceMeta.Kind == EntryKind.Directory;
            sourceLength = sourceMeta.Length;

            if (!sourceIsDirectory)
            {
                sourceHash = await HashAsync(source, operation.Path, ct).ConfigureAwait(false);
            }
        }

        // 5. 冲突副本（KeepBoth：旧版本被改名到了那里）。
        var alternateExists = false;
        var alternateIsOldVersion = false;

        if (operation.AlternateTargetPath is { } alternatePath)
        {
            var alternateMeta = await target.GetMetadataAsync(alternatePath, ct).ConfigureAwait(false);
            if (alternateMeta is { Kind: EntryKind.File })
            {
                alternateExists = true;
                var alternateHash = await HashAsync(target, alternatePath, ct).ConfigureAwait(false);
                alternateIsOldVersion = operation.ExpectedTargetHash is { Length: > 0 } expectedOld
                    && ContentDigest.Matches(expectedOld, alternateHash);
            }
        }

        // 6. 旧路径（只有 Move 操作才有）：恢复判定靠它区分「搬成了没有」。
        var moveSourceExists = false;
        var moveSourceIsDirectory = false;
        string? moveSourceHash = null;

        if (operation.MoveSourcePath is { } moveSource)
        {
            var moveSourceMeta = await target.GetMetadataAsync(moveSource, ct).ConfigureAwait(false);
            moveSourceExists = moveSourceMeta is not null;
            moveSourceIsDirectory = moveSourceMeta?.Kind == EntryKind.Directory;

            if (moveSourceExists && !moveSourceIsDirectory)
            {
                moveSourceHash = await HashAsync(target, moveSource, ct).ConfigureAwait(false);
            }
        }

        var expectedHash = operation.ExpectedHash;

        return new RecoveryEvidence
        {
            Operation = operation,
            TargetExists = targetMeta is not null,
            TargetIsDirectory = targetMeta?.Kind == EntryKind.Directory,
            TargetLength = targetMeta?.Length ?? 0,
            TargetLastWriteTimeUtc = targetMeta?.LastWriteTimeUtc ?? DateTimeOffset.UtcNow,
            TargetHash = targetHash,
            TempExists = tempExists,
            TempPath = tempPath,
            TempLength = tempLength,
            TempHash = tempHash,
            RecycleExists = recycleExists,
            RecycleIsDirectory = recycleIsDirectory,
            RecycleLength = recycleLength,
            RecycleHash = recycleHash,
            SourceExists = sourceExists,
            SourceIsDirectory = sourceIsDirectory,
            SourceLength = sourceLength,
            SourceHash = sourceHash,
            TargetIsNewVersion = targetHash is not null
                && expectedHash is { Length: > 0 }
                && ContentDigest.Matches(expectedHash, targetHash),
            TargetIsOldVersion = targetHash is not null
                && operation.ExpectedTargetHash is { Length: > 0 } oldHash
                && ContentDigest.Matches(oldHash, targetHash),
            TempMatchesExpected = tempExists
                && tempHash is not null
                && expectedHash is { Length: > 0 }
                && tempLength == operation.ExpectedLength
                && ContentDigest.Matches(expectedHash, tempHash),
            SourceMatchesExpected = sourceExists
                && sourceHash is not null
                && expectedHash is { Length: > 0 }
                && sourceLength == operation.ExpectedLength
                && ContentDigest.Matches(expectedHash, sourceHash),
            RecycleMatchesOldVersion = recycleExists
                && !recycleIsDirectory
                && (operation.ExpectedTargetHash is { Length: > 0 } recycleOldHash
                    ? recycleHash is not null && ContentDigest.Matches(recycleOldHash, recycleHash)
                    : operation.ExpectedTargetLength > 0 && recycleLength == operation.ExpectedTargetLength),
            AlternateTargetPath = operation.AlternateTargetPath,
            AlternateExists = alternateExists,
            AlternateIsOldVersion = alternateIsOldVersion,
            MoveSourceExists = moveSourceExists,
            MoveSourceIsDirectory = moveSourceIsDirectory,
            MoveSourceHash = moveSourceHash,
        };
    }

    /// <summary>
    /// 按临时文件命名约定在目标同目录里找回临时文件。
    ///
    /// 用途：journal 的 TempCreated 记录被尾部半写截断时，仍能凭操作编号定位临时文件，
    /// 从而继续判定「临时文件完整 / 不完整」（规范 §5 第 2、3 行）。
    /// </summary>
    private static async Task<RelativePath?> LocateTemporaryAsync(
        IFileSystemEndpoint target,
        PendingOperation operation,
        CancellationToken ct)
    {
        try
        {
            await foreach (var entry in target.EnumerateAsync(operation.Path.Parent, ct).ConfigureAwait(false))
            {
                if (entry.Kind != EntryKind.File)
                {
                    continue;
                }

                if (TemporaryFileNaming.TryParse(entry.Path.Name, out _, out var operationId)
                    && string.Equals(operationId, operation.OperationId, StringComparison.Ordinal))
                {
                    return entry.Path;
                }
            }
        }
        catch (EndpointException ex) when (ex.Kind == EndpointErrorKind.NotFound)
        {
            // 目标目录不存在：没有临时文件。
        }

        return null;
    }

    private static async Task<string> HashAsync(
        IFileSystemEndpoint endpoint,
        RelativePath path,
        CancellationToken ct)
    {
        await using var stream = await endpoint.OpenReadAsync(path, ct).ConfigureAwait(false);
        return ContentDigest.OfStream(stream, ct);
    }

    private static async Task<string> HashRecycleAsync(
        IFileSystemEndpoint endpoint,
        RecyclePath recyclePath,
        CancellationToken ct)
    {
        await using var stream = await endpoint.OpenRecycleReadAsync(recyclePath, ct).ConfigureAwait(false);
        return ContentDigest.OfStream(stream, ct);
    }
}
