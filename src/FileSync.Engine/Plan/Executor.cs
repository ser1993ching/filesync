using FileSync.Abstractions;
using FileSync.Abstractions.Tasks;
using System.Buffers;
using System.Text.Json;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Scan;
using FileSync.Engine.State;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Index;
using FileSync.Storage.Recycle;

namespace FileSync.Engine.Plan;

/// <summary>执行器配置。</summary>
public sealed record ExecutionOptions
{
    /// <summary>复制缓冲大小（固定大小，禁止整文件进内存）。</summary>
    public int CopyBufferSize { get; init; } = ContentDigest.BufferSize;

    /// <summary>
    /// 单次计划允许删除的最大条目数（绝对阈值，FR-05）。
    /// 超过时拒绝执行整个计划并要求用户确认。
    /// </summary>
    public int MaxDeleteItems { get; init; } = 1000;

    /// <summary>
    /// 单次计划允许删除的最大比例（0-1，FR-05）。
    /// 超过时拒绝执行整个计划并要求用户确认。
    /// </summary>
    public double MaxDeleteRatio { get; init; } = 0.3;

    /// <summary>
    /// 比例熔断的最小删除条目数。
    ///
    /// 删除 1 个文件也是 100%，小规模删除不应被比例熔断拦住；
    /// 真正的“批量误删”一定同时超过绝对数阈值，这个下限只用来避免误伤小计划。
    /// </summary>
    public int MinDeleteItemsForRatio { get; init; } = 10;

    /// <summary>
    /// 用户已确认本次计划的删除规模（解除 FR-05 熔断）。
    /// 默认 false：宁可不删，也不静默删一大片。
    /// </summary>
    public bool DeleteFuseConfirmed { get; init; }

    /// <summary>
    /// A 侧回收区保留策略（字节上限 + 保留天数 + 单轮条数）。
    ///
    /// 逐侧各一份：两个端点可以落在**不同的卷**（本地盘 vs NAS 共享），
    /// 容量占用与清理节奏互不相干，用一份策略管两侧会让「谁先满」说不清。
    /// </summary>
    public RecycleCleanupPolicy RecycleCleanupA { get; init; } = new();

    /// <summary>B 侧回收区保留策略；语义同 <see cref="RecycleCleanupA"/>。</summary>
    public RecycleCleanupPolicy RecycleCleanupB { get; init; } = new();

    /// <summary>
    /// 基线变更外部排序时在内存里最多保留多少条目。
    /// 超过就写临时排序段并归并（内存不随计划规模增长）。
    /// </summary>
    public int MaxBaseChangeEntriesInMemory { get; init; } = 1024;

    /// <summary>
    /// 连续永久失败台账路径（可空）。
    ///
    /// 配了就把**可分类的永久失败**记进台账；同一键连续失败达到阈值后，
    /// 该路径不再进入计划（由计划器抑制），改列为需人工处理。
    /// 不配就完全不启用这个策略（单测里默认关闭）。
    /// </summary>
    public string? PermanentFailureLedgerPath { get; init; }

    /// <summary>
    /// 进度回报（可空）：每执行完一项报一次「已执行 N 项」。
    ///
    /// 用于 UI 的进度显示；不设就不报（默认）。上报绝不影响执行结论。
    /// </summary>
    public IProgress<SyncProgress>? Progress { get; init; }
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

    /// <summary>
    /// 执行成功后对基线产生的**额外**变更。
    ///
    /// 用在哪：改名就地搬移会同时产生两条基线变更 ——
    /// 「新路径写新条目」与「旧路径写墓碑」。
    /// 旧路径的基线记录如果不写，下一轮会自己收敛（两边都没了 → <c>DeleteBoth</c> →
    /// <c>RemoveBase</c>），但那要多一轮；顺手写掉更干净。
    /// </summary>
    public IReadOnlyList<ScanEntry> ExtraBaseEntries { get; init; } = [];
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

    /// <summary>
    /// 权限不足（<see cref="EndpointErrorKind.AccessDenied"/>）类失败：相对路径 + 目标侧（有界）。
    /// Host 用它向 UI 明示「哪些文件可访问但没有写入权限」。
    /// </summary>
    public IReadOnlyList<DeniedFileFailure> DeniedFiles { get; init; } = [];

    /// <summary>基线是否已推进。</summary>
    public required bool BaseAdvanced { get; init; }

    /// <summary>
    /// 是否因为删除熔断（FR-05）而拒绝执行。
    /// 为 true 时整个计划未执行任何一项，必须由用户确认后重试。
    /// </summary>
    public required bool RequiresConfirmation { get; init; }

    /// <summary>拒绝执行的原因（熔断时非空）。</summary>
    public string? RefusalReason { get; init; }

    /// <summary>
    /// 本轮是否由用户显式放行了删除熔断（<see cref="ExecutionOptions.DeleteFuseConfirmed"/>）。
    ///
    /// 与 <see cref="RequiresConfirmation"/> 是两个方向：后者说「熔断拦下了这一轮」，
    /// 这个说「用户自己把这道闸抬起来了」。审计报告与 CLI 都要如实写出来 ——
    /// 过几天回头查「那批文件到底是谁删的」时，这里往往是唯一线索。
    /// </summary>
    public bool DeleteFuseConfirmed { get; init; }
}

/// <summary>一条权限不足类执行失败：相对路径 + 被写入的那一侧（<c>"a"</c> / <c>"b"</c>）。</summary>
public sealed record DeniedFileFailure
{
    /// <summary>相对同步根的路径。</summary>
    public required string Path { get; init; }

    /// <summary>被写入的那一侧（<c>"a"</c> / <c>"b"</c>）。</summary>
    public required string Side { get; init; }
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

    /// <summary>
    /// 目标端预期旧版本的完整摘要（覆盖场景必填）。
    /// 恢复器据此判断「正式目标仍符合预期旧状态」（规范 §5 第 2、4 行）。
    /// </summary>
    public string? ExpectedTargetHash { get; init; }

    /// <summary>目标端预期旧版本的长度。</summary>
    public long ExpectedTargetLength { get; init; }

    /// <summary>目标端原本是否存在（false = 首次创建）。</summary>
    public bool TargetExpectedToExist { get; init; }

    public string? RecyclePath { get; init; }

    /// <summary>
    /// 冲突副本路径（KeepBoth 才有）：旧版本被改名到这里。
    /// 恢复器据此判断「旧版本是否还在冲突副本里」。
    /// </summary>
    public string? AlternateTargetPath { get; init; }

    /// <summary>
    /// 改名搬移的来源路径（目标端上的旧路径；只有 Move 动作才有）。
    ///
    /// 恢复器靠它找到「旧路径现在怎么样」，从而判断「搬成了没有」。
    /// </summary>
    public string? MoveSourcePath { get; init; }

    /// <summary>
    /// 这次搬移是不是**目录整棵搬**（阶段 2；只有 Move 动作才有）。
    ///
    /// 目录搬移没有内容指纹可复核，恢复器只能靠「目录还在不在」判断，
    /// 因此必须让它知道粒度（否则会拿文件的口径去判目录）。
    /// </summary>
    public bool MoveSourceIsDirectory { get; init; }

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

    private readonly ExecutionOptions _options;

    /// <summary>
    /// 复制缓冲池。
    ///
    /// 不用共享池（理由见 <see cref="ContentDigest"/> 的说明）：
    /// 共享池按核分栈，24 个逻辑核能留住几十个 128 KB 的大对象堆数组，
    /// 那是实打实的常驻内存。自建池只留 2 个槽（引擎的执行是串行的）。
    /// </summary>
    /// <remarks>
    /// 池的最大数组长度取 1 MB：<see cref="ExecutionOptions.CopyBufferSize"/> 默认 128 KB，
    /// 调用方配得更大时 <c>ArrayPool</c> 会退化成「每次新分配 + 归还时丢弃」，
    /// 行为仍然正确（不缓冲整文件的上限由 <see cref="ExecutionOptions.CopyBufferSize"/> 决定）。
    /// </remarks>
    private static readonly ArrayPool<byte> CopyBufferPool =
        ArrayPool<byte>.Create(maxArrayLength: 1024 * 1024, maxArraysPerBucket: 2);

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
        var deniedFiles = new List<DeniedFileFailure>();
        var total = 0;
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        // 删除熔断（FR-05）：先流式统计删除规模，超阈值就拒绝整个计划。
        // 宁可不做，也不静默删掉一大片；必须由用户确认后重试。
        var scale = await MeasurePlanAsync(planPath, ct).ConfigureAwait(false);
        var refusal = CheckDeleteFuse(scale);

        if (refusal is not null)
        {
            return new ExecutionSummary
            {
                TotalCount = scale.TotalCount,
                SucceededCount = 0,
                FailedCount = 0,
                SkippedCount = 0,
                FailedPaths = [],
                BaseAdvanced = false,
                RequiresConfirmation = true,
                RefusalReason = refusal,
                DeleteFuseConfirmed = _options.DeleteFuseConfirmed,
            };
        }

        // 基线变更必须按路径顺序写入临时索引（基线合并是两条有序流的线性归并）。
        // 但计划的**执行顺序**是「文件先于目录、目录后序」，不等于路径序，
        // 因此这里用有界外部排序把变更重新排成路径序（内存不随条目数增长）。
        var changesPath = planPath + ".base-changes";
        var spillDirectory = planPath + ".base-changes.spill";
        var comparison = ComparisonOf(task);
        var sorter = new DirectoryChildSorter(
            new ScanOptions
            {
                IndexDirectory = Path.GetDirectoryName(Path.GetFullPath(planPath)) ?? ".",
                SpillDirectory = spillDirectory,
                NameComparison = comparison,
                MaxEntriesInMemory = _options.MaxBaseChangeEntriesInMemory,
                MaxOpenRuns = 8,
            },
            Comparer<ScanEntry>.Create((left, right) => PathOrder.Compare(left.Path, right.Path, comparison)));

        var changeCount = 0;

        // 连续永久失败台账（可选）：只在真的发生永久失败时才落盘，
        // 一轮最多写一次（成功清零时不写）。
        var ledger = string.IsNullOrEmpty(_options.PermanentFailureLedgerPath)
            ? null
            : new PermanentFailureLedger(_options.PermanentFailureLedgerPath);
        var ledgerDirty = false;

        void FlushLedger()
        {
            if (ledger is not null && ledgerDirty)
            {
                ledger.Save();
                ledgerDirty = false;
            }
        }

        try
        {
            using var reader = PlanReader.Open(planPath);

            await foreach (var item in reader.ReadItemsAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                total++;

                var result = await ExecuteItemAsync(item, task, journal, ct).ConfigureAwait(false);

                // 进度：每执行完一项报一次（UI 侧自己限流）。
                // 回调坏了不许影响执行 —— 进度只是给人看的。
                if (_options.Progress is { } progress)
                {
                    try
                    {
                        progress.Report(new SyncProgress
                        {
                            Phase = SyncProgressPhase.Executing,
                            Completed = total,
                            Total = scale.TotalCount,
                            Detail = "执行计划",
                        });
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                    {
                    }
                }

                if (ledger is not null)
                {
                    var key = PermanentFailureLedger.KeyOf(
                        PermanentFailureLedger.SideOf(item.Direction),
                        item.Action,
                        item.RelativePath.Value);

                    if (result.Succeeded)
                    {
                        // 成功一次即清零（"连续"失败的计数到此为止）。
                        if (ledger.Clear(key))
                        {
                            ledgerDirty = true;
                        }
                    }
                    else if (result.RetryClass == RetryClass.Permanent
                        && result.ErrorKind != EndpointErrorKind.Unknown)
                    {
                        // 只记**能分类**的永久失败：Unknown 说明还没判断出是不是暂时问题，
                        // 证据不足就不降级为人工处理。
                        ledger.Record(
                            key,
                            result.ErrorKind ?? EndpointErrorKind.PermanentIo,
                            result.ErrorMessage ?? string.Empty,
                            DateTimeOffset.UtcNow);

                        ledgerDirty = true;
                    }
                }

                if (result.Succeeded)
                {
                    succeeded++;

                    if (result.BaseEntry is { } baseEntry)
                    {
                        await sorter.AddAsync(baseEntry, ct).ConfigureAwait(false);
                        changeCount++;
                    }

                    // 额外变更（如改名搬移的「旧路径墓碑」）。
                    foreach (var extra in result.ExtraBaseEntries)
                    {
                        await sorter.AddAsync(extra, ct).ConfigureAwait(false);
                        changeCount++;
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

                    if (result.ErrorKind == EndpointErrorKind.AccessDenied
                        && deniedFiles.Count < MaxReportedFailures)
                    {
                        deniedFiles.Add(new DeniedFileFailure
                        {
                            Path = item.RelativePath.Value,
                            Side = PermanentFailureLedger.SideOf(item.Direction),
                        });
                    }
                }
            }
        }
        catch
        {
            // 中途异常退出时，已经发生的永久失败也必须落盘（否则计数会丢）。
            FlushLedger();
            sorter.Dispose();
            throw;
        }

        FlushLedger();

        // 基线推进：先落 journal（已在各项里记录），再合并发布。
        var baseAdvanced = false;
        try
        {
            if (baseStore is not null && changeCount > 0)
            {
                var sorted = await sorter.CompleteAsync(ct).ConfigureAwait(false);
                await WriteSortedChangesAsync(changesPath, sorted, comparison, ct).ConfigureAwait(false);

                using var changeReader = ScanIndexReader.Open(changesPath, nameComparison: comparison);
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
                DeniedFiles = deniedFiles,
                BaseAdvanced = baseAdvanced,
                RequiresConfirmation = false,
                RefusalReason = null,
                DeleteFuseConfirmed = _options.DeleteFuseConfirmed,
            };
        }
        finally
        {
            sorter.Dispose();
            SafeDeleteLocalFile(changesPath);
            SafeDeleteDirectory(spillDirectory);
        }
    }

    /// <summary>
    /// 把排好序的基线变更写入临时索引。
    ///
    /// 基线合并是两条有序流的线性归并，因此变更必须严格递增；
    /// 同一路径出现多次时保留**最后一条**（与归并的“变更优先”语义一致）。
    /// </summary>
    private static async Task WriteSortedChangesAsync(
        string changesPath,
        IAsyncEnumerable<ScanEntry> sorted,
        StringComparison comparison,
        CancellationToken ct)
    {
        using var writer = new ScanIndexWriter(changesPath, Guid.NewGuid(), "base-changes");

        ScanEntry? pending = null;
        await foreach (var entry in sorted.WithCancellation(ct).ConfigureAwait(false))
        {
            if (pending is { } previous)
            {
                if (PathOrder.Compare(previous.Path, entry.Path, comparison) == 0)
                {
                    // 同路径：保留后一条。
                    pending = entry;
                    continue;
                }

                await writer.WriteAsync(previous, ct).ConfigureAwait(false);
            }

            pending = entry;
        }

        if (pending is not null)
        {
            await writer.WriteAsync(pending, ct).ConfigureAwait(false);
        }

        await writer.CompleteAsync(ct).ConfigureAwait(false);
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

    // ---------------------------------------------------------------- 单项执行

    /// <summary>计划里的删除规模（用于熔断判定）。</summary>
    private sealed record PlanScale
    {
        public required int TotalCount { get; init; }

        public required int DeleteCount { get; init; }
    }

    /// <summary>
    /// 流式统计计划的删除规模（FR-05 熔断）。
    /// 只计数，不缓存条目，内存与计划规模无关。
    /// </summary>
    private static async Task<PlanScale> MeasurePlanAsync(string planPath, CancellationToken ct)
    {
        var total = 0;
        var deletes = 0;

        using var reader = PlanReader.Open(planPath);
        await foreach (var item in reader.ReadItemsAsync(ct).ConfigureAwait(false))
        {
            total++;

            if (item.Action is SyncAction.DeleteToRecycle
                or SyncAction.DeletePermanent
                or SyncAction.DeleteDirectory
                or SyncAction.DeleteDirectoryPermanent)
            {
                deletes++;
            }
        }

        return new PlanScale { TotalCount = total, DeleteCount = deletes };
    }

    /// <summary>
    /// 删除熔断判定（FR-05）：删除比例或绝对数超阈值 → 拒绝执行并要求确认。
    /// 返回 null 表示可以执行。
    /// </summary>
    private string? CheckDeleteFuse(PlanScale scale)
    {
        if (_options.DeleteFuseConfirmed || scale.DeleteCount == 0)
        {
            return null;
        }

        if (scale.DeleteCount > _options.MaxDeleteItems)
        {
            return $"计划删除条目数 {scale.DeleteCount} 超过阈值 {_options.MaxDeleteItems}，拒绝执行并要求确认（FR-05）。";
        }

        if (_options.MaxDeleteRatio > 0
            && scale.DeleteCount >= _options.MinDeleteItemsForRatio
            && scale.TotalCount > 0)
        {
            var ratio = (double)scale.DeleteCount / scale.TotalCount;
            if (ratio > _options.MaxDeleteRatio)
            {
                return $"计划删除比例 {ratio:P1} 超过阈值 {_options.MaxDeleteRatio:P1}，拒绝执行并要求确认（FR-05）。";
            }
        }

        return null;
    }

    /// <summary>
    /// 按保留策略清理两侧端点的回收区（字节上限 + 保留天数双阈值）。
    ///
    /// 清理只删**没有 Operation 引用**的条目；每删一条写一条审计记录。
    /// </summary>
    public async Task<IReadOnlyList<RecycleCleanupReport>> CleanupRecycleAreaAsync(
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(journal);

        var referenced = await CollectReferencedOperationIdsAsync(journal, ct).ConfigureAwait(false);
        var reports = new List<RecycleCleanupReport>();

        foreach (var (endpoint, policy) in new[]
        {
            (task.EndpointA, _options.RecycleCleanupA),
            (task.EndpointB, _options.RecycleCleanupB),
        })
        {
            ct.ThrowIfCancellationRequested();

            var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = endpoint.Descriptor.StateRootPath });
            if (!area.IsAvailable)
            {
                continue;
            }

            var report = await area.CleanupAsync(
                policy,
                referenced,
                async (entry, token) =>
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(
                        new RecycleCleanupPayload
                        {
                            OperationId = entry.OperationId,
                            RecyclePath = entry.Path.Value,
                            Length = entry.Length,
                        },
                        EngineJsonContext.Default.RecycleCleanupPayload);

                    await journal.AppendAsync(StateRecordType.RecycleEntryPurged, task.TaskId, payload, token)
                        .ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            reports.Add(report);
        }

        return reports;
    }

    /// <summary>
    /// 收集仍被引用的 OperationId：journal 里处于「已准备未完成」状态的操作。
    /// 这些操作的回收条目不得被清理（误删保护）。
    /// </summary>
    private static async Task<HashSet<string>> CollectReferencedOperationIdsAsync(
        IStateStore journal,
        CancellationToken ct)
    {
        var prepared = new HashSet<string>(StringComparer.Ordinal);
        var completed = new HashSet<string>(StringComparer.Ordinal);

        // 只需要这五种记录的载荷（2026-12-25 内存优化）：
        // 整本重放时不再为其它上万条记录物化载荷。
        var policy = JournalReplayPolicy.PayloadTypes(
            [
                StateRecordType.OperationPrepared,
                StateRecordType.OperationRecycled,
                StateRecordType.OperationRecyclePlaceholderCreated,
                StateRecordType.OperationSourceRemoved,
                StateRecordType.OperationCompleted,
            ],
            materializeTaskId: false);

        await foreach (var record in journal.ReplayAsync(0, policy, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            var operationId = ReadOperationId(record.Payload);
            if (string.IsNullOrEmpty(operationId))
            {
                continue;
            }

            if (record.Type == StateRecordType.OperationPrepared
                || record.Type == StateRecordType.OperationRecycled
                || record.Type == StateRecordType.OperationRecyclePlaceholderCreated
                || record.Type == StateRecordType.OperationSourceRemoved)
            {
                prepared.Add(operationId);
            }
            else if (record.Type == StateRecordType.OperationCompleted)
            {
                completed.Add(operationId);
            }
        }

        prepared.ExceptWith(completed);
        return prepared;
    }

    private static string? ReadOperationId(ReadOnlyMemory<byte> payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("OperationId", out var value)
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>回收区清理的审计载荷。</summary>
    internal sealed record RecycleCleanupPayload
    {
        public required string OperationId { get; init; }

        public required string RecyclePath { get; init; }

        public required long Length { get; init; }
    }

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
                SyncAction.Move => item.MoveSourceIsDirectory
                    ? await ExecuteDirectoryMoveAsync(item, task, journal, ct).ConfigureAwait(false)
                    : await ExecuteMoveAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.KeepBoth => await ExecuteKeepBothAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.DeleteToRecycle => await ExecuteDeleteAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.AdoptBase => await ExecuteAdoptBaseAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.RemoveBase => await ExecuteRemoveBaseAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.CreateDirectory => await ExecuteCreateDirectoryAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.DeleteDirectory => await ExecuteDeleteDirectoryAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.DeletePermanent => await ExecuteDeletePermanentAsync(item, task, journal, ct).ConfigureAwait(false),
                SyncAction.DeleteDirectoryPermanent => await ExecuteDeleteDirectoryPermanentAsync(item, task, journal, ct).ConfigureAwait(false),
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
    /// 改名就地搬移：目标端**原地改名**（不重传内容）。
    ///
    /// ### 固定顺序（每一步都可重放）
    ///
    /// 1. <c>OperationPrepared</c>（目的地 = 新路径）；
    /// 2. 复核**源端**（新路径那一侧）：仍在、是文件、长度 / 修改时间 / 文件身份与预期一致
    ///    （**元数据级**，不读内容 —— 理由见下面「为什么源端只查元数据」）；
    /// 3. 复核**目标端**：新路径必须不存在；旧路径必须存在、是文件、完整指纹与预期一致
    ///    （**内容级** —— 这一侧是我们要动的）；
    /// 4. <c>MoveAsync</c>（旧路径 → 新路径，<c>replaceExisting: false</c>，**绝不覆盖**）；
    /// 5. 复核：新路径存在且是文件、长度一致，旧路径已消失；
    /// 6. <c>OperationCompleted</c> → 旧路径 <c>TombstoneRecorded</c>；
    /// 7. 基线：新路径写新条目，旧路径写墓碑。
    ///
    /// ### 为什么源端只查元数据，目标端要算完整摘要
    ///
    /// **判据：改哪一侧，就对那一侧做内容级证明；只读的那一侧，元数据够了。**
    ///
    /// - **目标端**（第 3 步）：我们要动它（改名）。用户在扫描后改了旧路径上的文件时，
    ///   没有这一遍就会把被改过的文件搬到新路径，下一轮的复制再把它盖掉 →
    ///   **用户的编辑被悄悄回退**。今天的流程里这个编辑是被「删前校验」挡住的
    ///   （拒绝删除、报错、用户看得见），所以这一遍保留它**不增加任何成本**。
    /// - **源端**（第 2 步）：我们只读、不动它。源端变了的后果是**可自愈**的：
    ///   基线记的仍然是「目标端持有扫描时那份」（所以基线始终是对的），
    ///   下一轮扫描算出源端的新摘要 → 三方判定看到「源端变了、目标端没变」
    ///   → 把新内容同步过去 → 收敛。**不丢数据**。
    ///   而算一遍完整摘要意味着再把整个文件读一遍 —— 那正是本特性要消灭的动作
    ///   （NAS 在源端时，这一下就是整个文件从 NAS 拉回来）。
    ///
    /// ### 为什么第 3 步要再读一遍旧文件
    ///
    /// <c>FileMetadata</c> 里没有内容摘要（只有长度与修改时间）。
    /// 「旧文件是不是计划里那份」只能靠 OpenRead + 摘要算一遍证明
    /// （与 <see cref="ValidateTargetPreconditionAsync"/> 同一做法）。
    /// 这一步是**搬得对不对**的唯一硬保证：搬错了就是把两份不同内容当成一份
    /// （那比多一份回收区副本严重得多）。
    ///
    /// ### 为什么第 5 步不再算一遍摘要
    ///
    /// 搬移前后是**同一个文件**（同卷改名不改字节），第 3 步刚证明过它的摘要。
    /// 再读一遍证明不了新信息，却要多付一次全文读 —— 大文件时这一读就是主要成本。
    /// 第 5 步只复核「搬移真的发生了」（新路径在、旧路径没了、长度对）。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteMoveAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var source = item.Direction == PlanDirection.ToB ? task.EndpointA : task.EndpointB;
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        if (item.MoveSourcePath is not { } moveSource)
        {
            return Skipped(item, "搬移项缺少来源路径（旧路径）。");
        }

        // 1. Prepared：先把意图落 journal。
        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        // 2. 复核源端：**元数据级**（长度 + 修改时间 + 文件身份）。
        //
        // ### 为什么源端只查元数据，不算完整摘要
        //
        // 搬移在**目标端**改名，源端我们只读、根本不动它。
        // 源端复核要回答的只有一个问题：「源端是不是已经变了？」
        // 而「变了」的后果是可自愈的：
        //
        // - 基线写的是**扫描时**那份摘要（= 搬过去的那份内容的摘要），**基线始终是对的**；
        // - 下一轮扫描会算出源端的新摘要 → 三方判定看到「源端变了、目标端没变」
        //   → 把源端的新内容同步过去 → 收敛。
        //
        // 也就是说，源端变了最坏的结果是「这一轮搬了旧内容，下一轮变成一次复制」，
        // **不丢数据**。而算一遍完整摘要意味着再把整个文件读一遍 ——
        // 那正是本特性要消灭的动作（NAS 在源端时，这一下就是整个文件从 NAS 拉回来）。
        //
        // 目标端那一侧仍然做**内容级**复核（见第 3 步）：那一侧是我们要动的，
        // 用户在扫描后改了旧路径上的文件时，必须挡住。
        var sourceMeta = await source.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (sourceMeta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"源端已不存在：{item.RelativePath}");
        }

        if (sourceMeta.Kind != EntryKind.File)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"源路径已变成目录，拒绝搬移：{item.RelativePath}");
        }

        if (item.ExpectedLength > 0 && sourceMeta.Length != item.ExpectedLength)
        {
            return Failed(
                item,
                EndpointErrorKind.PermanentIo,
                $"源端长度已变化（计划 {item.ExpectedLength}，实际 {sourceMeta.Length}）。");
        }

        var expectedSource = item.ExpectedSourceFingerprint;
        if (expectedSource is not { Kind: FingerprintKind.Full } || string.IsNullOrEmpty(expectedSource.Value))
        {
            return Failed(item, EndpointErrorKind.PermanentIo, "计划缺少源端完整指纹，拒绝搬移。");
        }

        // 文件身份：可用时额外比较（与 ValidateTargetPreconditionAsync 同一做法）。
        if (item.ExpectedSourceFileId is { Length: > 0 } expectedSourceFileId
            && sourceMeta.FileId is { Length: > 0 } actualSourceFileId
            && !string.Equals(expectedSourceFileId, actualSourceFileId, StringComparison.Ordinal))
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"源端文件身份已变化，拒绝搬移：{item.RelativePath}");
        }

        // 修改时间：扫完之后源端被改过（哪怕长度没变）→ 不搬，下一轮重做。
        if (item.ExpectedSourceLastWriteTimeUtc is { } expectedSourceMtime
            && sourceMeta.LastWriteTimeUtc != expectedSourceMtime)
        {
            return Failed(
                item,
                EndpointErrorKind.PermanentIo,
                $"源端修改时间已变化（计划 {expectedSourceMtime:O}，实际 {sourceMeta.LastWriteTimeUtc:O}），拒绝搬移。");
        }

        // 3. 复核目标端。
        //
        // 3a. 新路径必须不存在（replaceExisting: false，无覆盖 —— 绝不覆盖别人刚写的文件）。
        var newMeta = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (newMeta is not null)
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                $"目标端新路径已存在，拒绝搬移（不得覆盖）：{item.RelativePath}",
                ct).ConfigureAwait(false);
        }

        // 3b. 旧路径必须存在、是文件、且内容仍是计划里那份。
        var oldMeta = await target.GetMetadataAsync(moveSource, ct).ConfigureAwait(false);
        if (oldMeta is null)
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                $"目标端旧路径已不存在：{moveSource}",
                ct).ConfigureAwait(false);
        }

        if (oldMeta.Kind != EntryKind.File)
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                $"目标端旧路径已不是文件，拒绝搬移：{moveSource}",
                ct).ConfigureAwait(false);
        }

        var expectedOld = item.ExpectedTargetFingerprint;
        if (expectedOld is not { Kind: FingerprintKind.Full } || string.IsNullOrEmpty(expectedOld.Value))
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                "计划缺少旧文件完整指纹，拒绝搬移。",
                ct).ConfigureAwait(false);
        }

        if (oldMeta.Length != expectedOld.Length)
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                $"目标端旧文件长度已变化（计划 {expectedOld.Length}，实际 {oldMeta.Length}），拒绝搬移。",
                ct).ConfigureAwait(false);
        }

        var oldDigest = await DigestOfAsync(target, moveSource, ct).ConfigureAwait(false);
        if (!ContentDigest.Matches(expectedOld.Value, oldDigest))
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                "目标端旧文件内容已变化，拒绝搬移。",
                ct).ConfigureAwait(false);
        }

        // 4. 搬：旧路径 → 新路径。
        var move = await target.MoveAsync(moveSource, item.RelativePath, replaceExisting: false, ct)
            .ConfigureAwait(false);

        if (!move.Succeeded)
        {
            return await FallbackToCopyAndDeleteAsync(
                item, task, journal, source, target, sourceMeta, moveSource, side,
                $"搬移失败：{move.ErrorMessage ?? "未知原因"}",
                ct).ConfigureAwait(false);
        }

        // 5. 复核：搬移真的发生了。
        var after = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (after is null || after.Kind != EntryKind.File)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"搬移后新路径复核失败：{item.RelativePath}");
        }

        if (item.ExpectedLength > 0 && after.Length != item.ExpectedLength)
        {
            return Failed(
                item,
                EndpointErrorKind.PermanentIo,
                $"搬移后新路径长度 {after.Length} 与预期 {item.ExpectedLength} 不一致。");
        }

        var stillThere = await target.GetMetadataAsync(moveSource, ct).ConfigureAwait(false);
        if (stillThere is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"搬移后旧路径仍然存在，搬移未确认：{moveSource}");
        }

        // 6. 完成 → 旧路径墓碑。
        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        // 旧路径的墓碑记录写的是**旧路径**（路径覆盖：这一条讲的是「旧路径没了」）。
        await AppendAsync(
            journal,
            StateRecordType.TombstoneRecorded,
            task.TaskId,
            item,
            moveSource,
            side,
            null,
            null,
            ct,
            pathOverride: moveSource.Value).ConfigureAwait(false);

        // 7. 基线：新路径写新条目，旧路径写墓碑。
        var baseEntry = new ScanEntry
        {
            Path = item.RelativePath,
            Kind = EntryKind.File,
            Length = after.Length,
            LastWriteTimeUtc = sourceMeta.LastWriteTimeUtc,
            Attributes = after.Attributes,
            FileId = after.FileId ?? sourceMeta.FileId,
            FullHash = expectedSource.Value,
            LastOperationId = item.OperationId,
        };

        var oldTombstone = new ScanEntry
        {
            Path = moveSource,
            Kind = EntryKind.File,
            Length = 0,
            LastWriteTimeUtc = DateTimeOffset.UtcNow,
            Attributes = FileAttributes.Normal,
            IsTombstone = true,
            LastOperationId = item.OperationId,
        };

        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = baseEntry,
            ExtraBaseEntries = [oldTombstone],
        };
    }

    /// <summary>
    /// 目录整棵搬（阶段 2）：一次系统调用把目标端一整棵子树改名。
    ///
    /// ### 为什么值得单独一条路径
    ///
    /// 文件级搬移（<see cref="ExecuteMoveAsync"/>）每个文件付一次「复核 + 改名 + 复核」。
    /// 一棵 10 万文件的目录改名，文件级要付 30 万次远端往返（SMB 上就是几十万次网络操作）；
    /// 目录级只要一次 <see cref="IFileSystemEndpoint.MoveDirectoryAsync"/>。
    ///
    /// ### 复核查什么（目录没有内容摘要）
    ///
    /// 1. **源端新根**必须存在且是目录。
    /// 2. **目标端新根**必须不存在（端点不提供目录覆盖语义）。
    /// 3. **目标端旧根**必须存在且是目录。
    /// 4. 搬完复核：新根在（是目录）、旧根没了。
    ///
    /// ### 为什么不在执行层枚举成员
    ///
    /// 「整棵子树的每个成员都对得上」已是**改写层**（<c>RenameMoveRewriter</c> 目录组门）的结论；
    /// 执行层若再枚举 10 万条成员就是 10 万次远端往返，把阶段 2 的收益吃光，故不复核。
    /// 残留风险与 §136.4 同口径：扫描→执行窗口内目标端旧根下被改/新增的内容会随整棵搬走，
    /// 下一轮扫描由三方判定按冲突策略（默认 KeepBoth）处理，不静默覆盖。
    ///
    /// ### 失败不降级
    ///
    /// 目录级失败（子树对不上、跨卷、权限）**不**退回逐文件搬 ——
    /// 那会把「一次调用」变成「十万次调用」，代价反而更大。
    /// 目录组在改写层就已经整组放弃的条件是「成员级判定不成立」，
    /// 走到执行层说明判定已成立；这里失败说明**环境变了**，交给下一轮重扫。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteDirectoryMoveAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var source = item.Direction == PlanDirection.ToB ? task.EndpointA : task.EndpointB;
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        if (item.MoveSourcePath is not { } oldRoot)
        {
            return Skipped(item, "目录搬移项缺少来源路径（旧根）。");
        }

        var newRoot = item.RelativePath;

        // 1. Prepared：先把意图落 journal（含「这是目录搬」的粒度标记）。
        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, newRoot, side, null, ct)
            .ConfigureAwait(false);

        // 2. 复核源端：新根必须是目录（源端整棵子树还在）。
        var sourceMeta = await source.GetMetadataAsync(newRoot, ct).ConfigureAwait(false);
        if (sourceMeta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"源端目录已不存在：{newRoot}");
        }

        if (sourceMeta.Kind != EntryKind.Directory)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"源路径已不是目录，拒绝目录搬移：{newRoot}");
        }

        // 3. 复核目标端：新根必须不存在（不得覆盖）。
        var newMeta = await target.GetMetadataAsync(newRoot, ct).ConfigureAwait(false);
        if (newMeta is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目标端新目录已存在，拒绝目录搬移（不得覆盖）：{newRoot}");
        }

        // 4. 复核目标端：旧根必须存在且是目录。
        var oldMeta = await target.GetMetadataAsync(oldRoot, ct).ConfigureAwait(false);
        if (oldMeta is null)
        {
            return Failed(item, EndpointErrorKind.NotFound, $"目标端旧目录已不存在：{oldRoot}");
        }

        if (oldMeta.Kind != EntryKind.Directory)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目标端旧路径已不是目录，拒绝目录搬移：{oldRoot}");
        }

        // 5. 搬：一次性整棵改名。
        var move = await target.MoveDirectoryAsync(oldRoot, newRoot, ct).ConfigureAwait(false);
        if (!move.Succeeded)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目录搬移失败：{move.ErrorMessage ?? "未知原因"}");
        }

        // 6. 复核：新根在、旧根没了（目录没有内容摘要可对，只核对新根存在且为目录）。
        var after = await target.GetMetadataAsync(newRoot, ct).ConfigureAwait(false);
        if (after is null || after.Kind != EntryKind.Directory)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目录搬移后新根复核失败：{newRoot}");
        }

        var stillThere = await target.GetMetadataAsync(oldRoot, ct).ConfigureAwait(false);
        if (stillThere is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目录搬移后旧根仍然存在，搬移未确认：{oldRoot}");
        }

        // 7. 完成 → 旧根墓碑。
        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, newRoot, side, null, ct)
            .ConfigureAwait(false);

        await AppendAsync(
            journal,
            StateRecordType.TombstoneRecorded,
            task.TaskId,
            item,
            oldRoot,
            side,
            null,
            null,
            ct,
            pathOverride: oldRoot.Value).ConfigureAwait(false);

        // 8. 基线：新根写目录条目，旧根写墓碑。
        var baseEntry = new ScanEntry
        {
            Path = newRoot,
            Kind = EntryKind.Directory,
            Length = 0,
            LastWriteTimeUtc = sourceMeta.LastWriteTimeUtc,
            Attributes = after.Attributes,
            FileId = after.FileId ?? sourceMeta.FileId,
            LastOperationId = item.OperationId,
        };

        var oldTombstone = new ScanEntry
        {
            Path = oldRoot,
            Kind = EntryKind.Directory,
            Length = 0,
            LastWriteTimeUtc = DateTimeOffset.UtcNow,
            Attributes = FileAttributes.Directory,
            IsTombstone = true,
            LastOperationId = item.OperationId,
        };

        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, task.TaskId, item, newRoot, side, null, ct)
            .ConfigureAwait(false);

        return new ExecutionItemResult
        {
            Item = item,
            Succeeded = true,
            ErrorKind = null,
            ErrorMessage = null,
            RetryClass = RetryClass.None,
            BaseEntry = baseEntry,
            ExtraBaseEntries = [oldTombstone],
        };
    }


    /// <summary>
    /// 搬移失败后的**回退**：退回今天的「复制 + 永久删旧路径」。
    ///
    /// ### 为什么必须做
    ///
    /// 不做回退的话，「搬移」就成了一个**新的失败模式**：
    /// 跨卷、端点不支持改名、权限不足 —— 这些在复制路径上根本不是问题，
    /// 有了搬移却变成整轮同步失败。
    ///
    /// ### 回退的语义 = 今天的行为
    ///
    /// 1. **复制**：源端新路径 → 目标端新路径（复用 <see cref="CopyAndCommitAsync"/>）；
    /// 2. **永久删旧路径**：审计先行 → 删除 → 复核旧路径已消失
    ///    （复用 <see cref="ExecuteDeletePermanentAsync"/>，它自带审计先行与墓碑）。
    ///
    /// ### 审计不能丢
    ///
    /// 旧文件是被直接删掉的（不进回收区），审计记录是它唯一的证据来源。
    ///
    /// ### 源端变了不走回退
    ///
    /// 源端内容变了 = 本轮计划的前提不成立（回退的复制会因为摘要对不上而失败）。
    /// 这种情况直接失败，等下一轮重扫 —— 那一轮会拿到新鲜观察。
    /// </summary>
    private async Task<ExecutionItemResult> FallbackToCopyAndDeleteAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        IFileSystemEndpoint source,
        IFileSystemEndpoint target,
        FileMetadata sourceMeta,
        RelativePath moveSource,
        string side,
        string reason,
        CancellationToken ct)
    {
        // 目标端新路径必须仍然不存在：不得覆盖别人刚写进去的文件。
        var existing = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"回退复制拒绝覆盖已存在的新路径：{item.RelativePath}");
        }

        var copyItem = item with
        {
            Action = SyncAction.Copy,
            AlternateTargetPath = null,
            TargetExpectedToExist = false,
            ExpectedTargetFingerprint = null,
            ExpectedTargetFileId = null,
            MoveSourcePath = null,
            RenameCleanup = false,
            RecyclePath = null,
        };

        var copy = await CopyAndCommitAsync(
            copyItem, task, journal, source, target, sourceMeta, item.RelativePath, side, ct)
            .ConfigureAwait(false);

        if (!copy.Succeeded)
        {
            return copy;
        }

        var deleteItem = item with
        {
            Action = SyncAction.DeletePermanent,
            RelativePath = moveSource,
            MoveSourcePath = null,
            ExpectedSourceFingerprint = null,
            ExpectedTargetFingerprint = item.ExpectedTargetFingerprint,
            ExpectedTargetFileId = item.ExpectedTargetFileId,
            TargetExpectedToExist = true,
            RecyclePath = null,
        };

        var deletion = await ExecuteDeletePermanentAsync(deleteItem, task, journal, ct).ConfigureAwait(false);

        if (!deletion.Succeeded)
        {
            // 复制已经落地，但旧路径没删掉 → 旧路径还在，这活没干完。
            // 整体算失败（不许把「旧文件还在」说成成功）。
            // 下一轮会自己收敛：新路径两边都在且内容相同 → 接纳为共同基线；
            // 旧路径 → 删除结论。
            return Failed(
                item,
                deletion.ErrorKind ?? EndpointErrorKind.PermanentIo,
                $"回退后删除旧路径失败（旧路径仍在）：{deletion.ErrorMessage}");
        }

        return copy with
        {
            Item = item,
            ExtraBaseEntries = deletion.BaseEntry is { } tombstone ? [tombstone] : [],
        };
    }

    /// <summary>算一个端点上某个文件的完整摘要。</summary>
    private static async Task<string> DigestOfAsync(
        IFileSystemEndpoint endpoint,
        RelativePath path,
        CancellationToken ct)
    {
        await using var stream = await endpoint.OpenReadAsync(path, ct).ConfigureAwait(false);
        return ContentDigest.OfStream(stream, ct);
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

    /// <summary>同一路径最多保留的冲突副本代数（超过就报失败，交人工处理，绝不覆盖旧副本）。</summary>
    private const int MaxConflictCopyOrdinal = 64;

    /// <summary>把名字放到指定路径的同目录下。</summary>
    private static RelativePath SiblingPath(RelativePath path, string name) =>
        path.Parent.IsRoot
            ? RelativePath.Parse(name)
            : RelativePath.Parse(path.Parent.Value + RelativePath.Separator + name);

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
            // 冲突副本的位置必须唯一：同一路径反复冲突时，第一份副本还躺在原地，
            // 固定名字会让后面的项永远失败（计划里一直挂着一条失败项）。
            // 这里按序号换一个名字，序号从 1 开始，与原命名完全兼容。
            var ordinal = 1;
            while (await target.GetMetadataAsync(conflictPath, ct).ConfigureAwait(false) is not null)
            {
                ordinal++;
                if (ordinal > MaxConflictCopyOrdinal)
                {
                    return Failed(item, EndpointErrorKind.PermanentIo, $"冲突副本位已达上限：{conflictPath}");
                }

                conflictPath = SiblingPath(item.RelativePath, ReservedPaths.ConflictFileName(item.RelativePath.Name, side, ordinal));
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

    /// <summary>
    /// 文件删除：入回收区 → journal 记 Recycled → 确认正式路径已消失 → 墓碑（规范 §4.2）。
    ///
    /// 固定顺序（每一步都可重放）：
    /// 1. <c>OperationPrepared</c>（含回收位置）；
    /// 2. 移入回收区（同一卷改名，不是删除）；
    /// 3. 验证回收对象存在；
    /// 4. <c>OperationRecycled</c>：内容已在回收区里，这是删除事务的提交点；
    /// 5. 确认正式路径已不存在（端点没真正移走时补删一次）；
    /// 6. <c>OperationCompleted</c> → <c>TombstoneRecorded</c> → 推进基线墓碑。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteDeleteAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";
        var recyclePath = item.RecyclePath ?? RecyclePathOf(item.RelativePath, item.OperationId);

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

        // 端点必须具备回收语义，否则不得删除（没有回收区就等于永久删除）。
        if (string.IsNullOrEmpty(target.RecycleRootPath))
        {
            return Failed(item, EndpointErrorKind.UnsupportedCapability, "端点未配置回收区，拒绝删除（不得永久删除）。");
        }

        // 2. 移入回收区（移动，不是删除）。
        try
        {
            await target.MoveToRecycleAsync(item.RelativePath, recyclePath, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            return Failed(item, ex.Kind, $"移入回收区失败：{ex.Message}");
        }

        // 3. 验证回收对象存在（§4.2：移入回收区后验证回收对象存在）。
        var recycled = await target.GetRecycleMetadataAsync(recyclePath, ct).ConfigureAwait(false);
        if (recycled is null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, "回收区里找不到刚回收的旧版本，删除未确认。");
        }

        // 4. 提交点：内容已在回收区里。
        await AppendAsync(journal, StateRecordType.OperationRecycled, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        // 5. 确认正式路径已不存在；端点没真正移走时补删一次（可重放）。
        var remaining = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (remaining is not null)
        {
            try
            {
                await target.DeleteAsync(item.RelativePath, ct).ConfigureAwait(false);
            }
            catch (EndpointException ex)
            {
                return Failed(item, ex.Kind, $"正式路径仍然存在且删除失败：{ex.Message}");
            }
        }

        // 6. 完成 → 墓碑。
        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var tombstoneEntry = Tombstone(item, side);
        await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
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
    /// 目录删除：仅空目录移入回收区，绝不递归删除（`docs/目录同步与事务语义.md` §5.2）。
    ///
    /// 固定顺序（每一步都可重放）：
    /// 1. 端点能力门禁：没有「仅空目录」语义的端点直接拒绝，不得用递归删除降级；
    /// 2. <c>OperationPrepared</c>（含源路径与回收路径）；
    /// 3. 复核目标仍是目录，且**确实为空**（非空或含未知/冲突子项一律拒绝）；
    /// 4. 创建本次操作唯一的回收占位目录 → <c>OperationRecyclePlaceholderCreated</c>；
    /// 5. 非递归删除源空目录 → <c>OperationSourceRemoved</c>；
    /// 6. <c>OperationCompleted</c> → <c>TombstoneRecorded</c> → 推进目录墓碑。
    ///
    /// 失败时只清理**本操作创建的空占位**，不得动源目录内容。
    /// </summary>
    /// <summary>
    /// 永久删除文件（该侧策略为 DeleteMode.Permanent）。
    ///
    /// 与回收删除的区别只有一处：没有「旧版本已进回收区」这个提交点，
    /// 因此**先落审计记录再删** —— 删完之后没有任何东西能说明这里原来有什么。
    /// 其余顺序与回收删除一致（Prepared → 前置校验 → 删除 → 复核 → Completed → 墓碑），
    /// 这样崩溃恢复的收敛路径与回收删除保持一致：删除已发生但墓碑没写时，
    /// 下一轮扫描会重新得到同一条删除判定，走「目标已不在」分支补写墓碑。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteDeletePermanentAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var targetMeta = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (targetMeta is null)
        {
            var gone = Tombstone(item, side);
            await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
                .ConfigureAwait(false);

            return new ExecutionItemResult
            {
                Item = item,
                Succeeded = true,
                ErrorKind = null,
                ErrorMessage = null,
                RetryClass = RetryClass.None,
                BaseEntry = gone,
            };
        }

        // 执行前复核目标身份与内容：文件已变化时不得按旧计划删除。
        var targetError = await ValidateTargetPreconditionAsync(item, target, item.RelativePath, targetMeta, ct)
            .ConfigureAwait(false);
        if (targetError is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, targetError);
        }

        // 审计先行：这是「不可恢复」唯一的证据来源。
        await AppendPermanentDeleteAuditAsync(journal, task.TaskId, item, side, targetMeta, ct).ConfigureAwait(false);

        try
        {
            await target.DeleteAsync(item.RelativePath, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            return Failed(item, ex.Kind, $"永久删除失败：{ex.Message}");
        }

        // 复核：删除必须真的发生（端点可能报了成功但没删）。
        var remaining = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (remaining is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, "永久删除后目标仍然存在，删除未确认。");
        }

        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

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

    /// <summary>
    /// 永久删除空目录（该侧策略为 DeleteMode.Permanent）。
    ///
    /// 「仅空目录、非递归」的保护与回收删除完全一致：先枚举子项，非空一律拒绝。
    /// 这里不用回收占位，因此不需要回收区能力；真正删除走 DeleteEmptyDirectoryAsync
    /// （RemoveDirectoryW 语义，非空必失败，绝不会递归）。
    /// </summary>
    private async Task<ExecutionItemResult> ExecuteDeleteDirectoryPermanentAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";

        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var targetMeta = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (targetMeta is null)
        {
            var gone = DirectoryTombstone(item);
            await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
                .ConfigureAwait(false);

            return new ExecutionItemResult
            {
                Item = item,
                Succeeded = true,
                ErrorKind = null,
                ErrorMessage = null,
                RetryClass = RetryClass.None,
                BaseEntry = gone,
            };
        }

        if (targetMeta.Kind != EntryKind.Directory)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目标路径已是文件，拒绝删除目录：{item.RelativePath}");
        }

        // 空目录校验：非空（含未知/冲突子项）一律拒绝，不动任何内容。
        var child = await FirstChildAsync(target, item.RelativePath, ct).ConfigureAwait(false);
        if (child is not null)
        {
            return Failed(
                item,
                EndpointErrorKind.PermanentIo,
                $"目录非空（含子项 {child}），拒绝删除：{item.RelativePath}。");
        }

        await AppendPermanentDeleteAuditAsync(journal, task.TaskId, item, side, targetMeta, ct).ConfigureAwait(false);

        try
        {
            await target.DeleteEmptyDirectoryAsync(item.RelativePath, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            return Failed(item, ex.Kind, $"永久删除目录失败：{ex.Message}");
        }

        var remaining = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (remaining is not null)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, "永久删除后目录仍然存在，删除未确认。");
        }

        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var tombstone = DirectoryTombstone(item);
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

    /// <summary>
    /// 永久删除审计记录。内容只取「删除前一刻」的元数据，不读文件内容：
    /// 读内容会让每条永久删除多一次全量 IO，而审计要回答的是「删了什么、多大、什么时候」，
    /// 不是「内容是不是我要的」（后者由前置校验负责）。
    /// </summary>
    private async Task AppendPermanentDeleteAuditAsync(
        IStateStore journal,
        string taskId,
        SyncPlanItem item,
        string side,
        FileMetadata meta,
        CancellationToken ct)
    {
        var payload = new PermanentDeleteAuditPayload
        {
            OperationId = item.OperationId,
            Side = side,
            Path = item.RelativePath.Value,
            Kind = meta.Kind.ToString(),
            Length = meta.Length,
            LastWriteTimeUtc = meta.LastWriteTimeUtc,
            RecordedAtUtc = DateTimeOffset.UtcNow,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, EngineJsonContext.Default.PermanentDeleteAuditPayload);
        await journal.AppendAsync(StateRecordType.PermanentDeleteRecorded, taskId, bytes, ct).ConfigureAwait(false);
    }

    private async Task<ExecutionItemResult> ExecuteDeleteDirectoryAsync(
        SyncPlanItem item,
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        var target = item.Direction == PlanDirection.ToB ? task.EndpointB : task.EndpointA;
        var side = item.Direction == PlanDirection.ToB ? "b" : "a";
        var recyclePath = item.RecyclePath ?? RecyclePathOf(item.RelativePath, item.OperationId);

        // 1. 能力门禁：结论统一走 CapabilityPolicy（T2.1），不在调用点各自写 HasFlag ——
        //    「端点不能保证仅空目录语义」时拒绝自动删除目录，不得用递归删除降级。
        var policy = new CapabilityPolicy(target.Descriptor);
        var directoryRecycle = policy.Evaluate(EndpointBehavior.RecycleEmptyDirectory);
        if (directoryRecycle.IsRefused)
        {
            return Failed(
                item,
                EndpointErrorKind.UnsupportedCapability,
                $"拒绝自动删除目录：{item.RelativePath}（{directoryRecycle.Reason}）");
        }

        if (string.IsNullOrEmpty(target.RecycleRootPath))
        {
            return Failed(item, EndpointErrorKind.UnsupportedCapability, "端点未配置回收区，拒绝删除目录。");
        }

        await AppendAsync(journal, StateRecordType.OperationPrepared, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var targetMeta = await target.GetMetadataAsync(item.RelativePath, ct).ConfigureAwait(false);
        if (targetMeta is null)
        {
            // 目录已经不在：删除结论已成立，落目录墓碑。
            var gone = DirectoryTombstone(item);
            await AppendAsync(journal, StateRecordType.TombstoneRecorded, task.TaskId, item, item.RelativePath, side, null, ct)
                .ConfigureAwait(false);

            return new ExecutionItemResult
            {
                Item = item,
                Succeeded = true,
                ErrorKind = null,
                ErrorMessage = null,
                RetryClass = RetryClass.None,
                BaseEntry = gone,
            };
        }

        if (targetMeta.Kind != EntryKind.Directory)
        {
            return Failed(item, EndpointErrorKind.PermanentIo, $"目标路径已是文件，拒绝删除目录：{item.RelativePath}");
        }

        // 3. 空目录校验：非空（含未知/冲突子项）一律拒绝，不动任何内容。
        var child = await FirstChildAsync(target, item.RelativePath, ct).ConfigureAwait(false);
        if (child is not null)
        {
            return Failed(
                item,
                EndpointErrorKind.PermanentIo,
                $"目录非空（含子项 {child}），拒绝回收：{item.RelativePath}。");
        }

        // 4. 创建唯一回收占位目录。
        try
        {
            await target.CreateRecyclePlaceholderAsync(recyclePath, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            return Failed(item, ex.Kind, $"创建回收占位目录失败：{ex.Message}");
        }

        await AppendAsync(
            journal,
            StateRecordType.OperationRecyclePlaceholderCreated,
            task.TaskId,
            item,
            item.RelativePath,
            side,
            null,
            ct).ConfigureAwait(false);

        // 5. 非递归删除源空目录。
        try
        {
            await target.DeleteEmptyDirectoryAsync(item.RelativePath, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            // 失败：只清理本操作创建的空占位（可证明由本操作创建）。
            await SafeRemovePlaceholderAsync(target, recyclePath, ct).ConfigureAwait(false);
            return Failed(item, ex.Kind, $"删除空目录失败：{ex.Message}");
        }

        await AppendAsync(journal, StateRecordType.OperationSourceRemoved, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        // 6. 完成 → 目录墓碑。
        await AppendAsync(journal, StateRecordType.OperationCompleted, task.TaskId, item, item.RelativePath, side, null, ct)
            .ConfigureAwait(false);

        var tombstone = DirectoryTombstone(item);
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

    /// <summary>
    /// 找出目录下的第一个子项；目录为空返回 null。
    /// 枚举失败按异常抛出（不得把“枚举失败”当成“目录为空”）。
    /// </summary>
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

    /// <summary>
    /// 只删除本操作创建的空占位目录。
    /// 回收路径里若是文件（不是本操作建的占位），一律不动。
    /// </summary>
    private static async Task SafeRemovePlaceholderAsync(
        IFileSystemEndpoint endpoint,
        RecyclePath recyclePath,
        CancellationToken ct)
    {
        try
        {
            var meta = await endpoint.GetRecycleMetadataAsync(recyclePath, ct).ConfigureAwait(false);
            if (meta is null || meta.Kind != EntryKind.Directory)
            {
                return;
            }

            await endpoint.DeleteRecycleEntryAsync(recyclePath, ct).ConfigureAwait(false);
        }
        catch (EndpointException)
        {
            // 占位清理失败不影响正确性：它不会被当成用户文件，只是留在回收区里。
        }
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
        // 缓冲从池里租：每个文件都 new 一个 128 KB 缓冲，
        // 在 1 万文件的同步里就是 1.28 GB 的纯垃圾分配。
        // 实测（1 万文件同机同口径对照）：复制缓冲池化前同步作业 GC 累计分配 2.35 GB、
        // 累计暂停 560 ms；池化后降到 1.10 GB / 55 ms（work-scan-10k-opt2 → work-scan-10k-opt4）。
        var buffer = CopyBufferPool.Rent(_options.CopyBufferSize);

        try
        {
            long total = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var read = await source.ReadAsync(buffer.AsMemory(0, _options.CopyBufferSize), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                total += read;
            }

            return total;
        }
        finally
        {
            CopyBufferPool.Return(buffer);
        }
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

    /// <summary>删除外部排序的临时段目录（用完即清）。</summary>
    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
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
        CancellationToken ct) =>
        await AppendAsync(journal, type, taskId, item, targetPath, side, tempPath, item.RecyclePath?.Value, ct)
            .ConfigureAwait(false);

    private async Task AppendAsync(
        IStateStore journal,
        StateRecordType type,
        string taskId,
        SyncPlanItem item,
        RelativePath targetPath,
        string side,
        RelativePath? tempPath,
        string? recyclePath,
        CancellationToken ct,
        string? pathOverride = null)
    {
        var payload = new OperationJournalPayload
        {
            Action = item.Action.ToString(),
            OperationId = item.OperationId,
            Path = pathOverride ?? item.RelativePath.Value,
            TempPath = tempPath?.Value,
            ExpectedHash = item.ExpectedSourceFingerprint?.Value,
            ExpectedLength = item.ExpectedLength,
            ExpectedTargetHash = item.ExpectedTargetFingerprint?.Value,
            ExpectedTargetLength = item.ExpectedTargetFingerprint?.Length ?? 0,
            TargetExpectedToExist = item.TargetExpectedToExist,
            RecyclePath = recyclePath ?? item.RecyclePath?.Value,
            AlternateTargetPath = item.AlternateTargetPath?.Value,
            MoveSourcePath = item.MoveSourcePath?.Value,
            MoveSourceIsDirectory = item.MoveSourceIsDirectory,
            Side = side,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, EngineJsonContext.Default.OperationJournalPayload);
        await journal.AppendAsync(type, taskId, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>永久删除审计载荷（StateRecordType.PermanentDeleteRecorded）。</summary>
    internal sealed record PermanentDeleteAuditPayload
    {
        public required string OperationId { get; init; }

        public required string Side { get; init; }

        public required string Path { get; init; }

        public required string Kind { get; init; }

        public required long Length { get; init; }

        public required DateTimeOffset LastWriteTimeUtc { get; init; }

        public required DateTimeOffset RecordedAtUtc { get; init; }
    }

    private static ScanEntry Tombstone(SyncPlanItem item, string side) => new()
    {
        Path = item.RelativePath,
        Kind = EntryKind.File,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UtcNow,
        Attributes = FileAttributes.Normal,
        IsTombstone = true,
        LastOperationId = item.OperationId,
    };

    /// <summary>目录基线墓碑（目录没有内容指纹）。</summary>
    private static ScanEntry DirectoryTombstone(SyncPlanItem item) => new()
    {
        Path = item.RelativePath,
        Kind = EntryKind.Directory,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UtcNow,
        Attributes = FileAttributes.Directory,
        IsTombstone = true,
        LastOperationId = item.OperationId,
    };

    /// <summary>
    /// 回收位置：<c>&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;</c>。
    /// 计划里已经写了回收位置时以计划为准（保证重放时位置不变）。
    /// </summary>
    private static RecyclePath RecyclePathOf(RelativePath path, string operationId) =>
        RecyclePath.ForOperation(DateTimeOffset.UtcNow, operationId, path.Name);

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
