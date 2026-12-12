using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Reconcile;

namespace FileSync.Engine.Plan;

/// <summary>计划生成配置。</summary>
public sealed record PlannerOptions
{
    /// <summary>回收区目录名（位于端点根下，见 <see cref="ReservedPaths.TrashDirectoryName"/>）。</summary>
    public string TrashDirectoryName { get; init; } = ReservedPaths.TrashDirectoryName;

    /// <summary>回收区里是否按任务隔离。</summary>
    public bool IsolateRecycleByTask { get; init; } = true;

    /// <summary>计划写入器每批暂存的最大条目数；不影响计划顺序或内容。</summary>
    public int MaxEntriesPerBatch { get; init; } = 128;
}

/// <summary>计划生成结果。</summary>
public sealed record PlanSummary
{
    public required string PlanPath { get; init; }

    public required int ItemCount { get; init; }

    /// <summary>被跳过（Unknown / 方向不符 / 策略为人工处理）的项数。</summary>
    public required int SkippedCount { get; init; }

    /// <summary>需要人工处理的路径（有界）。</summary>
    public required IReadOnlyList<string> AttentionPaths { get; init; }

    public required int DeleteCount { get; init; }

    public required int CopyCount { get; init; }
}

/// <summary>
/// 计划生成（v3 同步引擎 §6）。
///
/// 扫描和判定只生成 SyncPlan，不直接修改文件。计划分批生成、分批执行；
/// 每个计划项带上前置条件（源/目标的预期身份与摘要），
/// 执行前必须重新验证，不符即标记 StalePlan 重新扫描。
/// </summary>
public sealed class Planner
{
    private const int MaxAttentionPaths = 256;

    private readonly PlannerOptions _options;

    public Planner(PlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxEntriesPerBatch, 1);
        _options = options;
    }

    /// <summary>
    /// 把判定流转换为持久化的同步计划。
    /// </summary>
    /// <param name="decisions">判定流（按路径顺序）。</param>
    /// <param name="task">同步任务（提供端点与方向、冲突策略）。</param>
    /// <param name="scanEpochId">本轮扫描的编号。</param>
    /// <param name="planPath">计划文件路径。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<PlanSummary> PlanAsync(
        IAsyncEnumerable<PathDecision> decisions,
        SyncTask task,
        Guid scanEpochId,
        string planPath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(task);

        var attention = new List<string>();
        var itemCount = 0;
        var skipped = 0;
        var deleteCount = 0;
        var copyCount = 0;
        var index = 0;

        using var writer = new PlanWriter(planPath, new PlanHeader
        {
            PlanId = $"plan-{scanEpochId:N}",
            TaskId = task.TaskId,
            ScanEpochId = scanEpochId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        }, batchSize: _options.MaxEntriesPerBatch);

        await foreach (var decision in decisions.WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            var item = BuildItem(decision, task, scanEpochId, index++);

            if (item is null)
            {
                skipped++;
                if (decision.NeedsAttention && attention.Count < MaxAttentionPaths)
                {
                    attention.Add(decision.Path.Value);
                }

                continue;
            }

            switch (item.Action)
            {
                case SyncAction.DeleteToRecycle:
                case SyncAction.DeletePermanent:
                    deleteCount++;
                    break;
                case SyncAction.Copy:
                case SyncAction.KeepBoth:
                    copyCount++;
                    break;
            }

            await writer.WriteAsync(item, ct).ConfigureAwait(false);
            itemCount++;
        }

        var summary = await writer.CompleteAsync(ct).ConfigureAwait(false);

        return new PlanSummary
        {
            PlanPath = summary.Path,
            ItemCount = summary.ItemCount,
            SkippedCount = skipped,
            AttentionPaths = attention,
            DeleteCount = deleteCount,
            CopyCount = copyCount,
        };
    }

    /// <summary>把一条判定转成计划项；不可执行时返回 null。</summary>
    private SyncPlanItem? BuildItem(PathDecision decision, SyncTask task, Guid scanEpochId, int index)
    {
        var mapped = Map(decision.Result.Decision);
        if (mapped is null)
        {
            return null;
        }

        var (action, direction) = mapped.Value;

        // 删除是破坏性动作：即使上游判定流异常，也必须在计划层再次确认
        // 两侧观察完整且判定明确，避免不完整扫描被转换成删除计划。
        if (action == SyncAction.DeleteToRecycle && !decision.CanDelete)
        {
            return null;
        }

        // 单向任务不允许反向写入。
        if (!IsDirectionAllowed(direction, task.Direction))
        {
            return null;
        }

        // OperationId 必须跨进程稳定（崩溃恢复靠它收敛），
        // 因此用扫描轮次 + 序号生成，不用进程内随机或字符串哈希。
        var operationId = $"op-{scanEpochId:N}-{index:D8}";

        var item = new SyncPlanItem
        {
            OperationId = operationId,
            TaskId = task.TaskId,
            ScanEpochId = scanEpochId,
            Action = action,
            Direction = direction,
            RelativePath = decision.Path,
        };

        switch (action)
        {
            case SyncAction.Copy:
            case SyncAction.KeepBoth:
                {
                    var source = direction == PlanDirection.ToB ? decision.A : decision.B;
                    var target = direction == PlanDirection.ToB ? decision.B : decision.A;

                    // 源端必须存在且带完整指纹，否则不得复制（缺完整指纹即不可判定）。
                    if (source is not { Exists: true } || source.Fingerprint is not { Kind: FingerprintKind.Full })
                    {
                        return null;
                    }

                    // 覆盖现有目标前必须有完整指纹，执行阶段才能复核目标没有被外部修改。
                    if (target is { Exists: true } && target.Fingerprint is not { Kind: FingerprintKind.Full })
                    {
                        return null;
                    }

                    return item with
                    {
                        ExpectedSourceFingerprint = source.Fingerprint,
                        ExpectedSourceFileId = source.FileId,
                        ExpectedLength = source.Length,
                        ExpectedTargetFingerprint = target?.Fingerprint,
                        ExpectedTargetFileId = target?.FileId,
                        TargetExpectedToExist = target is { Exists: true },
                        AlternateTargetPath = action == SyncAction.KeepBoth
                            ? ConflictPath(decision.Path, direction, task.TaskId)
                            : null,
                    };
                }

            case SyncAction.DeleteToRecycle:
                {
                    // 删除类动作：目标必须存在且两侧观察都完整（否则不得据缺失删除）。
                    var target = direction == PlanDirection.ToB ? decision.B : decision.A;

                    if (target is not { Exists: true } || target.Fingerprint is not { Kind: FingerprintKind.Full })
                    {
                        return null;
                    }

                    return item with
                    {
                        ExpectedTargetFingerprint = target.Fingerprint,
                        ExpectedTargetFileId = target.FileId,
                        ExpectedLength = target.Length,
                        TargetExpectedToExist = true,
                        RecyclePath = RecyclePath(decision.Path, task.TaskId),
                    };
                }

            case SyncAction.CreateDirectory:
                {
                    var source = direction == PlanDirection.ToB ? decision.A : decision.B;
                    var target = direction == PlanDirection.ToB ? decision.B : decision.A;

                    if (source is not { Exists: true, Kind: FileSync.Abstractions.Endpoints.EntryKind.Directory }
                        || target is not { Exists: false, Confidence: ObservationConfidence.Complete })
                    {
                        return null;
                    }

                    return item;
                }

            case SyncAction.AdoptBase:
                {
                    var source = decision.A?.Exists == true ? decision.A : decision.B;

                    if (source is { Exists: true, Kind: FileSync.Abstractions.Endpoints.EntryKind.Directory }
                        && decision.A is { Exists: true, Kind: FileSync.Abstractions.Endpoints.EntryKind.Directory }
                        && decision.B is { Exists: true, Kind: FileSync.Abstractions.Endpoints.EntryKind.Directory })
                    {
                        // 目录没有内容指纹；双方目录已复核存在即可接纳 Directory Base。
                        return item;
                    }

                    if (source?.Fingerprint is not { Kind: FingerprintKind.Full })
                    {
                        return null;
                    }

                    return item with
                    {
                        ExpectedSourceFingerprint = source.Fingerprint,
                        ExpectedLength = source.Length,
                    };
                }

            case SyncAction.RemoveBase:
                return item;

            default:
                return null;
        }
    }

    private static (SyncAction Action, PlanDirection Direction)? Map(SyncDecision decision) => decision switch
    {
        SyncDecision.CreateOnB => (SyncAction.Copy, PlanDirection.ToB),
        SyncDecision.CreateOnA => (SyncAction.Copy, PlanDirection.ToA),
        SyncDecision.UpdateOnB => (SyncAction.Copy, PlanDirection.ToB),
        SyncDecision.UpdateOnA => (SyncAction.Copy, PlanDirection.ToA),
        SyncDecision.DeleteOnB => (SyncAction.DeleteToRecycle, PlanDirection.ToB),
        SyncDecision.DeleteOnA => (SyncAction.DeleteToRecycle, PlanDirection.ToA),
        SyncDecision.AdoptAsBase => (SyncAction.AdoptBase, PlanDirection.None),
        SyncDecision.DeleteBoth => (SyncAction.RemoveBase, PlanDirection.None),
        SyncDecision.KeepBothConflict => (SyncAction.KeepBoth, PlanDirection.ToB),
        SyncDecision.CreateDirectoryOnB => (SyncAction.CreateDirectory, PlanDirection.ToB),
        SyncDecision.CreateDirectoryOnA => (SyncAction.CreateDirectory, PlanDirection.ToA),
        SyncDecision.AdoptDirectoryBase => (SyncAction.AdoptBase, PlanDirection.None),
        _ => null,
    };

    private static bool IsDirectionAllowed(PlanDirection direction, SyncDirection taskDirection) => direction switch
    {
        PlanDirection.None => true,
        PlanDirection.ToB => taskDirection is SyncDirection.TwoWay or SyncDirection.OneWayToB,
        PlanDirection.ToA => taskDirection is SyncDirection.TwoWay or SyncDirection.OneWayToA,
        _ => false,
    };

    /// <summary>冲突副本的目标路径（位于目标端根下）。</summary>
    private static RelativePath ConflictPath(RelativePath path, PlanDirection direction, string taskId)
    {
        var side = direction == PlanDirection.ToB ? "b" : "a";
        var name = ReservedPaths.ConflictFileName(path.Name, side);
        var directory = path.Parent.IsRoot ? string.Empty : path.Parent.Value + RelativePath.Separator;
        return RelativePath.Parse(directory + name);
    }

    /// <summary>
    /// 回收位置：回收区在端点根下，同卷移动才能保证旧版本不丢（实验八结论 4）。
    /// </summary>
    private RelativePath RecyclePath(RelativePath path, string taskId)
    {
        var segments = new List<string> { _options.TrashDirectoryName };

        if (_options.IsolateRecycleByTask)
        {
            segments.Add(SanitizeSegment(taskId));
        }

        foreach (var segment in path.Segments)
        {
            segments.Add(segment);
        }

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
}
