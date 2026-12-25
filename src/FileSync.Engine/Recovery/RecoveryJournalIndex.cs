using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;

namespace FileSync.Engine.Recovery;

/// <summary>
/// 恢复器读取的 journal 操作载荷。
///
/// 与 <see cref="Plan.OperationJournalPayload"/> 一一对应；读侧全部可空，
/// 这样旧记录或半截记录不会让解析直接抛异常（缺字段即「证据不足」，不是崩溃）。
/// </summary>
public sealed class RecoveryOperationPayload
{
    public string? Action { get; init; }

    public string? OperationId { get; init; }

    public string? Path { get; init; }

    public string? TempPath { get; init; }

    public string? ExpectedHash { get; init; }

    public long ExpectedLength { get; init; }

    public string? ExpectedTargetHash { get; init; }

    public long ExpectedTargetLength { get; init; }

    public bool TargetExpectedToExist { get; init; }

    public string? RecyclePath { get; init; }

    public string? AlternateTargetPath { get; init; }

    /// <summary>
    /// 改名搬移的来源路径（目标端上的旧路径；只有 Move 动作才有）。
    ///
    /// 恢复器靠它判断「旧路径现在怎么样」→ 搬成了没有。
    /// </summary>
    public string? MoveSourcePath { get; init; }

    /// <summary>
    /// 这次搬移是不是**目录整棵搬**（阶段 2）。
    ///
    /// 目录没有内容摘要可对，恢复判定只能靠「目录还在不在 + 新根在不在」，
    /// 因此粒度必须随载荷一起落盘。
    /// </summary>
    public bool MoveSourceIsDirectory { get; init; }

    public string? Side { get; init; }
}

/// <summary>
/// journal 重放结果：未完成的操作清单。
///
/// 内存边界：只保留**未完成**的操作。已完成的操作在遇到终态记录时立即丢弃，
/// 因此内存占用与「同时未完成的操作数」相关，与 journal 总长度无关。
/// </summary>
public sealed class RecoveryJournalIndex
{
    private readonly Dictionary<string, PendingOperation> _pendingById = new(StringComparer.Ordinal);

    private readonly List<PendingOperation> _pending = [];

    private RecoveryJournalIndex()
    {
    }

    /// <summary>未完成的操作（按 journal 出现顺序）。</summary>
    public IReadOnlyList<PendingOperation> PendingOperations => _pending;

    /// <summary>未完成操作数。</summary>
    public int Count => _pending.Count;

    /// <summary>
    /// 载荷损坏、无法归属到具体操作的记录数。
    ///
    /// 这类记录意味着「journal 损坏且证据不足」：既不知道是哪个操作，也不能猜测，
    /// 必须要求人工恢复（规范 §5 第 7 行）。
    /// </summary>
    public int UnreadableOperationRecords { get; private set; }

    /// <summary>
    /// 重放 journal，收集未完成的操作。
    ///
    /// 同一个操作的多条记录在 journal 里是连续的一段（状态提交者串行追加），
    /// 因此这里按「记录块」推进内存：块结束就结算一次，完结的操作立即丢弃。
    /// </summary>
    public static async Task<RecoveryJournalIndex> BuildAsync(
        IAsyncEnumerable<StateRecord> records,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);

        var index = new RecoveryJournalIndex();
        PendingOperation? block = null;

        await foreach (var record in records.WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            var payload = Parse(record.Payload);
            var operationId = payload?.OperationId;

            // 非操作记录（基线、任务元数据等）不参与恢复判定。
            if (string.IsNullOrEmpty(operationId))
            {
                if (IsOperationRecord(record.Type))
                {
                    // 操作记录但载荷不可读：无法归属，证据不足。
                    index.UnreadableOperationRecords++;
                }

                continue;
            }

            if (block is null || !string.Equals(block.OperationId, operationId, StringComparison.Ordinal))
            {
                index.CloseBlock(block);
                block = index.BlockFor(operationId!, record.TaskId);
            }

            Apply(block, payload!);
            block.Records.Add(record.Type);
            block.LastRecordType = record.Type;

            if (IsTerminal(record.Type))
            {
                block.Resolved = true;
            }
        }

        index.CloseBlock(block);
        return index;
    }

    /// <summary>
    /// 终态记录：出现后该操作不再需要自动恢复。
    ///
    /// ### 为什么 <see cref="StateRecordType.OperationBaselineUpdated"/> 算终态（2026-12-25 修）
    ///
    /// 压缩器早就把这条记录当成「操作结束标记」了
    /// （<c>JournalCompactor.OperationTerminal</c>，注释写明：
    /// 「实测每个操作的最后一条是 OperationBaselineUpdated，OperationCompleted 在它之前」）。
    /// 但这里的判定集合**漏了它**，两边对同一批记录给出相反结论：
    ///
    /// - 压缩器：基线已推进 → 操作收敛 → 记录可以丢；
    /// - 恢复器：基线更新不是终态 → 操作**未收敛** → 每次启动都要重新取证判定。
    ///
    /// 后果实测（2026-12-25，12,101 条目的任务）：
    /// 一轮「内容相同、只更新基线」的同步写下 12,101 条基线更新记录，
    /// 下一次启动恢复把它们**全部**当成待恢复操作，
    /// 逐条去两端取证（stat 源端 + 目标端）——
    /// 启动序列耗时 **39.9 s、累计分配 944 MB**，
    /// 而且每次启动还会补写 12,101 条 <c>RecoveryResolved</c>，
    /// journal 越滚越大，形成「越同步越慢、越慢越占内存」的自放大回路。
    ///
    /// 这里补齐终态集合，让恢复器与压缩器口径一致：
    /// 基线已推进 = 这次操作已经落地，不需要再恢复。
    /// </summary>
    private static bool IsTerminal(StateRecordType type) =>
        type is StateRecordType.OperationCompleted
            or StateRecordType.OperationBaselineUpdated
            or StateRecordType.RecoveryResolved
            or StateRecordType.RecoveryRequired;

    /// <summary>是否属于「操作类」记录（载荷里应当带 OperationId）。</summary>
    private static bool IsOperationRecord(StateRecordType type) =>
        type is StateRecordType.OperationPrepared
            or StateRecordType.OperationTempCreated
            or StateRecordType.OperationCopying
            or StateRecordType.OperationTempFlushed
            or StateRecordType.OperationVerified
            or StateRecordType.OperationCommitIntent
            or StateRecordType.OperationTargetCommitted
            or StateRecordType.OperationCompleted
            or StateRecordType.OperationFailed
            or StateRecordType.OperationBaselineUpdated
            or StateRecordType.OperationRecycled
            or StateRecordType.OperationRecyclePlaceholderCreated
            or StateRecordType.OperationSourceRemoved
            or StateRecordType.RecoveryResolved
            or StateRecordType.RecoveryRequired;

    /// <summary>
    /// 结算一个记录块：未终结的操作登记为待恢复。
    /// 已登记过的操作不重复登记（同一操作跨块出现时合并状态）。
    /// </summary>
    private void CloseBlock(PendingOperation? block)
    {
        if (block is null || block.Resolved)
        {
            return;
        }

        if (_pendingById.TryAdd(block.OperationId, block))
        {
            _pending.Add(block);
        }
    }

    /// <summary>取得（或新建）某个操作的记录对象。</summary>
    private PendingOperation BlockFor(string operationId, string taskId)
    {
        if (_pendingById.TryGetValue(operationId, out var existing))
        {
            existing.TaskId = taskId;
            return existing;
        }

        return new PendingOperation
        {
            OperationId = operationId,
            TaskId = taskId,
        };
    }

    /// <summary>把载荷里的最新事实合并进操作对象（空值不覆盖已有值）。</summary>
    private static void Apply(PendingOperation operation, RecoveryOperationPayload payload)
    {
        if (!string.IsNullOrEmpty(payload.Action))
        {
            operation.Action = payload.Action!;
        }

        if (!string.IsNullOrEmpty(payload.Path)
            && RelativePath.TryCreate(payload.Path!, out var path))
        {
            operation.Path = path;
        }

        if (!string.IsNullOrEmpty(payload.TempPath)
            && RelativePath.TryCreate(payload.TempPath!, out var temp))
        {
            operation.TempPath = temp;
        }

        if (!string.IsNullOrEmpty(payload.ExpectedHash))
        {
            operation.ExpectedHash = payload.ExpectedHash;
        }

        if (payload.ExpectedLength > 0)
        {
            operation.ExpectedLength = payload.ExpectedLength;
        }

        if (!string.IsNullOrEmpty(payload.ExpectedTargetHash))
        {
            operation.ExpectedTargetHash = payload.ExpectedTargetHash;
        }

        if (payload.ExpectedTargetLength > 0)
        {
            operation.ExpectedTargetLength = payload.ExpectedTargetLength;
        }

        if (payload.TargetExpectedToExist)
        {
            operation.TargetExpectedToExist = true;
        }

        if (!string.IsNullOrEmpty(payload.RecyclePath) && RecyclePath.TryParse(payload.RecyclePath, out var recycle))
        {
            operation.RecyclePath = recycle;
        }

        if (!string.IsNullOrEmpty(payload.AlternateTargetPath)
            && RelativePath.TryCreate(payload.AlternateTargetPath, out var alternate))
        {
            operation.AlternateTargetPath = alternate;
        }

        if (!string.IsNullOrEmpty(payload.MoveSourcePath)
            && RelativePath.TryCreate(payload.MoveSourcePath, out var moveSource))
        {
            operation.MoveSourcePath = moveSource;
        }

        // 目录搬移是**只进不退**的开关：任一记录说是目录就是目录。
        if (payload.MoveSourceIsDirectory)
        {
            operation.MoveSourceIsDirectory = true;
        }

        if (!string.IsNullOrEmpty(payload.Side))
        {
            operation.Side = payload.Side!;
        }
    }

    /// <summary>解析操作载荷；不是操作记录或载荷损坏时返回 null。</summary>
    private static RecoveryOperationPayload? Parse(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(payload.Span, EngineJsonContext.Default.RecoveryOperationPayload);
        }
        catch (JsonException)
        {
            // 载荷损坏：这条记录不提供证据，交由判定阶段按「证据不足」处理。
            return null;
        }
    }
}
