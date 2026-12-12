using System.Text.Json;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.State;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Index;

namespace FileSync.Engine.Plan;

/// <summary>执行器配置。</summary>
public sealed record ExecutionOptions
{
    /// <summary>复制缓冲大小（固定大小，禁止整文件进内存）。</summary>
    public int CopyBufferSize { get; init; } = ContentDigest.BufferSize;

    /// <summary>回收区目录名。</summary>
    public string TrashDirectoryName { get; init; } = ReservedPaths.TrashDirectoryName;

    /// <summary>回收区里是否按任务隔离。</summary>
    public bool IsolateRecycleByTask { get; init; } = true;
}

/// <summary>单个计划项的执行结果。</summary>
public sealed record ExecutionItemResult
{
    public required SyncPlanItem Item { get; init; }

    public required bool Succeeded { get; init; }

    public required EndpointErrorKind? ErrorKind { get; init; }

    public required string? ErrorMessage { get; init; }

    public required RetryClass RetryClass { get; init; }

    /// <summary>执行成功后对基线产生的变更（墓碑或新指纹）。</summary>
    public ScanEntry? BaseEntry { get; init; }
}

/// <summary>一次执行的结果汇总。</summary>
public sealed record ExecutionSummary
{
    public required int TotalCount { get; init; }

    public required int SucceededCount { get; init; }

    public required int FailedCount { get; init; }

    public required int SkippedCount { get; init; }

    /// <summary>失败路径（有界）。</summary>
    public required IReadOnlyList<string> FailedPaths { get; init; }

    /// <summary>基线是否已推进。</summary>
    public required bool BaseAdvanced { get; init; }
}

/// <summary>写入 journal 的操作载荷。</summary>
public sealed record OperationJournalPayload
{
    /// <summary>动作类型（Copy / CreateDirectory / DeleteDirectory …），恢复器据此区分目录操作。</summary>
    public string Action { get; init; } = string.Empty;

    public required string OperationId { get; init; }

    public required string Path { get; init; }

    public string? TempPath { get; init; }

    public string? ExpectedHash { get; init; }

    public long ExpectedLength { get; init; }

    public string? RecyclePath { get; init; }

    public string Side { get; init; } = "b";
}

/// <summary>
/// 事务执行器（v3 文件操作事务与崩溃恢复 §2、§3、§4；实验八的落地决策）。
///
/// 固定顺序（每一步**先落 journal 再动作**）：
/// Prepared → 复核源/目标 → TempCreated → Copying → TempFlushed → Verified
/// → CommitIntent → 提交（目标旧版本先入回收区）→ TargetCommitted → Completed → BaselineUpdated。
///
/// 关键约束：
/// 1. 覆盖不是 CopyFile(overwrite)：旧目标必须先移入回收区（实验八结论 1）；
/// 2. 临时文件不完整时绝不提交（结论 2）；
/// 3. Base 只在正式路径确实是预期新内容时推进（结论 3）；
/// 4. 所有 I/O 异常统一分类，不得压成「文件不存在」。
/// </summary>
public sealed class Executor
{
    private const int MaxReportedFailures = 256;

    private static readonly JsonSerializerOptions PayloadJson = new() { WriteIndented = false };

    private readonly ExecutionOptions _options;

    public Executor(ExecutionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// 执行一个计划文件。执行结果与基线变更流式落盘，内存占用与计划规模无关。
    /// </summary>
    public async Task<ExecutionSummary> ExecuteAsync(
        SyncTask task,
        string planPath,
        IStateStore journal,
        BaseStore? baseStore,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrEmpty(planPath);
        ArgumentNullException.ThrowIfNull(journal);

        var failures = new List<string>();
        var total = 0;
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        // 基线变更按路径顺序写入临时索引（计划本身就是路径有序的）。
        var changesPath = planPath + ".base-changes";
        var changesWriter = new ScanIndexWriter(changesPath, Guid.NewGuid(), "base-changes");

        try
        {
            using var reader = PlanReader.Open(planPath);

            await foreach (var item in reader.ReadItemsAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                total++;

                var result = await ExecuteItemAsync(item, task, journal, ct).ConfigureAwait(false);

                if (result.Succeeded)
                {
                    succeeded++;

                    if (result.BaseEntry is { } baseEntry)
                    {
                        await changesWriter.WriteAsync(baseEntry, ct).ConfigureAwait(false);
                    }
                }
                else if (result.RetryClass == RetryClass.RequiresRescan)
                {
                    skipped++;
                }
                else
                {
                    failed++;
                    if (failures.Count < MaxReportedFailures)
                    {
                        failures.Add(item.RelativePath.Value);
                    }
                }
            }

            await changesWriter.CompleteAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            changesWriter.Dispose();
            throw;
        }

        // 基线推进：先落 journal（已在各项里记录），再合并发布。
        var baseAdvanced = false;
        try
        {
            if (baseStore is not null && changesWriter.EntryCount > 0)
            {
                using var changeReader = ScanIndexReader.Open(changesPath, nameComparison: StringComparison.OrdinalIgnoreCase);
                await baseStore.WriteAsync(changeReader.ReadEntriesAsync(ct), ct).ConfigureAwait(false);
                baseAdvanced = true;
            }

            return new ExecutionSummary
            {
                TotalCount = total,
                SucceededCount = succeeded,
                FailedCount = failed,
                SkippedCount = skipped,
                FailedPaths = failures,
                BaseAdvanced = baseAdvanced,
            };
        }
        finally
        {
            changesWriter.Dispose();
            SafeDeleteLocalFile(changesPath);
        }
    }

    // ---------------------------------------------------------------- 单项执行

    private async Task<ExecutionItemResult> ExecuteItemAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        try
        {
            return item.Action switch
            {
                SyncAction.Copy => await ExecuteCopyAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.KeepBoth => await ExecuteKeepBothAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.DeleteToRecycle => await ExecuteDeleteAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.AdoptBase => await ExecuteAdoptBaseAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.RemoveBase => await ExecuteRemoveBaseAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.CreateDirectory => await ExecuteCreateDirectoryAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.DeleteDirectory => await ExecuteDeleteDirectoryAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.RemoveDirectoryBase => await ExecuteRemoveDirectoryBaseAsync(item, task, journal, ct).ConfigureAwait(false),
                _ => Skipped(item, "不支持的动作"),
            };
        }
        catch (EndpointException ex)
        {
            // 端点错误已经带结构化分类，直接采用。
            return Failed(item, ex.Kind, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 其余 I/O 异常统一走 Windows 分类器（Win32 错误码 → 端点错误类别）。
            var kind = WindowsErrorClassifier.Classify(ex);
            return Failed(item, kind, ex.Message);
        }
    }

    private async Task<ExecutionItemResult> ExecuteCopyAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var source = item.Direction == PlanDirection.ToB ? task.EndpointA : task.EndpointB;
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var targetPath = item.AlternateTargetPath ?? item.RelativePath;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        // 1. Prepared：先把意图落 journal。
        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, targetPath, side, null, ct)
            .ConfigureAwait(false);

        // 2. 复核源端：执行前必须重新验证计划项的源条件。
        var sourceMeta = await source.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (sourceMeta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"源端已不存在：{item.RelativePath}");
        }

        if (item.ExpectedLength > 0 && sourceMeta.Length != item.ExpectedLength)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"源端长度已变化（计划 {item.ExpectedLength}，实际 {sourceMeta.Length}）。");
        }

        // 3. 复核目标端：目标状态与计划不符时停止（不得按旧计划覆盖）。
        var targetMeta = await target.GetMetadataAsync(targetPath, ct).ConfigureAwait(false);
        var targetError = await ValidateTargetPreconditionAsync(item, target, targetPath, targetMeta, ct)
            .ConfigureAwait(false);
        if (targetError is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, targetError);
        }

        var commit = await CopyAndCommitAsync(item, task, journal, source, target, sourceMeta, targetPath, side, ct)
            .ConfigureAwait(false);

        return commit;
    }

    /// <summary>
    /// 复制 + 提交：写临时文件 → Flush → 校验 → 提交（实验八验证过的顺序）。
    /// </summary>
    private async Task<ExecutionItemResult> CopyAndCommitAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        IFileSystemEndpoint source,
        IFileSystemEndpoint target,
        FileMetadata sourceMeta,
        RelativePath targetPath,
        string side,
        CancellationToken ct)
    {
        // 4. 临时文件：与目标同目录，唯一名称，不覆盖既有文件。
        TemporaryFile temporary;
        try
        {
            temporary = await target.CreateNewTemporaryAsync(targetPath, item.OperationId, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            return Failed(item, ex.Kind, $"创建临时文件失败：{ex.Message}");
        }

        await AppendAsync(journal, StateRecordType.OperationTempCreated, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);

        long copied;
        try
        {
            // 5. 流式复制：固定缓冲，禁止整文件进内存。
            await AppendAsync(journal, StateRecordType.OperationCopying, task.TaskId, item, targetPath, side, temporary.Path, ct)
                .ConfigureAwait(false);

            await using var input = await source.OpenReadAsync(item.RelativePath, ct).ConfigureAwait(false);
            copied = await CopyAsync(input, temporary.Content, ct).ConfigureAwait(false);

            await temporary.Content.FlushAsync(ct).ConfigureAwait(false);
            await target.FlushFileAsync(temporary.Path, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            await SafeDeleteAsync(target, temporary.Path, ct).ConfigureAwait(false);
            return Failed(item, ex.Kind, $"复制失败：{ex.Message}");
        }
        finally
        {
            // 提交前必须释放写入句柄：改名之后句柄仍指向正式路径上的文件，
            // 别的程序再以独占方式打开它就会失败（里程碑 1-1 查出的真实缺陷）。
            temporary.Dispose();
        }

        // 6. TempFlushed。
        await AppendAsync(journal, StateRecordType.OperationTempFlushed, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);

        // 7. 复核源端仍与开始时一致：不稳定就丢弃临时文件。
        var sourceAfter = await source.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (sourceAfter is null
            || sourceAfter.Length != sourceMeta.Length
            || sourceAfter.LastWriteTimeUtc != sourceMeta.LastWriteTimeUtc)
        {
            await SafeDeleteAsync(target, temporary.Path, ct).ConfigureAwait(false);
            return Failed(item, EndpointErrorKind.PermanentIo, "源端在复制过程中发生变化，临时文件已丢弃。");
        }

        // 8. 校验临时文件：长度与完整摘要必须与预期一致。
        string digest;
        try
        {
            await using var stream = await target.OpenReadAsync(temporary.Path, ct).ConfigureAwait(false);
            digest = ContentDigest.OfStream(stream, ct);
        }
        catch (EndpointException ex)
        {
            await SafeDeleteAsync(target, temporary.Path, ct).ConfigureAwait(false);
            return Failed(item, ex.Kind, $"校验临时文件失败：{ex.Message}");
        }

        var expectedHash = item.ExpectedSourceFingerprint?.Value;
        if (expectedHash is { Length: > 0 } && !ContentDigest.Matches(expectedHash, digest))
        {
            await SafeDeleteAsync(target, temporary.Path, ct).ConfigureAwait(false);
            return Failed(item, EndpointErrorKind.PermanentIo, "临时文件摘要与预期不一致，拒绝提交。");
        }

        if (item.ExpectedLength > 0 && copied != item.ExpectedLength)
        {
            await SafeDeleteAsync(target, temporary.Path, ct).ConfigureAwait(false);
            return Failed(item, EndpointErrorKind.PermanentIo, $"临时文件长度 {copied} 与预期 {item.ExpectedLength} 不一致，拒绝提交。");
        }

        // 9. Verified。
        await AppendAsync(journal, StateRecordType.OperationVerified, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);

        // 10. CommitIntent：提交意图必须先落 journal。
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);

        // 11. 提交：旧版本先入回收区（CommitProtocol 内部实现四步覆盖协议）。
        var recyclePath = item.RecyclePath ?? RecyclePathOf(item.RelativePath, task.TaskId);
        var commitResult = await target.CommitAsync(new CommitRequest
        {
            TemporaryPath = temporary.Path,
            TargetPath = targetPath,
            ExpectedExistingFileId = item.ExpectedTargetFileId,
            RecyclePath = recyclePath,
            ExpectedLength = copied,
            ExpectedFullHash = digest,
        }, ct).ConfigureAwait(false);

        if (!commitResult.Succeeded)
        {
            await AppendAsync(journal, StateRecordType.OperationFailed, task.TaskId, item, targetPath, side, temporary.Path, ct)
                .ConfigureAwait(false);

            return Failed(item, commitResult.ErrorKind ?? EndpointErrorKind.PermanentIo, commitResult.ErrorMessage ?? "提交失败。");
        }

        // 12. TargetCommitted → Completed。
        await AppendAsync(journal, StateRecordType.OperationTargetCommitted, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);
        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);

        // 13. 基线推进：只在正式路径确实是预期新内容时推进。
        var baseEntry = new ScanEntry
        {
            Path = item.RelativePath,
            Kind = EntryKind.File,
            Length = copied,
            LastWriteTimeUtc = sourceAfter.LastWriteTimeUtc,
            Attributes = sourceAfter.Attributes,
            FileId = commitResult.FileId ?? sourceAfter.FileId,
            FullHash = digest,
            LastOperationId = item.OperationId,
        };

        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, task.TaskId, item, targetPath, side, temporary.Path, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = baseEntry,
        };
    }

    /// <summary>
    /// KeepBoth：目标端的旧文件先改名为冲突副本，再把源端内容写到正式路径。
    /// 两个版本都保留（规范 §5 KeepBoth 语义）。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteKeepBothAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        if (item.AlternateTargetPath is null)
        {
            return Skipped(item, "KeepBoth 缺少冲突副本目标路径。");
        }

        var source = item.Direction == PlanDirection.ToB ? task.EndpointA : task.EndpointB;
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var sourceMeta = await source.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (sourceMeta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"源端已不存在：{item.RelativePath}");
        }

        var conflictPath = item.AlternateTargetPath.Value;
        var existing = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        var targetError = await ValidateTargetPreconditionAsync(item, target, item.RelativePath, existing, ct)
            .ConfigureAwait(false);
        if (targetError is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, targetError);
        }

        if (existing is not null)
        {
            var conflictExisting = await target.GetMetadataAsync(conflictPath, ct).ConfigureAwait(false);
            if (conflictExisting is not null)
            {
                return Failed(item, EndpointErrorKind.PermanentIo, $"冲突副本已存在：{conflictPath}");
            }

            var moved = await target.MoveAsync(item.RelativePath, conflictPath, replaceExisting: false, ct).ConfigureAwait(false);
            if (!moved.Succeeded)
            {
                return Failed(item, moved.ErrorKind ?? EndpointErrorKind.PermanentIo, moved.ErrorMessage ?? "冲突副本改名失败。");
            }
        }

        var copyItem = item with
        {
            Action = SyncAction.Copy,
            AlternateTargetPath = null,
            TargetExpectedToExist = false,
            ExpectedTargetFileId = null,
        };

        return await CopyAndCommitAsync(copyItem, task, journal, source, target, sourceMeta, item.RelativePath, side, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 复核计划生成时的目标前置条件。目标存在时必须由完整指纹证明内容仍未变化；
    /// 文件 ID 可用时额外比较身份，不能用长度或时间戳替代内容校验。
    /// </summary>
    private static async Task<string?> ValidateTargetPreconditionAsync(
        SyncPlanItem item,
        IFileSystemEndpoint target,
        RelativePath targetPath,
        FileMetadata? targetMeta,
        CancellationToken ct)
    {
        if (item.TargetExpectedToExist != (targetMeta is not null))
        {
            return "目标端状态与计划预期不符，停止自动执行。";
        }

        if (targetMeta is null)
        {
            return null;
        }

        if (targetMeta.Kind != EntryKind.File)
        {
            return "目标路径已不再是文件，停止自动执行。";
        }

        if (item.ExpectedTargetFileId is { Length: > 0 } expectedFileId
            && targetMeta.FileId is { Length: > 0 } actualFileId
            && !string.Equals(expectedFileId, actualFileId, StringComparison.Ordinal))
        {
            return "目标文件身份已变化，拒绝按旧计划操作。";
        }

        var expectedFingerprint = item.ExpectedTargetFingerprint;
        if (expectedFingerprint is null
            || expectedFingerprint.Kind != FingerprintKind.Full
            || string.IsNullOrEmpty(expectedFingerprint.Value))
        {
            return "计划缺少目标完整指纹，拒绝覆盖或删除现有文件。";
        }

        if (targetMeta.Length != expectedFingerprint.Length)
        {
            return "目标文件长度已变化，拒绝按旧计划操作。";
        }

        await using var stream = await target.OpenReadAsync(targetPath, ct).ConfigureAwait(false);
        var digest = ContentDigest.OfStream(stream, ct);
        if (!ContentDigest.Matches(expectedFingerprint.Value, digest))
        {
            return "目标文件内容已变化，拒绝按旧计划操作。";
        }

        return null;
    }

    /// <summary>删除：移入回收区 → 验证回收对象 → 记录墓碑（规范 §4.2）。</summary>
    private async Task<ExecutionItemResult> ExecuteDeleteAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";
        var recyclePath = item.RecyclePath ?? RecyclePathOf(item.RelativePath, task.TaskId);

        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var targetMeta = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (targetMeta is null)
        {
            // 目标已经不在：删除结论已成立，但仍要落墓碑.
            var tombstone = Tombstone(item, side);
            await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
                .ConfigureAwait(false);

            return new ExecutionItemResult
            {
                Item = item,
                Succeeded = true,
                ErrorKind = null,
                ErrorMessage = null,
                RetryClass = RetryClass.None,
                BaseEntry = tombstone,
            };
        }

        // 执行前复核目标身份与内容：文件已变化时不得按旧计划删除。
        var targetError = await ValidateTargetPreconditionAsync(item, target, item.RelativePath, targetMeta, ct)
            .ConfigureAwait(false);
        if (targetError is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, targetError);
        }

        // 移入回收区（移动，不是删除）。
        await target.MoveToRecycleAsync(item.RelativePath, recyclePath, ct).ConfigureAwait(false);

        // 验证回收对象存在，再记录删除已提交和墓碑。
        var recycled = await target.GetMetadataAsync(recyclePath, ct).ConfigureAwait(false);
        if (recycled is null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, "回收区里找不到旧版本，删除未确认。");
        }

        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, recyclePath, ct)
            .ConfigureAwait(false);

        var tombstoneEntry = Tombstone(item, side);
        await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, recyclePath, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = tombstoneEntry,
        };
    }

    /// <summary>创建目录：Prepared → Create → Verify → Completed → Base。</summary>
    private async Task<ExecutionItemResult> ExecuteCreateDirectoryAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var source = item.Direction == PlanDirection.ToB ? task.EndpointA : task.EndpointB;
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var sourceMeta = await source.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (sourceMeta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"源目录已不存在：{item.RelativePath}");
        }

        if (sourceMeta.Kind != EntryKind.Directory)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"源路径已变成文件，拒绝创建目录：{item.RelativePath}");
        }

        var before = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (before is { Kind: EntryKind.File })
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目标路径已是文件，拒绝创建目录：{item.RelativePath}");
        }

        if (before is null)
        {
            await target.CreateDirectoryAsync(item.RelativePath, ct).ConfigureAwait(false);
        }

        var after = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (after is not { Kind: EntryKind.Directory })
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目录创建后复核失败：{item.RelativePath}");
        }

        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);
        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = new ScanEntry
            {
                Path = item.RelativePath,
                Kind = EntryKind.Directory,
                Length = 0,
                LastWriteTimeUtc = after.LastWriteTimeUtc,
                Attributes = after.Attributes,
                LastOperationId = item.OperationId,
            },
        };
    }

    /// <summary>
    /// 目录删除：T1.5 的「仅空目录移入回收区」能力就绪前，执行阶段一律拒绝。
    ///
    /// 拒绝时**不写 journal、不碰端点、不推进基线**：
    /// 目录删除是破坏性动作，宁可不动，也不能递归删除或把非空目录搬走。
    /// 计划里保留该动作，便于人工复核（什么时候删、删哪一侧）。
    /// </summary>
    private Task<ExecutionItemResult> ExecuteDeleteDirectoryAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        _ = task;
        _ = journal;
        _ = ct;

        return Task.FromResult(Failed(
            item,
            EndpointErrorKind.UnsupportedCapability,
            $"目录删除尚未实现（T1.5 仅空目录回收能力未就绪），执行阶段拒绝操作：{item.RelativePath}。"));
    }

    /// <summary>
    /// 清理目录基线记录：两侧都已确认目录不存在，写目录墓碑，不触碰文件系统。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteRemoveDirectoryBaseAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        var tombstone = new ScanEntry
        {
            Path = item.RelativePath,
            Kind = EntryKind.Directory,
            Length = 0,
            LastWriteTimeUtc = DateTimeOffset.UtcNow,
            Attributes = FileAttributes.Directory,
            IsTombstone = true,
            LastOperationId = item.OperationId,
        };

        await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = tombstone,
        };
    }

    /// <summary>内容相同：只更新基线，不复制。</summary>
    private async Task<ExecutionItemResult> ExecuteAdoptBaseAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var source = item.Direction == PlanDirection.ToB ? task.EndpointA : task.EndpointB;
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        var meta = await source.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (meta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"源端已不存在：{item.RelativePath}");
        }

        if (item.ExpectedSourceFingerprint is null)
        {
            var otherSide = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
            if (meta.Kind != EntryKind.Directory || otherSide?.Kind != EntryKind.Directory)
            {
                return Failed(item, EndpointErrorKind.PermanentIo, $"计划接纳的目录已发生类型变化：{item.RelativePath}");
            }
        }

        var entry = new ScanEntry
        {
            Path = item.RelativePath,
            Kind = meta.Kind,
            Length = meta.Kind == EntryKind.Directory ? 0 : meta.Length,
            LastWriteTimeUtc = meta.LastWriteTimeUtc,
            Attributes = meta.Attributes,
            FileId = meta.FileId,
            FullHash = meta.Kind == EntryKind.Directory ? null : item.ExpectedSourceFingerprint?.Value,
            LastOperationId = item.OperationId,
        };

        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        _ = target;
        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = entry,
        };
    }

    /// <summary>两端均已删除：清理基线记录（墓碑由判定层记录）。</summary>
    private async Task<ExecutionItemResult> ExecuteRemoveBaseAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        var tombstone = new ScanEntry
        {
            Path = item.RelativePath,
            Kind = EntryKind.File,
            Length = 0,
            LastWriteTimeUtc = DateTimeOffset.UtcNow,
            Attributes = FileAttributes.Normal,
            IsTombstone = true,
            LastOperationId = item.OperationId,
        };

        await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = tombstone,
        };
    }

    // ---------------------------------------------------------------- 辅助

    private async Task<long> CopyAsync(Stream source, Stream target, CancellationToken ct)
    {
        var buffer = new byte[_options.CopyBufferSize];
        long total = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var read = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }

        return total;
    }

    private async Task SafeDeleteAsync(IFileSystemEndpoint endpoint, RelativePath path, CancellationToken ct)
    {
        try
        {
            await endpoint.DeleteAsync(path, ct).ConfigureAwait(false);
        }
        catch (EndpointException)
        {
            // 临时文件删除失败不影响正确性：它不会被当成正式文件。
        }
    }

    private static void SafeDeleteLocalFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 临时基线变更索引不会被当作正式 Base；清理失败只留下可诊断的临时文件。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task AppendAsync(
        IStateStore journal,
        StateRecordType type,
        string taskId,
        SyncPlanItem item,
        RelativePath targetPath,
        string side,
        RelativePath? tempPath,
        CancellationToken ct)
    {
        var payload = new OperationJournalPayload
        {
            Action = item.Action.ToString(),
            OperationId = item.OperationId,
            Path = item.RelativePath.Value,
            TempPath = tempPath?.Value,
            ExpectedHash = item.ExpectedSourceFingerprint?.Value,
            ExpectedLength = item.ExpectedLength,
            RecyclePath = item.RecyclePath?.Value,
            Side = side,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJson);
        await journal.AppendAsync(type, taskId, bytes, ct).ConfigureAwait(false);
    }

    private ScanEntry Tombstone(SyncPlanItem item, string side) => new()
    {
        Path = item.RelativePath,
        Kind = EntryKind.File,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UtcNow,
        Attributes = FileAttributes.Normal,
        IsTombstone = true,
        LastOperationId = item.OperationId,
    };

    private RelativePath RecyclePathOf(RelativePath path, string taskId)
    {
        var segments = new List<string> { _options.TrashDirectoryName };

        if (_options.IsolateRecycleByTask)
        {
            segments.Add(SanitizeSegment(taskId));
        }

        segments.AddRange(path.Segments);
        return RelativePath.FromSegments(segments);
    }

    private static string SanitizeSegment(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);

        foreach (var c in value)
        {
            builder.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }

        return builder.Length == 0 ? "task" : builder.ToString();
    }

    private static ExecutionItemResult Failed(SyncPlanItem item, EndpointErrorKind kind, string message) => new()
    {
        Item = item,
        Succeeded = false,
        ErrorKind = kind,
        ErrorMessage = message,
        RetryClass = kind switch
        {
            EndpointErrorKind.EndpointUnavailable => RetryClass.Transient,
            EndpointErrorKind.Timeout => RetryClass.Transient,
            EndpointErrorKind.SharingViolation => RetryClass.Transient,
            EndpointErrorKind.Locked => RetryClass.Transient,
            EndpointErrorKind.TransientIo => RetryClass.Transient,
            EndpointErrorKind.NotFound => RetryClass.RequiresRescan,
            _ => RetryClass.Permanent,
        },
    };

    private static ExecutionItemResult Skipped(SyncPlanItem item, string reason) => new()
    {
        Item = item,
        Succeeded = false,
        ErrorKind = null,
        ErrorMessage = reason,
        RetryClass = RetryClass.RequiresRescan,
    };
}
