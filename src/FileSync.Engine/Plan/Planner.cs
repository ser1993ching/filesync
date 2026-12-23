using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Reconcile;
using FileSync.Engine.State;
using FileSync.Engine.Sync;

namespace FileSync.Engine.Plan;

/// <summary>计划生成配置。</summary>
public sealed record PlannerOptions
{
    /// <summary>计划写入器每批暂存的最大条目数；不影响计划顺序或内容。</summary>
    public int MaxEntriesPerBatch { get; init; } = 128;

    /// <summary>
    /// 被降级为“需人工处理”的键集合（格式 <c>side|action|path</c>）。
    ///
    /// 这些路径**不再进入计划**（也不再重试），改列入 <see cref="PlanSummary.AttentionPaths"/>。
    /// 键集合由 <see cref="FileSync.Engine.State.PermanentFailureLedger"/> 给出：
    /// 同一键连续永久失败达到阈值后就不该每轮重试（WORKLOG §21.3 遗留债）。
    /// </summary>
    public IReadOnlySet<string>? SuppressedKeys { get; init; }

    /// <summary>
    /// 是否暂停一切删除动作（T2.3 补偿对账）。
    ///
    /// 置为 true 时，删除类判定**不进计划**并列入需人工处理清单（可观测，不静默丢弃）。
    /// 用途：端点刚断线恢复的那一轮，即使两侧扫描都「完整」，那份观察仍建立在
    /// 「数据可能还没全回来」的时刻上 —— 这一轮宁可什么都不删。
    /// </summary>
    public bool SuppressDeletions { get; init; }

    /// <summary>
    /// 暂停**某一侧**的删除动作（"a" / "b"；null 表示不暂停）。
    ///
    /// 用途：对侧扫描「完整但一个条目都没有」时，删除判定建立在「远端看起来是空的」上，
    /// 而这恰恰是共享未挂载、子目录被移走、权限配错时最常见的形态
    /// （真实 NAS 实测：把 B 侧目标目录改名后再跑，引擎把 A 侧文件删了 —— WORKLOG §34）。
    /// 这一侧的删除必须停下来等人工确认，而不是照着「对端空了」批量删。
    /// </summary>
    public string? SuppressDeletionsOnSide { get; init; }

    /// <summary>
    /// 进度回报（可空）：每写入一批计划项就报一次「已计划 N 项」。
    ///
    /// 用于 UI 的进度显示；不设就不报（默认）。上报绝不影响计划内容。
    /// </summary>
    public IProgress<SyncProgress>? Progress { get; init; }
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

    /// <summary>
    /// 被安全门禁暂停的删除项数（补偿对账窗口 / 对侧「完整但空」）。
    /// 大于 0 时调用方必须把它当作「本轮没删任何东西」的显式信号，不能静默忽略。
    /// </summary>
    public required int SuspendedDeleteCount { get; init; }

    /// <summary>
    /// 其中**不可恢复**的删除项数（该侧配置为 <see cref="DeleteMode.Permanent"/>）。
    /// 单独计数的理由：报告必须能回答「这轮有没有不可恢复的删除」，不能让用户去猜。
    /// </summary>
    public required int PermanentDeleteCount { get; init; }

    public required int CopyCount { get; init; }

    /// <summary>
    /// 改名就地搬移的项数（目标端原地搬名，不重传内容）。
    ///
    /// 这个数是**计划改写之后**的：<c>Planner</c> 自己不产生 Move 项
    /// （判定流有顺序约束，成对合成只能在计划文件上做），
    /// 所以计划器写出来的永远是 0，由 <c>RenameMoveRewriter</c> 补上。
    /// </summary>
    public required int MoveCount { get; init; }

    /// <summary>
    /// 其中**目录整棵搬**的项数（阶段 2；<see cref="MoveCount"/> 的子集）。
    ///
    /// 一个目录项在计划里只算 **1** 项，但它一趟搬走整棵子树 ——
    /// 所以「项数」会被大大低估。这个数让报告能说清「其中多少个是目录整棵搬」。
    /// 同样由 <c>RenameMoveRewriter</c> 填，<c>Planner</c> 写 0。
    /// </summary>
    public int DirectoryMoveCount { get; init; }

    /// <summary>
    /// 改名就地搬移的计划改写失败时的原因（正常情况为 null）。
    ///
    /// 非 null 时本轮**退回**「复制 + 永久删」（= 今天的行为），并且原因必须能被报出来 ——
    /// 静默降级是不允许的。
    /// </summary>
    public string? MoveRewriteDiagnostic { get; init; }

    /// <summary>目录删除动作数量（执行阶段尚不启用，等待 T1.5 仅空目录回收能力）。</summary>
    public required int DirectoryDeleteCount { get; init; }

    /// <summary>
    /// 被排除规则跳过的项数（T4.5）。
    ///
    /// 单列一个计数（而不是混进 <see cref="SkippedCount"/>）：排除**不是**「跳过的待办」，
    /// 它是「用户主动不看的东西」。混在一起会让「有 N 项需要人工处理」这类话产生歧义。
    /// </summary>
    public required int ExcludedCount { get; init; }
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
    ///
    /// 计划里的动作顺序即执行顺序，必须满足（`docs/目录同步与事务语义.md` §4）：
    /// 1. 父目录先于子目录（前序），目录创建先于该目录下的文件复制；
    /// 2. 文件删除先于目录删除；
    /// 3. 目录删除按后序：子目录先于父目录。
    ///
    /// 实现方式：判定流本身是路径前序序，第一阶段直接按序写入；
    /// 目录删除单独收集，用「只保留当前目录层级」的栈做后序化后溢写到磁盘段，
    /// 最后追加到计划尾部。内存占用与目录数、文件数无关。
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
        var directoryDeleteCount = 0;
        var index = 0;
        var comparison = ComparisonOf(task);
        RelativePath? lastPlannedPath = null;

        var header = new PlanHeader
        {
            PlanId = $"plan-{scanEpochId:N}",
            TaskId = task.TaskId,
            ScanEpochId = scanEpochId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        };

        var segmentPath = planPath + ".dir-delete";
        var permanentDeleteCount = 0;
        var suspendedDeletes = 0;
        var excludedCount = 0;
        DirectoryDeleteSegment? segment = null;

        try
        {
            using var writer = new PlanWriter(planPath, header, batchSize: _options.MaxEntriesPerBatch);

            await foreach (var decision in decisions.WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                // ★ 被排除的路径不进计划、也不进「需人工处理」清单（T4.5）：
                // 排除是用户主动不看它，不是「做不到」。
                // 它由判定层如实报出来，在预览里列成「排除项」。
                if (decision.Excluded)
                {
                    excludedCount++;
                    continue;
                }

                var item = BuildItem(decision, task, scanEpochId, index++, header.CreatedAtUtc);

                if (item is null)
                {
                    skipped++;

                    // 被暂停的删除必须明确报出来（否则「没删」看起来和「不需要删」一样）：
                    // 补偿对账窗口（SuppressDeletions）与「对侧完整但空」（SuppressDeletionsOnSide）。
                    var suppressedDelete = IsDeleteDecision(decision.Result.Decision)
                        && (_options.SuppressDeletions || _options.SuppressDeletionsOnSide is { Length: > 0 });

                    if (suppressedDelete)
                    {
                        suspendedDeletes++;
                    }

                    if (decision.NeedsAttention || suppressedDelete)
                    {
                        AddAttention(attention, decision.Path);
                    }

                    continue;
                }

                // 连续永久失败已达阈值的路径：不再进计划（不再每轮重试），
                // 但必须**明确报出来** —— 不许静默不处理。
                if (IsSuppressed(item))
                {
                    skipped++;
                    AddAttention(attention, item.RelativePath);
                    continue;
                }

                // 判定流必须按路径前序序到达：否则「父目录先于子项」无法保证。
                // 乱序项一律不进计划，并报告人工处理。
                // 只有真正进计划的项才参与顺序校验：计划项必须按路径前序序排列。
                if (lastPlannedPath is { } previous
                    && PathOrder.Compare(previous, item.RelativePath, comparison) >= 0)
                {
                    skipped++;
                    AddAttention(attention, item.RelativePath);
                    continue;
                }

                lastPlannedPath = item.RelativePath;

                switch (item.Action)
                {
                    case SyncAction.DeleteToRecycle:
                    case SyncAction.DeletePermanent:
                        deleteCount++;

                        if (item.Action == SyncAction.DeletePermanent)
                        {
                            permanentDeleteCount++;
                        }

                        break;
                    case SyncAction.Copy:
                    case SyncAction.KeepBoth:
                        copyCount++;
                        break;
                    case SyncAction.DeleteDirectory:
                    case SyncAction.DeleteDirectoryPermanent:
                        directoryDeleteCount++;

                        if (item.Action == SyncAction.DeleteDirectoryPermanent)
                        {
                            permanentDeleteCount++;
                        }

                        break;
                }

                if (item.Action is SyncAction.DeleteDirectory or SyncAction.DeleteDirectoryPermanent)
                {
                    // 目录删除走单独的后序段（子目录先于父目录）。
                    segment ??= new DirectoryDeleteSegment(segmentPath, header, _options.MaxEntriesPerBatch);
                    await segment.AddAsync(item, ct).ConfigureAwait(false);
                    continue;
                }

                await writer.WriteAsync(item, ct).ConfigureAwait(false);
                itemCount++;

                // 进度：每写完一项报一次（UI 侧自己会限流）。
                // 回调坏了不许影响计划生成 —— 进度只是给人看的。
                if (_options.Progress is { } progress)
                {
                    try
                    {
                        progress.Report(new SyncProgress
                        {
                            Phase = SyncProgressPhase.Planning,
                            Completed = itemCount,
                            Total = 0,
                            Detail = "生成计划",
                        });
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                    {
                    }
                }
            }

            // 目录删除段收尾：栈里剩余的目录按后序写入磁盘段，再追加到计划尾部。
            if (segment is not null)
            {
                await segment.FlushAsync(ct).ConfigureAwait(false);
                await segment.CompleteAsync(ct).ConfigureAwait(false);

                using var segmentReader = PlanReader.Open(segmentPath);
                await foreach (var item in segmentReader.ReadItemsAsync(ct).ConfigureAwait(false))
                {
                    await writer.WriteAsync(item, ct).ConfigureAwait(false);
                    itemCount++;
                }
            }

            var summary = await writer.CompleteAsync(ct).ConfigureAwait(false);

            return new PlanSummary
            {
                PlanPath = summary.Path,
                ItemCount = summary.ItemCount,
                SkippedCount = skipped,
                AttentionPaths = attention,
                DeleteCount = deleteCount,
                PermanentDeleteCount = permanentDeleteCount,
                SuspendedDeleteCount = suspendedDeletes,
                CopyCount = copyCount,
                MoveCount = 0,
                DirectoryDeleteCount = directoryDeleteCount,
                ExcludedCount = excludedCount,
            };
        }
        finally
        {
            segment?.Dispose();
            SafeDeleteLocalFile(segmentPath);
            SafeDeleteLocalFile(segmentPath + ".tmp");
        }
    }

    /// <summary>该判定是否属于删除类（用于补偿对账窗口的显式报出）。</summary>
    private static bool IsDeleteDecision(SyncDecision decision) =>
        decision is SyncDecision.DeleteOnA or SyncDecision.DeleteOnB or SyncDecision.DeleteBoth;

    private static void AddAttention(List<string> attention, RelativePath path)
    {
        if (attention.Count < MaxAttentionPaths)
        {
            attention.Add(path.Value);
        }
    }

    /// <summary>计划方向对应的侧别（"a" / "b"；None 返回空串）。</summary>
    private static string SideOf(PlanDirection direction) => direction switch
    {
        PlanDirection.ToA => "a",
        PlanDirection.ToB => "b",
        _ => string.Empty,
    };

    /// <summary>是否属于删除类动作（回收、永久删除、目录两种删除）。</summary>
    private static bool IsDeleteAction(SyncAction action) => action
        is SyncAction.DeleteToRecycle
        or SyncAction.DeletePermanent
        or SyncAction.DeleteDirectory
        or SyncAction.DeleteDirectoryPermanent;

    /// <summary>
    /// 把「删哪一侧」映射成「怎么删」：该侧策略是 <see cref="DeleteMode.Permanent"/>
    /// 时，回收类动作换成对应的永久删除动作。非删除动作原样返回。
    /// </summary>
    private static SyncAction ApplyDeleteMode(SyncAction action, PlanDirection direction, SyncTask task)
    {
        var mode = direction switch
        {
            PlanDirection.ToA => task.DeleteModeA,
            PlanDirection.ToB => task.DeleteModeB,
            _ => DeleteMode.Recycle,
        };

        if (mode != DeleteMode.Permanent)
        {
            return action;
        }

        return action switch
        {
            SyncAction.DeleteToRecycle => SyncAction.DeletePermanent,
            SyncAction.DeleteDirectory => SyncAction.DeleteDirectoryPermanent,
            _ => action,
        };
    }

    /// <summary>该计划项是否已被降级为“需人工处理”（连续永久失败达到阈值）。</summary>
    private bool IsSuppressed(SyncPlanItem item)
    {
        if (_options.SuppressedKeys is not { Count: > 0 } keys)
        {
            return false;
        }

        var key = PermanentFailureLedger.KeyOf(
            PermanentFailureLedger.SideOf(item.Direction),
            item.Action,
            item.RelativePath.Value);

        return keys.Contains(key);
    }

    /// <summary>
    /// 路径比较规则：任一端区分大小写就按区分大小写比较（与扫描/判定保持一致）。
    /// </summary>
    private static StringComparison ComparisonOf(SyncTask task)
    {
        var sensitive = task.EndpointA.Descriptor.Comparison.IsCaseSensitive
            || task.EndpointB.Descriptor.Comparison.IsCaseSensitive;

        return sensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    /// <summary>把一条判定转成计划项；不可执行时返回 null。</summary>
    private SyncPlanItem? BuildItem(
        PathDecision decision,
        SyncTask task,
        Guid scanEpochId,
        int index,
        DateTimeOffset createdAtUtc)
    {
        var mapped = Map(decision.Result.Decision);
        if (mapped is null)
        {
            return null;
        }

        var (action, direction) = mapped.Value;

        // 逐侧删除落点：决策层只说「要删哪一侧」，落点是端点策略决定的（T2.3 延伸）。
        action = ApplyDeleteMode(action, direction, task);

        // 改名 / 移动的旧副本清理：**不进回收区**，直接删。
        //
        // 依据：这份东西是「同一份文件换了个位置」留下的旧名字，不是用户主动删的文件。
        // 丢进回收区只会让用户每改一次名就多一条垃圾（现场反馈）。
        // 安全上依靠两点：
        //   1) 判定层只在**严格一对一**配对成功时才打这个标记（见 RenameDetector），
        //      指纹撞车一律不配；
        //   2) <c>ExecuteDeletePermanentAsync</c> 自带「审计先行」+ 删后复核，
        //      因此不是无痕删除（日志里能查到改了什么名）。
        //
        // 放在 ApplyDeleteMode 之后：那一步已经把 task 的 deleteMode 算完了，
        // 这里只做一次更严格的覆盖（Recycle → Permanent），不会反向把 Permanent 改成 Recycle。
        if (decision.Result.IsRenameCleanup)
        {
            action = action switch
            {
                SyncAction.DeleteToRecycle => SyncAction.DeletePermanent,
                SyncAction.DeleteDirectory => SyncAction.DeleteDirectoryPermanent,
                _ => action,
            };
        }

        // 删除是破坏性动作：即使上游判定流异常，也必须在计划层再次确认
        // 两侧观察完整且判定明确，避免不完整扫描被转换成删除计划。
        if (IsDeleteAction(action) && (!decision.CanDelete || _options.SuppressDeletions))
        {
            return null;
        }

        // 对侧「完整但空」：该侧删除一律暂停（见 SuppressDeletionsOnSide 的说明）。
        if (IsDeleteAction(action)
            && _options.SuppressDeletionsOnSide is { Length: > 0 } guarded
            && string.Equals(guarded, SideOf(direction), StringComparison.Ordinal))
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

                        // 源端预期的最后修改时间（扫描那一刻的值）。
                        // 搬移时源端只读不动，复核只做到元数据级（长度 + 时间 + 身份），
                        // 这一项就是那份「时间」。
                        ExpectedSourceLastWriteTimeUtc = source.LastWriteTimeUtc == DateTimeOffset.MinValue
                            ? null
                            : source.LastWriteTimeUtc,
                        ExpectedLength = source.Length,
                        ExpectedTargetFingerprint = target?.Fingerprint,
                        ExpectedTargetFileId = target?.FileId,
                        TargetExpectedToExist = target is { Exists: true },
                        AlternateTargetPath = action == SyncAction.KeepBoth
                            ? ConflictPath(decision.Path, direction, task.TaskId)
                            : null,
                        RecyclePath = RecyclePathOf(decision.Path, operationId, createdAtUtc),

                        // ★ 改名搬移的来源线索（只写线索，不改动作）。
                        //
                        // 「新路径是某次改名的终点」由判定层给出（MergeResult.RenamedFrom）。
                        // 这里只把它记在计划项上；真正把「复制」改成「搬名」发生在
                        // 计划改写阶段（RenameMoveRewriter）——那里要先把计划读两遍，
                        // 才能把这一对（旧路径的删除 + 新路径的复制）合成一个 Move 而不乱序。
                        MoveSourcePath = action == SyncAction.Copy ? decision.Result.RenamedFrom : null,

                        // 粒度线索：来源是目录还是文件（只有 Copy 项可能带来源）。
                        // 真正生效在计划改写阶段（RenameMoveRewriter）：它要按目录分组
                        // 统计「每个成员都对得上」才允许合成一次目录改名。
                        MoveSourceIsDirectory = action == SyncAction.Copy
                            && decision.Result.RenamedFromKind == EntryKind.Directory,
                    };
                }

            case SyncAction.DeleteToRecycle:
            case SyncAction.DeletePermanent:
                {
                    // 删除类动作：目标必须存在且两侧观察都完整（否则不得据缺失删除）。
                    // 永久删除与回收删除的前置条件完全相同，唯一区别是不留回收位置。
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
                        RecyclePath = action == SyncAction.DeleteToRecycle
                            ? RecyclePathOf(decision.Path, operationId, createdAtUtc)
                            : null,

                        // ★ 「这是改名清理」的标记。
                        //
                        // 与用户配置的 DeleteMode.Permanent 区分开：只有前者才可能参与
                        // 「改名就地搬移」（旧路径不是删，而是改名到新路径）。
                        // 用户主动删的文件永远不参与搬移。
                        RenameCleanup = decision.Result.IsRenameCleanup,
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

            case SyncAction.DeleteDirectory:
            case SyncAction.DeleteDirectoryPermanent:
                {
                    // 目录没有内容指纹：只记录「目标仍是目录」这一存在性前提。
                    var target = direction == PlanDirection.ToB ? decision.B : decision.A;

                    if (target is not { Exists: true, Kind: FileSync.Abstractions.Endpoints.EntryKind.Directory })
                    {
                        return null;
                    }

                    return item with
                    {
                        TargetExpectedToExist = true,
                        ExpectedLength = 0,
                        RecyclePath = RecyclePathOf(decision.Path, operationId, createdAtUtc),
                    };
                }

            case SyncAction.RemoveDirectoryBase:
                // 两侧都确认目录不存在才清理基线记录；观察不完整时不得清理。
                if (decision.AConfidence != ObservationConfidence.Complete
                    || decision.BConfidence != ObservationConfidence.Complete)
                {
                    return null;
                }

                return item;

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
        SyncDecision.DeleteDirectoryOnB => (SyncAction.DeleteDirectory, PlanDirection.ToB),
        SyncDecision.DeleteDirectoryOnA => (SyncAction.DeleteDirectory, PlanDirection.ToA),
        SyncDecision.RemoveDirectoryBase => (SyncAction.RemoveDirectoryBase, PlanDirection.None),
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
    /// 回收位置：回收区在任务数据目录内，按「日期 / 操作 / 原名」分层
    /// （`docs/任务计划.md` T1.5）。一次操作一个目录，不同操作不会互相覆盖。
    /// </summary>
    private static RecyclePath RecyclePathOf(RelativePath path, string operationId, DateTimeOffset createdAtUtc) =>
        RecyclePath.ForOperation(createdAtUtc, operationId, path.Name);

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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 目录删除段：把目录删除动作改写成后序（子目录先于父目录）。
    ///
    /// 输入按路径前序序到达；栈里只保留「还可能有后代」的目录项，
    /// 因此内存占用只与目录层级深度相关，与目录总数无关；
    /// 弹出的项立即写入磁盘段文件，不在内存里累积。
    /// </summary>
    private sealed class DirectoryDeleteSegment : IDisposable
    {
        private readonly Stack<SyncPlanItem> _pending = new();
        private readonly PlanWriter _writer;

        public DirectoryDeleteSegment(string path, PlanHeader header, int batchSize)
        {
            _writer = new PlanWriter(
                path,
                header with { PlanId = header.PlanId + "-dir-delete" },
                batchSize);
        }

        /// <summary>按前序序收进一个新目录删除项，并弹出已经结束的后代。</summary>
        public async Task AddAsync(SyncPlanItem item, CancellationToken ct)
        {
            while (_pending.Count > 0 && !IsAncestorOrEqual(_pending.Peek().RelativePath, item.RelativePath))
            {
                await _writer.WriteAsync(_pending.Pop(), ct).ConfigureAwait(false);
            }

            _pending.Push(item);
        }

        /// <summary>清空栈：剩余目录按后序写入磁盘段。</summary>
        public async Task FlushAsync(CancellationToken ct)
        {
            while (_pending.Count > 0)
            {
                await _writer.WriteAsync(_pending.Pop(), ct).ConfigureAwait(false);
            }
        }

        public Task CompleteAsync(CancellationToken ct) => _writer.CompleteAsync(ct);

        public void Dispose() => _writer.Dispose();

        private static bool IsAncestorOrEqual(RelativePath ancestor, RelativePath path) =>
            path == ancestor || path.IsUnder(ancestor);
    }
}
