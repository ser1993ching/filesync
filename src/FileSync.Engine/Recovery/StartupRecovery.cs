using System.Runtime.CompilerServices;
using System.Text.Json;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.State;

namespace FileSync.Engine.Recovery;

/// <summary>
/// 恢复器写入 journal 的载荷。
///
/// 记录恢复判定本身：哪个操作、按哪一行判定、是否可重试、是否需要重扫。
/// 恢复阶段追加的记录必须接续 journal 序号（实验八结论 8）。
/// </summary>
public sealed class RecoveryJournalPayload
{
    public string? Action { get; init; }

    public string? OperationId { get; init; }

    public string? Path { get; init; }

    public string? TempPath { get; init; }

    public string? Decision { get; init; }

    public bool Retryable { get; init; }

    public bool RequiresRescan { get; init; }

    public string? Detail { get; init; }

    public string? Side { get; init; }
}

/// <summary>
/// 启动恢复器（docs/v3-文件操作事务与崩溃恢复.md §5）。
///
/// 契约：
/// 1. **恢复阶段先于监控与新计划启动**：本类只做恢复，调用方必须在启动监控前调用它；
/// 2. **可重复执行**：恢复写下的终态记录（RecoveryResolved / RecoveryRequired）让同一操作
///    在下一次启动时不再被处理，因此第二次启动无动作、无重复写入；
/// 3. **按证据判定**：判定表见 <see cref="RecoveryDecider"/>，证据不足时判 RecoveryRequired，
///    禁止猜测（docs/experiments/08-commit-and-recovery.md 结论 6）；
/// 4. **不得递归删除目录**：目录回收只处理空目录，回收区只删文件或空占位。
/// </summary>
public sealed class StartupRecovery
{
    private readonly RecoveryOptions _options;

    public StartupRecovery(RecoveryOptions? options = null)
    {
        _options = options ?? new RecoveryOptions();
    }

    /// <summary>
    /// 执行一次启动恢复。
    ///
    /// 顺序：journal 健康检查（尾部半写按截断规则处理，中间损坏必须停机）
    /// → 重放 journal 找出未完成操作 → 逐个取证判定并执行 → 幂等推进 Base。
    /// </summary>
    public async Task<RecoveryReport> RecoverAsync(
        SyncTask task,
        IStateStore journal,
        BaseStore? baseStore,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(journal);

        var diagnostics = new List<string>();

        // 1. journal 健康检查。中间损坏 / 序号不连续必须停机：不得继续写入。
        var state = await journal.RecoverAsync(ct).ConfigureAwait(false);

        if (state.RequiresReadOnlyDiagnosis)
        {
            diagnostics.Add(
                $"journal 在偏移 {state.CorruptAtOffset?.ToString() ?? "未知"} 处损坏（序号 {state.CorruptAtSequence?.ToString() ?? "未知"}），"
                + "必须停机诊断，本次不执行任何恢复写入。");

            return new RecoveryReport
            {
                JournalHealthy = false,
                TruncatedBytes = state.TruncatedBytes,
                CorruptAtOffset = state.CorruptAtOffset,
                CorruptReason = state.CorruptReason,
                PendingOperationCount = 0,
                ResolvedCount = 0,
                RetryableCount = 0,
                ManualRecoveryCount = 1,
                BaseAdvanced = false,
                Outcomes = [],
                Diagnostics = [.. diagnostics, .. state.Diagnostics],
            };
        }

        if (state.TruncatedBytes > 0)
        {
            diagnostics.Add($"journal 尾部半写已按截断规则处理，截断 {state.TruncatedBytes} 字节。");
        }

        diagnostics.AddRange(state.Diagnostics);

        // 2. 重放 journal，找未完成的操作。
        var index = await RecoveryJournalIndex.BuildAsync(journal.ReplayAsync(0, ct), ct).ConfigureAwait(false);

        // 载荷损坏、无法归属的操作记录：证据不足，不得猜测（规范 §5 第 7 行）。
        if (index.UnreadableOperationRecords > 0)
        {
            diagnostics.Add(
                $"journal 中有 {index.UnreadableOperationRecords} 条操作记录载荷不可读，无法归属到具体操作："
                + "按「证据不足」处理，要求人工恢复，本次不对这些记录做任何自动处置。");
        }

        var outcomes = new List<RecoveryOutcome>();
        var baseChanges = new List<ScanEntry>();

        var pending = index.PendingOperations;
        if (pending.Count > _options.MaxPendingOperations)
        {
            diagnostics.Add(
                $"未完成操作数 {pending.Count} 超过上限 {_options.MaxPendingOperations}，本次只处理前 {_options.MaxPendingOperations} 个，其余留待下次启动。");

            pending = pending.Take(_options.MaxPendingOperations).ToArray();
        }

        foreach (var operation in pending)
        {
            ct.ThrowIfCancellationRequested();

            var outcome = await ProcessAsync(operation, task, journal, baseChanges, ct).ConfigureAwait(false);
            outcomes.Add(outcome);
        }

        // 3. 幂等推进 Base。
        var baseAdvanced = await AdvanceBaseAsync(task, baseStore, baseChanges, ct).ConfigureAwait(false);

        var manual = outcomes.Count(outcome => outcome.RequiresManualRecovery)
            + index.UnreadableOperationRecords;
        var retryable = outcomes.Count(outcome => outcome.Retryable);
        var resolved = outcomes.Count(outcome => outcome.Resolved);

        return new RecoveryReport
        {
            JournalHealthy = true,
            TruncatedBytes = state.TruncatedBytes,
            CorruptAtOffset = state.CorruptAtOffset,
            CorruptReason = state.CorruptReason,
            PendingOperationCount = pending.Count,
            ResolvedCount = resolved,
            RetryableCount = retryable,
            ManualRecoveryCount = manual,
            BaseAdvanced = baseAdvanced,
            Outcomes = outcomes,
            Diagnostics = diagnostics,
        };
    }

    // ---------------------------------------------------------------- 单个操作

    /// <summary>处理一个未完成操作：取证 → 判定 → 执行 → 记录。</summary>
    private async Task<RecoveryOutcome> ProcessAsync(
        PendingOperation operation,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        var target = EndpointFor(task, operation.Side);
        var source = EndpointFor(task, OtherSide(operation.Side));

        RecoveryEvidence evidence;
        try
        {
            evidence = await RecoveryEvidenceCollector.CollectAsync(operation, target, source, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex) when (ex.Kind is EndpointErrorKind.EndpointUnavailable or EndpointErrorKind.Timeout)
        {
            // 端点不可达不是「文件不存在」：不动任何东西，等下次启动。
            return new RecoveryOutcome
            {
                OperationId = operation.OperationId,
                TaskId = operation.TaskId,
                Path = operation.Path.Value,
                Side = operation.Side,
                Action = operation.Action,
                Decision = RecoveryDecision.Undetermined,
                Resolved = false,
                Retryable = true,
                RequiresRescan = false,
                RequiresManualRecovery = false,
                Message = $"端点不可达，本次不判定：{ex.Message}",
            };
        }

        var decision = Decide(operation, evidence);

        return decision switch
        {
            RecoveryDecision.AlreadyCommitted => operation.ActionKind == SyncAction.Move
                ? await CompleteMoveAsync(operation, evidence, journal, baseChanges, ct).ConfigureAwait(false)
                : await CompleteCopyAsync(operation, evidence, journal, baseChanges, ct).ConfigureAwait(false),
            RecoveryDecision.ReplayCommit => await ReplayCommitAsync(operation, evidence, task, journal, baseChanges, ct).ConfigureAwait(false),
            RecoveryDecision.ReplayCommitAfterRecycle => await ReplayCommitAfterRecycleAsync(operation, evidence, task, journal, baseChanges, ct).ConfigureAwait(false),
            RecoveryDecision.RestoreFromRecycle => await RestoreFromRecycleAsync(operation, evidence, task, journal, baseChanges, ct).ConfigureAwait(false),
            RecoveryDecision.DiscardTemporaryRetryable => await DiscardTemporaryAsync(operation, evidence, task, journal, retryable: true, rescan: false, ct).ConfigureAwait(false),
            RecoveryDecision.DiscardTemporaryRescan => await DiscardTemporaryAsync(operation, evidence, task, journal, retryable: true, rescan: true, ct).ConfigureAwait(false),
            RecoveryDecision.TargetChanged => await ResolveAsync(operation, journal, decision, retryable: true, rescan: true, message: "正式目标与预期新/旧内容都不匹配，停止自动恢复并重新扫描。", ct).ConfigureAwait(false),
            RecoveryDecision.Rescan => await ResolveAsync(operation, journal, decision, retryable: true, rescan: true, message: "计划前提已不成立，停止自动恢复并重新扫描。", ct).ConfigureAwait(false),
            RecoveryDecision.NothingToDo => await ResolveAsync(operation, journal, decision, retryable: true, rescan: true, message: "操作尚未开始，无事可做，等待重新扫描。", ct).ConfigureAwait(false),
            RecoveryDecision.RecoveryRequired => await RequireManualAsync(operation, journal, "证据不足：既无法证明目标内容，也无法从源端、临时文件或回收区恢复。", ct).ConfigureAwait(false),
            RecoveryDecision.DirectoryCreated => await CompleteDirectoryCreateAsync(operation, evidence, task, journal, baseChanges, ct).ConfigureAwait(false),
            RecoveryDecision.DirectoryRecycled => await CompleteDirectoryRecycleAsync(operation, evidence, task, journal, baseChanges, ct).ConfigureAwait(false),
            RecoveryDecision.FileDeleted => await CompleteFileDeleteAsync(operation, evidence, task, journal, baseChanges, ct).ConfigureAwait(false),
            _ => await RequireManualAsync(operation, journal, $"未支持的恢复判定：{decision}。", ct).ConfigureAwait(false),
        };
    }

    /// <summary>按动作类型选择判定规则。</summary>
    private static RecoveryDecision Decide(PendingOperation operation, RecoveryEvidence evidence) =>
        operation.ActionKind switch
        {
            SyncAction.Copy or SyncAction.KeepBoth => RecoveryDecider.Decide(evidence),
            SyncAction.Move => operation.MoveSourceIsDirectory
                ? DecideDirectoryMove(operation, evidence)
                : DecideMove(evidence),
            SyncAction.CreateDirectory => DecideDirectoryCreate(evidence),
            SyncAction.DeleteDirectory => DecideDirectoryRecycle(evidence),
            SyncAction.DeleteToRecycle => DecideFileDelete(evidence),
            _ => RecoveryDecision.NothingToDo,
        };

    /// <summary>
    /// 改名就地搬移的恢复判定（详案 §5.6）。
    ///
    /// | 证据 | 结论 |
    /// |---|---|
    /// | 新路径存在且内容 == 期望 | 已提交 → 补记提交记录 + 写 Base |
    /// | 新路径存在但内容不是预期 | 目标被改 → 停手重扫（与复制行同口径） |
    /// | 新路径不存在 | 没搬成（或已被后续操作取代）→ 重扫重来 |
    ///
    /// ### 与详案 §5.6 表格的偏差（重要，已记入 WORKLOG）
    ///
    /// 详案把「旧路径与新路径都在」和「两个都不在」都判成「证据不足 → 人工」。
    /// 实测（随机模型种子 5）那会把**整个同步卡死**：
    ///
    /// - 「两个都不在」：搬移那一轮被断电打断 → journal 里留下一个未完成的 Move；
    ///   之后几轮里旧路径被正常删除、新路径因为用户又改了名而出现在别处 ——
    ///   此时这个未完成的 Move 已经被**后续操作取代**，可它还挂在 journal 上。
    ///   判成「人工」→ 启动恢复不收敛 → 整个任务从此不再同步（退出码 6）。
    ///
    /// 所以本行改成**与复制行同一口径**（`RecoveryDecider` 的既有规则）：
    /// 「首次创建且什么都没发生 → 无事可做（重扫）」。
    /// 搬移**从不销毁源端那份**（它只是把对端的旧路径改名），
    /// 新路径不在就意味着下一轮会重新判定并重新同步 —— 没有数据风险，
    /// 不该因此把用户永久挡在门外。
    /// </summary>
    private static RecoveryDecision DecideMove(RecoveryEvidence evidence)
    {
        // 新路径已是预期内容 → 搬成了（或回退路径里的复制已落地）。
        if (evidence.TargetIsNewVersion)
        {
            return RecoveryDecision.AlreadyCommitted;
        }

        // 新路径存在但内容不是预期那份 → 目标被改 → 停手重扫（与复制行同口径）。
        if (evidence.TargetExists)
        {
            return RecoveryDecision.TargetChanged;
        }

        // 新路径不在 → 没搬成（或者已被后续操作取代）→ 重扫重来。
        return RecoveryDecision.NothingToDo;
    }

    /// <summary>
    /// 目录整棵搬的恢复判定（阶段 2）。
    ///
    /// 目录没有内容摘要，所以只能用「在不在」判：
    ///
    /// | 证据 | 结论 |
    /// |---|---|
    /// | 新根在（是目录）、旧根不在 | 搬成了 → 补记提交 + 写 Base（新根目录 + 旧根墓碑） |
    /// | 新根在、旧根**也**在 | 极端异常（端点做了复制式改名）→ 人工，不得自动补记 |
    /// | 新根不在 | 没搬成 → 重扫重来（与文件级同一口径） |
    ///
    /// 第二行是**目录特有的**：文件级不可能出现「新旧都在」（改名的原子性保证），
    /// 但目录级的实现细节（SMB 上的目录改名会先建后删）确实有中间态窗口。
    /// 那时如果补记「已提交」+ 写旧根墓碑，下一轮会判定「旧根没东西了」，
    /// 而旧根其实还在 —— 墓碑会掩盖一个真实存在的目录。交给人看最稳。
    /// </summary>
    private static RecoveryDecision DecideDirectoryMove(PendingOperation operation, RecoveryEvidence evidence)
    {
        // 新根在（预期是目录）→ 搬成了。旧根还在时不得当成完成（见上面的说明）。
        if (evidence.TargetExists && evidence.TargetIsDirectory)
        {
            return evidence.MoveSourceExists
                ? RecoveryDecision.TargetChanged
                : RecoveryDecision.AlreadyCommitted;
        }

        // 新根在但不是目录（有人放了个同名文件）→ 目标被改。
        if (evidence.TargetExists)
        {
            return RecoveryDecision.TargetChanged;
        }

        // 新根不在 → 没搬成（或已被后续操作取代）→ 重扫重来。
        _ = operation;
        return RecoveryDecision.NothingToDo;
    }

    // ---------------------------------------------------------------- 复制类操作

    /// <summary>
    /// 行 1：正式目标已是预期新内容 → 补记提交记录，再幂等推进 Base。
    /// </summary>
    private async Task<RecoveryOutcome> CompleteCopyAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationTargetCommitted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationBaselineUpdated, ct).ConfigureAwait(false);

        baseChanges.Add(FileBaseEntry(operation, evidence));

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.AlreadyCommitted,
            retryable: false,
            rescan: false,
            message: "正式目标已是预期新内容，补记提交记录并幂等推进 Base。",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 改名就地搬移的「已提交」处理：补记提交记录，写 Base（新条目 + 旧墓碑）。
    ///
    /// ### 旧墓碑只在旧路径确实不在时才写
    ///
    /// 基线的墓碑说的是「这个路径已经确认删除」。旧文件还在时写墓碑，
    /// 下一轮会把它判成「B 侧多出来的文件」→ 反向拷回 A（把旧文件复活）。
    /// 所以旧路径还在时**不写**墓碑，让下一轮按正常删除结论处理。
    /// </summary>
    private async Task<RecoveryOutcome> CompleteMoveAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationTargetCommitted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationBaselineUpdated, ct).ConfigureAwait(false);

        baseChanges.Add(operation.MoveSourceIsDirectory
            ? DirectoryBaseEntry(operation, evidence)
            : FileBaseEntry(operation, evidence));

        if (operation.MoveSourcePath is { } moveSource && !evidence.MoveSourceExists)
        {
            baseChanges.Add(new ScanEntry
            {
                Path = moveSource,
                Kind = operation.MoveSourceIsDirectory ? EntryKind.Directory : EntryKind.File,
                Length = 0,
                LastWriteTimeUtc = DateTimeOffset.UtcNow,
                Attributes = operation.MoveSourceIsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
                IsTombstone = true,
                LastOperationId = operation.OperationId,
            });
        }

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.AlreadyCommitted,
            retryable: false,
            rescan: false,
            message: operation.MoveSourceIsDirectory
                ? "目录整棵搬已完成（新根已在、旧根已消失），补记提交记录并幂等推进 Base。"
                : "改名就地搬移已完成（新路径已是预期内容、旧路径已消失），补记提交记录并幂等推进 Base。",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 行 2：临时文件完整、目标仍是旧版 → 重放提交阶段。
    ///
    /// 提交阶段必须整体重放（含「旧目标移入回收区」），否则原子替换会静默覆盖旧版本
    /// （docs/experiments/08-commit-and-recovery.md 结论 1）。
    /// </summary>
    private async Task<RecoveryOutcome> ReplayCommitAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        var tempPath = evidence.Operation.TempPath;
        if (tempPath is null)
        {
            return await RequireManualAsync(operation, journal, "临时文件路径缺失，无法重放提交阶段。", ct).ConfigureAwait(false);
        }

        var target = EndpointFor(task, operation.Side);
        var result = await CommitProtocol
            .ExecuteAsync(target, BuildCommitRequest(operation, tempPath.Value), ct)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return await CommitFailedAsync(operation, journal, result.ErrorMessage ?? "重放提交阶段失败。", ct).ConfigureAwait(false);
        }

        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationTargetCommitted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationBaselineUpdated, ct).ConfigureAwait(false);

        baseChanges.Add(FileBaseEntry(operation, evidence));

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.ReplayCommit,
            retryable: false,
            rescan: false,
            message: "临时文件完整且目标仍是旧版，已重放提交阶段（旧目标已移入回收区）。",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 行 5：旧目标已进入回收区、新目标尚未提交 → 校验回收版本后继续提交。
    ///
    /// 提交失败必须回滚旧版本（不得留下空目标）；回滚失败则要求人工恢复。
    /// </summary>
    private async Task<RecoveryOutcome> ReplayCommitAfterRecycleAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        if (!evidence.RecycleMatchesOldVersion)
        {
            return await RequireManualAsync(operation, journal, "回收区里的旧版本与记录不匹配，禁止继续提交。", ct).ConfigureAwait(false);
        }

        var tempPath = operation.TempPath;
        if (tempPath is null)
        {
            return await RequireManualAsync(operation, journal, "临时文件路径缺失，无法继续提交。", ct).ConfigureAwait(false);
        }

        var target = EndpointFor(task, operation.Side);
        var result = await CommitProtocol
            .ExecuteAsync(target, BuildCommitRequest(operation, tempPath.Value), ct)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            // 提交失败：旧版本还在回收区（或冲突副本里），必须搬回正式路径，不留空目标。
            var restored = await TryRestoreOldVersionAsync(operation, evidence, target, ct).ConfigureAwait(false);

            return restored
                ? await CommitFailedAsync(operation, journal, $"继续提交失败，已把旧版本搬回正式路径：{result.ErrorMessage}", ct).ConfigureAwait(false)
                : await RequireManualAsync(operation, journal, $"继续提交失败且回滚失败，正式路径当前为空，旧版本仍在回收区：{result.ErrorMessage}", ct).ConfigureAwait(false);
        }

        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationTargetCommitted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationBaselineUpdated, ct).ConfigureAwait(false);

        baseChanges.Add(FileBaseEntry(operation, evidence));

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.ReplayCommitAfterRecycle,
            retryable: false,
            rescan: false,
            message: "旧版本已在回收区，校验通过后已继续提交。",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 行 5 的退化分支：新版本不可用而旧版本在回收区 → 回滚旧版本，不得留下空目标。
    /// </summary>
    private async Task<RecoveryOutcome> RestoreFromRecycleAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        if (!evidence.RecycleMatchesOldVersion && !evidence.AlternateIsOldVersion)
        {
            return await RequireManualAsync(operation, journal, "回收区（或冲突副本）里的旧版本与记录不匹配，禁止回滚。", ct).ConfigureAwait(false);
        }

        var target = EndpointFor(task, operation.Side);
        var restored = await TryRestoreOldVersionAsync(operation, evidence, target, ct).ConfigureAwait(false);

        if (!restored)
        {
            return await RequireManualAsync(operation, journal, "回滚旧版本失败：正式路径为空且旧版本仍在回收区，需要人工处理。", ct).ConfigureAwait(false);
        }

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.RestoreFromRecycle,
            retryable: true,
            rescan: true,
            message: "新版本不可用，已把旧版本从回收区搬回正式路径（不留空目标），等待重新扫描。",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 行 3 / 行 6：临时文件不可用 → 删除临时文件并记录处置结论。
    /// 绝不把半截文件当正式文件（实验八结论 2）。
    /// </summary>
    private async Task<RecoveryOutcome> DiscardTemporaryAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        bool retryable,
        bool rescan,
        CancellationToken ct)
    {
        var message = rescan
            ? "源端已变化且临时文件与预期不符，已丢弃临时文件，需重新扫描。"
            : "临时文件不完整，已删除临时文件并标记 Retryable。";

        var tempPath = evidence.TempPath;
        if (tempPath is not null && evidence.TempExists)
        {
            if (!_options.AllowTemporaryDeletion)
            {
                return await ResolveAsync(
                    operation,
                    journal,
                    RecoveryDecision.DiscardTemporaryRescan,
                    retryable: true,
                    rescan: true,
                    message: message + "（按配置未删除临时文件，仅记录）",
                    ct).ConfigureAwait(false);
            }

            var target = EndpointFor(task, operation.Side);
            try
            {
                await target.DeleteAsync(tempPath.Value, ct).ConfigureAwait(false);
            }
            catch (EndpointException ex)
            {
                // 删除失败不影响正确性：临时文件不会被当成正式文件，但必须如实报告。
                message += $"（临时文件删除失败：{ex.Message}）";
            }
        }

        return await ResolveAsync(
            operation,
            journal,
            rescan ? RecoveryDecision.DiscardTemporaryRescan : RecoveryDecision.DiscardTemporaryRetryable,
            retryable: retryable,
            rescan: rescan,
            message: message,
            ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- 目录与删除类操作

    /// <summary>目录创建的恢复判定。</summary>
    private static RecoveryDecision DecideDirectoryCreate(RecoveryEvidence evidence)
    {
        if (evidence.TargetExists)
        {
            // 目标已是目录：创建已完成（幂等）。
            return evidence.TargetIsDirectory
                ? RecoveryDecision.DirectoryCreated
                : RecoveryDecision.TargetChanged;
        }

        // 目标还不存在：源目录仍在就补建，否则等重扫。
        return evidence.SourceExists && evidence.SourceIsDirectory
            ? RecoveryDecision.DirectoryCreated
            : RecoveryDecision.Rescan;
    }

    /// <summary>目录回收（仅空目录移入回收区）的恢复判定。</summary>
    private static RecoveryDecision DecideDirectoryRecycle(RecoveryEvidence evidence)
    {
        // 源目录已经不在：删除动作已经完成（或被人删掉），补记完成即可。
        if (!evidence.TargetExists)
        {
            return RecoveryDecision.DirectoryRecycled;
        }

        if (!evidence.TargetIsDirectory)
        {
            return RecoveryDecision.TargetChanged;
        }

        // 目录还在：可以继续完成删除（前提是它仍然为空，由执行阶段复核）。
        return RecoveryDecision.DirectoryRecycled;
    }

    /// <summary>文件删除（先入回收区再删正式路径）的恢复判定。</summary>
    private static RecoveryDecision DecideFileDelete(RecoveryEvidence evidence)
    {
        if (!evidence.RecycleExists)
        {
            // 回收区里没有旧版本：删除动作没有真正开始过，不得凭猜测删正式路径。
            return evidence.TargetExists ? RecoveryDecision.Rescan : RecoveryDecision.FileDeleted;
        }

        if (!evidence.TargetExists)
        {
            return RecoveryDecision.FileDeleted;
        }

        // 正式路径还在：只有内容仍是预期旧版本时才能补删。
        return evidence.TargetIsOldVersion ? RecoveryDecision.FileDeleted : RecoveryDecision.TargetChanged;
    }

    /// <summary>目录创建恢复：补建目录并推进基线。</summary>
    private async Task<RecoveryOutcome> CompleteDirectoryCreateAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        var target = EndpointFor(task, operation.Side);

        if (!evidence.TargetExists)
        {
            try
            {
                await target.CreateDirectoryAsync(operation.Path, ct).ConfigureAwait(false);
            }
            catch (EndpointException ex)
            {
                return await CommitFailedAsync(operation, journal, $"补建目录失败：{ex.Message}", ct).ConfigureAwait(false);
            }
        }

        var after = await target.GetMetadataAsync(operation.Path, ct).ConfigureAwait(false);
        if (after is not { Kind: EntryKind.Directory })
        {
            return await RequireManualAsync(operation, journal, "目录创建后复核失败：目标不是目录。", ct).ConfigureAwait(false);
        }

        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationBaselineUpdated, ct).ConfigureAwait(false);

        baseChanges.Add(new ScanEntry
        {
            Path = operation.Path,
            Kind = EntryKind.Directory,
            Length = 0,
            LastWriteTimeUtc = after.LastWriteTimeUtc,
            Attributes = after.Attributes,
            LastOperationId = operation.OperationId,
        });

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.DirectoryCreated,
            retryable: false,
            rescan: false,
            message: "目录创建已落地，基线已推进。",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 目录回收恢复：完成「仅空目录移入回收区」的剩余步骤。
    /// 绝不递归删除目录：目录非空时只报告，不删除任何内容。
    /// </summary>
    private async Task<RecoveryOutcome> CompleteDirectoryRecycleAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        var target = EndpointFor(task, operation.Side);

        if (evidence.TargetExists)
        {
            if (!evidence.TargetIsDirectory)
            {
                return await RequireManualAsync(operation, journal, "目标路径已不是目录，拒绝继续删除。", ct).ConfigureAwait(false);
            }

            // 复核目录仍然为空：非空目录一律拒绝回收。
            var child = await FirstChildAsync(target, operation.Path, ct).ConfigureAwait(false);
            if (child is not null)
            {
                return await ResolveAsync(
                    operation,
                    journal,
                    RecoveryDecision.Rescan,
                    retryable: true,
                    rescan: true,
                    message: $"目录非空（含子项 {child}），拒绝回收，等待重新扫描。",
                    ct).ConfigureAwait(false);
            }

            // 回收占位目录是本次操作的唯一标识；缺失时补建（幂等）。
            if (operation.RecyclePath is { } recycle)
            {
                try
                {
                    await target.CreateRecyclePlaceholderAsync(recycle, ct).ConfigureAwait(false);
                }
                catch (EndpointException ex)
                {
                    return await CommitFailedAsync(operation, journal, $"创建回收占位目录失败：{ex.Message}", ct).ConfigureAwait(false);
                }
            }

            try
            {
                await target.DeleteEmptyDirectoryAsync(operation.Path, ct).ConfigureAwait(false);
            }
            catch (EndpointException ex)
            {
                return await CommitFailedAsync(operation, journal, $"删除空目录失败：{ex.Message}", ct).ConfigureAwait(false);
            }

            await AppendIfMissingAsync(journal, operation, StateRecordType.OperationSourceRemoved, ct).ConfigureAwait(false);
        }

        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.TombstoneRecorded, ct).ConfigureAwait(false);

        baseChanges.Add(DirectoryTombstone(operation));

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.DirectoryRecycled,
            retryable: false,
            rescan: false,
            message: "目录回收已完成（仅空目录），基线墓碑已推进。",
            ct).ConfigureAwait(false);
    }

    /// <summary>文件删除恢复：确认旧版本在回收区后补删正式路径并落墓碑。</summary>
    private async Task<RecoveryOutcome> CompleteFileDeleteAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        SyncTask task,
        IStateStore journal,
        List<ScanEntry> baseChanges,
        CancellationToken ct)
    {
        var target = EndpointFor(task, operation.Side);

        if (evidence.TargetExists)
        {
            try
            {
                await target.DeleteAsync(operation.Path, ct).ConfigureAwait(false);
            }
            catch (EndpointException ex)
            {
                return await CommitFailedAsync(operation, journal, $"删除正式路径失败：{ex.Message}", ct).ConfigureAwait(false);
            }
        }

        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationRecycled, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.OperationCompleted, ct).ConfigureAwait(false);
        await AppendIfMissingAsync(journal, operation, StateRecordType.TombstoneRecorded, ct).ConfigureAwait(false);

        baseChanges.Add(FileTombstone(operation));

        return await ResolveAsync(
            operation,
            journal,
            RecoveryDecision.FileDeleted,
            retryable: false,
            rescan: false,
            message: "文件删除已完成（旧版本在回收区），基线墓碑已推进。",
            ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- 记录与基线

    /// <summary>写恢复结论记录（RecoveryResolved），把操作标记为已收敛。</summary>
    private async Task<RecoveryOutcome> ResolveAsync(
        PendingOperation operation,
        IStateStore journal,
        RecoveryDecision decision,
        bool retryable,
        bool rescan,
        string message,
        CancellationToken ct)
    {
        await AppendAsync(journal, operation, StateRecordType.RecoveryResolved, decision, retryable, rescan, message, ct)
            .ConfigureAwait(false);

        return new RecoveryOutcome
        {
            OperationId = operation.OperationId,
            TaskId = operation.TaskId,
            Path = operation.Path.Value,
            Side = operation.Side,
            Action = operation.Action,
            Decision = decision,
            Resolved = true,
            Retryable = retryable,
            RequiresRescan = rescan,
            RequiresManualRecovery = false,
            Message = message,
        };
    }

    /// <summary>要求人工恢复：不猜测、不写文件系统，只记录原因。</summary>
    private async Task<RecoveryOutcome> RequireManualAsync(
        PendingOperation operation,
        IStateStore journal,
        string message,
        CancellationToken ct)
    {
        await AppendAsync(journal, operation, StateRecordType.RecoveryRequired, RecoveryDecision.RecoveryRequired, false, false, message, ct)
            .ConfigureAwait(false);

        return new RecoveryOutcome
        {
            OperationId = operation.OperationId,
            TaskId = operation.TaskId,
            Path = operation.Path.Value,
            Side = operation.Side,
            Action = operation.Action,
            Decision = RecoveryDecision.RecoveryRequired,
            Resolved = true,
            Retryable = false,
            RequiresRescan = false,
            RequiresManualRecovery = true,
            Message = message,
        };
    }

    /// <summary>提交失败：保留现场，下次启动重试（不写终态记录）。</summary>
    private async Task<RecoveryOutcome> CommitFailedAsync(
        PendingOperation operation,
        IStateStore journal,
        string message,
        CancellationToken ct)
    {
        await AppendAsync(journal, operation, StateRecordType.OperationFailed, RecoveryDecision.Undetermined, true, false, message, ct)
            .ConfigureAwait(false);

        return new RecoveryOutcome
        {
            OperationId = operation.OperationId,
            TaskId = operation.TaskId,
            Path = operation.Path.Value,
            Side = operation.Side,
            Action = operation.Action,
            Decision = RecoveryDecision.Undetermined,
            Resolved = false,
            Retryable = true,
            RequiresRescan = false,
            RequiresManualRecovery = false,
            Message = message,
        };
    }

    /// <summary>补记缺失的事务记录（已有则不重复写）。</summary>
    private static async Task AppendIfMissingAsync(
        IStateStore journal,
        PendingOperation operation,
        StateRecordType type,
        CancellationToken ct)
    {
        if (operation.Has(type))
        {
            return;
        }

        await AppendAsync(journal, operation, type, RecoveryDecision.Undetermined, false, false, null, ct).ConfigureAwait(false);
        operation.Records.Add(type);
    }

    /// <summary>写一条恢复相关的 journal 记录。</summary>
    private static async Task AppendAsync(
        IStateStore journal,
        PendingOperation operation,
        StateRecordType type,
        RecoveryDecision decision,
        bool retryable,
        bool rescan,
        string? detail,
        CancellationToken ct)
    {
        var payload = new RecoveryJournalPayload
        {
            Action = operation.Action,
            OperationId = operation.OperationId,
            Path = operation.Path.Value,
            TempPath = operation.TempPath?.Value,
            Decision = decision.ToString(),
            Retryable = retryable,
            RequiresRescan = rescan,
            Detail = detail,
            Side = operation.Side,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, EngineJsonContext.Default.RecoveryJournalPayload);
        await journal.AppendAsync(type, operation.TaskId, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>幂等推进 Base：Base 里已经是期望内容的不再重复写。</summary>
    private async Task<bool> AdvanceBaseAsync(
        SyncTask task,
        BaseStore? baseStore,
        List<ScanEntry> changes,
        CancellationToken ct)
    {
        if (baseStore is null || changes.Count == 0 || !_options.AllowBaseAdvance)
        {
            return false;
        }

        var comparison = ComparisonOf(task);

        // 同一路径多次变更时保留最后一条。
        var wanted = new Dictionary<string, ScanEntry>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            wanted[KeyOf(change.Path, comparison)] = change;
        }

        var existing = new Dictionary<string, ScanEntry>(StringComparer.Ordinal);
        await foreach (var entry in baseStore.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = KeyOf(entry.Path, comparison);
            if (wanted.ContainsKey(key))
            {
                existing[key] = entry;
            }
        }

        var toWrite = wanted.Values
            .Where(change => !SameEntry(existing.GetValueOrDefault(KeyOf(change.Path, comparison)), change))
            .OrderBy(change => change.Path, PathOrderComparer(comparison))
            .ToList();

        if (toWrite.Count == 0)
        {
            return false;
        }

        await baseStore.WriteAsync(ToStream(toWrite), ct).ConfigureAwait(false);
        return true;
    }

    private static async IAsyncEnumerable<ScanEntry> ToStream(IEnumerable<ScanEntry> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            await Task.CompletedTask;
        }
    }

    /// <summary>两条基线记录是否等价（幂等判定）。</summary>
    private static bool SameEntry(ScanEntry? existing, ScanEntry wanted) =>
        existing is not null
        && existing.Kind == wanted.Kind
        && existing.Length == wanted.Length
        && existing.IsTombstone == wanted.IsTombstone
        && string.Equals(existing.FullHash ?? string.Empty, wanted.FullHash ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string KeyOf(RelativePath path, StringComparison comparison) =>
        comparison == StringComparison.Ordinal ? path.Value : path.Value.ToUpperInvariant();

    private static IComparer<RelativePath> PathOrderComparer(StringComparison comparison) =>
        Comparer<RelativePath>.Create((left, right) => PathOrder.Compare(left, right, comparison));

    // ---------------------------------------------------------------- 辅助

    /// <summary>目标端：side 为 a / b。</summary>
    private static IFileSystemEndpoint EndpointFor(SyncTask task, string side) =>
        string.Equals(side, "a", StringComparison.OrdinalIgnoreCase) ? task.EndpointA : task.EndpointB;

    private static string OtherSide(string side) =>
        string.Equals(side, "a", StringComparison.OrdinalIgnoreCase) ? "b" : "a";

    /// <summary>
    /// 路径比较规则：任一端区分大小写就按区分大小写比较（与扫描/判定保持一致）。
    /// </summary>
    private static StringComparison ComparisonOf(SyncTask task)
    {
        var sensitive = task.EndpointA.Descriptor.Comparison.IsCaseSensitive
            || task.EndpointB.Descriptor.Comparison.IsCaseSensitive;

        return sensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    /// <summary>提交请求：临时文件 + 正式目标 + 旧版本的回收位置。</summary>
    private static CommitRequest BuildCommitRequest(PendingOperation operation, RelativePath tempPath) => new()
    {
        TemporaryPath = tempPath,
        TargetPath = operation.Path,
        RecyclePath = operation.RecyclePath,
        ExpectedLength = operation.ExpectedLength,
        ExpectedFullHash = operation.ExpectedHash ?? string.Empty,
    };

    /// <summary>
    /// 把旧版本搬回正式路径（不留空目标）。
    ///
    /// 旧版本可能在两个地方：
    /// - 回收区（覆盖协议：旧目标移入回收区）；
    /// - 冲突副本（KeepBoth：旧文件被改名到冲突副本）。
    /// </summary>
    private static async Task<bool> TryRestoreOldVersionAsync(
        PendingOperation operation,
        RecoveryEvidence evidence,
        IFileSystemEndpoint target,
        CancellationToken ct)
    {
        if (operation.RecyclePath is { } recycle && evidence.RecycleMatchesOldVersion)
        {
            try
            {
                var moved = await target.MoveFromRecycleAsync(recycle, operation.Path, ct).ConfigureAwait(false);
                return moved.Succeeded;
            }
            catch (EndpointException)
            {
                return false;
            }
        }

        if (operation.AlternateTargetPath is { } alternate && evidence.AlternateIsOldVersion)
        {
            try
            {
                var moved = await target.MoveAsync(alternate, operation.Path, replaceExisting: false, ct).ConfigureAwait(false);
                return moved.Succeeded;
            }
            catch (EndpointException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>目录下的第一个子项；目录为空返回 null。</summary>
    private static async Task<string?> FirstChildAsync(
        IFileSystemEndpoint endpoint,
        RelativePath directory,
        CancellationToken ct)
    {
        await foreach (var entry in endpoint.EnumerateAsync(directory, ct).ConfigureAwait(false))
        {
            return entry.Path.Value;
        }

        return null;
    }

    /// <summary>复制完成后的基线记录（内容摘要来自预期新内容）。</summary>
    private static ScanEntry FileBaseEntry(PendingOperation operation, RecoveryEvidence evidence) => new()
    {
        Path = operation.Path,
        Kind = EntryKind.File,
        Length = operation.ExpectedLength,
        LastWriteTimeUtc = evidence.TargetLastWriteTimeUtc,
        Attributes = FileAttributes.Normal,
        FullHash = operation.ExpectedHash,
        LastOperationId = operation.OperationId,
    };

    /// <summary>目录基线条目（目录没有内容指纹）。</summary>
    private static ScanEntry DirectoryBaseEntry(PendingOperation operation, RecoveryEvidence evidence) => new()
    {
        Path = operation.Path,
        Kind = EntryKind.Directory,
        Length = 0,
        LastWriteTimeUtc = evidence.TargetLastWriteTimeUtc,
        Attributes = FileAttributes.Directory,
        LastOperationId = operation.OperationId,
    };

    /// <summary>文件墓碑。</summary>
    private static ScanEntry FileTombstone(PendingOperation operation) => new()
    {
        Path = operation.Path,
        Kind = EntryKind.File,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UtcNow,
        Attributes = FileAttributes.Normal,
        IsTombstone = true,
        LastOperationId = operation.OperationId,
    };

    /// <summary>目录墓碑（目录没有内容指纹）。</summary>
    private static ScanEntry DirectoryTombstone(PendingOperation operation) => new()
    {
        Path = operation.Path,
        Kind = EntryKind.Directory,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UtcNow,
        Attributes = FileAttributes.Directory,
        IsTombstone = true,
        LastOperationId = operation.OperationId,
    };
}
