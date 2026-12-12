using FileSync.Abstractions.Content;
using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 文件提交协议（v3 文件操作事务与崩溃恢复 §3 复制提交协议、§4.1 覆盖协议，
/// 顺序由阶段 0 实验八在本地 NTFS、NTFS 降级协议与 Samba 三种环境上验证过）。
///
/// 固定顺序：
/// 1. 复核临时文件：长度与完整摘要必须与预期一致，否则拒绝提交；
/// 2. 复核目标身份：目标已被外部改动时停止，不覆盖；
/// 3. 旧版本先移入回收区（移动，不是删除）；
/// 4. 提交：由端点按能力分支（原子替换 / 不覆盖改名），本地 NTFS 的结论不得外推到 NAS；
/// 5. 提交后复核正式路径的长度与摘要。
///
/// 第 4 步失败时，若正式路径此刻为空，把回收区里的旧版本搬回去，绝不留空目标
/// （实验八结论 5）；正式路径已被他人占用时不得覆盖，旧版本留在回收区等待人工处理。
/// </summary>
public static class CommitProtocol
{
    /// <summary>按协议执行一次提交。</summary>
    public static async ValueTask<CommitResult> ExecuteAsync(
        IFileSystemEndpoint endpoint,
        CommitRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            // 1. 复核临时文件。
            var temporary = await endpoint.GetMetadataAsync(request.TemporaryPath, ct).ConfigureAwait(false);
            if (temporary is null)
            {
                return Failed(EndpointErrorKind.NotFound, $"临时文件不存在: {request.TemporaryPath}", request);
            }

            if (temporary.Length != request.ExpectedLength)
            {
                return Failed(
                    EndpointErrorKind.PermanentIo,
                    $"临时文件长度 {temporary.Length} 与预期 {request.ExpectedLength} 不一致，拒绝提交。",
                    request);
            }

            await using (var stream = await endpoint.OpenReadAsync(request.TemporaryPath, ct).ConfigureAwait(false))
            {
                var digest = ContentDigest.OfStream(stream, ct);
                if (!ContentDigest.Matches(request.ExpectedFullHash, digest))
                {
                    return Failed(EndpointErrorKind.PermanentIo, "临时文件摘要与预期不一致，拒绝提交。", request);
                }
            }

            // 2. 复核目标身份：计划生成后被外部改动时停止。
            var target = await endpoint.GetMetadataAsync(request.TargetPath, ct).ConfigureAwait(false);
            if (target is not null
                && request.ExpectedExistingFileId is { Length: > 0 } expectedId
                && target.FileId is { Length: > 0 } currentId
                && !string.Equals(currentId, expectedId, StringComparison.Ordinal))
            {
                return Failed(EndpointErrorKind.PermanentIo, "目标已被外部程序修改，拒绝覆盖。", request);
            }

            // 3. 旧版本先移入回收区（移动，不是删除）。
            var oldVersionMoved = false;
            if (target is not null)
            {
                if (request.RecyclePath is not { } recycle)
                {
                    return Failed(
                        EndpointErrorKind.UnsupportedCapability,
                        "目标已存在但未提供旧版本的回收位置，拒绝覆盖。",
                        request);
                }

                try
                {
                    await endpoint.MoveToRecycleAsync(request.TargetPath, recycle, ct).ConfigureAwait(false);
                }
                catch (EndpointException ex)
                {
                    return Failed(ex.Kind, $"旧版本移入回收区失败: {ex.Message}", request);
                }

                oldVersionMoved = true;
            }

            // 4. 提交：端点按自身能力档案决定走原子替换还是不覆盖改名。
            var move = await endpoint
                .MoveAsync(request.TemporaryPath, request.TargetPath, replaceExisting: true, ct)
                .ConfigureAwait(false);

            if (!move.Succeeded)
            {
                var restored = false;
                if (oldVersionMoved && request.RecyclePath is { } recyclePath)
                {
                    restored = await TryRestoreAsync(endpoint, recyclePath, request.TargetPath, ct).ConfigureAwait(false);
                }

                var note = restored
                    ? "；已把旧版本搬回正式路径。"
                    : oldVersionMoved ? "；旧版本保留在回收区。" : string.Empty;

                return Failed(
                    move.ErrorKind ?? EndpointErrorKind.PermanentIo,
                    (move.ErrorMessage ?? "提交失败。") + note,
                    request) with\n                {\n                    RestoredOldVersion = restored,\n                };
            }

            // 5. 提交后复核：正式路径必须是预期内容。
            var committed = await endpoint.GetMetadataAsync(request.TargetPath, ct).ConfigureAwait(false);
            if (committed is null || committed.Length != request.ExpectedLength)
            {
                return Failed(EndpointErrorKind.PermanentIo, "提交后目标长度与预期不一致。", request);
            }

            await using (var stream = await endpoint.OpenReadAsync(request.TargetPath, ct).ConfigureAwait(false))
            {
                var digest = ContentDigest.OfStream(stream, ct);
                if (!ContentDigest.Matches(request.ExpectedFullHash, digest))
                {
                    return Failed(EndpointErrorKind.PermanentIo, "提交后目标摘要与预期不一致。", request);
                }
            }

            return new CommitResult
            {
                Succeeded = true,
                FileId = committed.FileId,
                CommittedAtUtc = DateTimeOffset.UtcNow,
                UsedAtomicReplace = move.UsedAtomicReplace,
            };
        }
        catch (EndpointException ex)
        {
            return Failed(ex.Kind, ex.Message, request);
        }
    }

    /// <summary>
    /// 提交失败后把旧版本从回收区搬回正式路径。
    /// 正式路径已被他人占用时不搬回（不得覆盖别人的文件），返回 false。
    /// </summary>
    private static async ValueTask<bool> TryRestoreAsync(
        IFileSystemEndpoint endpoint,
        RelativePath recyclePath,
        RelativePath targetPath,
        CancellationToken ct)
    {
        try
        {
            var current = await endpoint.GetMetadataAsync(targetPath, ct).ConfigureAwait(false);
            if (current is not null)
            {
                return false;
            }

            var moved = await endpoint.MoveAsync(recyclePath, targetPath, replaceExisting: false, ct).ConfigureAwait(false);
            return moved.Succeeded;
        }
        catch (EndpointException)
        {
            return false;
        }
    }

    private static CommitResult Failed(EndpointErrorKind kind, string message, CommitRequest request) => new()
    {
        Succeeded = false,
        FileId = null,
        CommittedAtUtc = DateTimeOffset.UtcNow,
        UsedAtomicReplace = false,
        ErrorKind = kind,
        ErrorMessage = message + $"（目标 {request.TargetPath}）",
    };
}
