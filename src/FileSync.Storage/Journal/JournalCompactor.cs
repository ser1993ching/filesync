using System.Text.Json;
using FileSync.Abstractions.State;

namespace FileSync.Storage.Journal;

/// <summary>
/// Journal 压缩（设计见 work-night-exec/CARD-G-design.md）。
///
/// 为什么需要：<see cref="JournalWriter"/> 只追加，一轮同步给每个文件写 8–12 条记录
/// （实测 2000 个 2 KB 文件 = 9.1 MB，≈4.5 KB/文件）；而仓库里有 7 处 <c>ReplayAsync(0)</c>
/// （启动恢复、回收保护、临时清理、补偿标记、审计状态、status、state store 自身），
/// 一轮要整本读好几遍。
///
/// 压缩后只保留重放语义需要的东西：
/// <list type="number">
/// <item>头部一条 <see cref="StateRecordType.JournalCompacted"/>（本文件已压缩的标记 + 边界信息）；</item>
/// <item>标记类记录的**最后一条**（可用性、审计、任务元数据、扫描 checkpoint）；</item>
/// <item>**未收敛操作的全部记录** —— 启动恢复器唯一的证据，宁多留不少留；</item>
/// <item><see cref="NeverDrop"/> 里的记录一条都不丢（人工待办、永久删除审计、冲突、墓碑…）。</item>
/// </list>
///
/// **保留记录必须重编号**：<see cref="JournalReader"/> 要求序号连续（否则判中间损坏），
/// 而保留记录的原序号必然有跳跃。仓库里没有任何消费者读 <c>record.Sequence</c> 的绝对值
/// （只有 storage 自己用来接续追加），所以重编号安全；压缩完
/// <see cref="JournalStateStore"/> 会重建 writer 从新序号接续。
/// </summary>
public static class JournalCompactor
{
    /// <summary>一条都不能丢：丢了等于「凭空消失的人工待办」或「删了没证据」。</summary>
    private static readonly HashSet<StateRecordType> NeverDrop =
    [
        StateRecordType.OperationFailed,
        StateRecordType.RecoveryResolved,
        StateRecordType.RecoveryRequired,
        StateRecordType.PermanentDeleteRecorded,
        StateRecordType.ConflictRecorded,
        StateRecordType.TombstoneRecorded,
        StateRecordType.TemporaryFileDeleted,
        StateRecordType.TemporaryFileQuarantined,
        StateRecordType.RecycleEntryPurged,
        StateRecordType.AuditReportPurged,
        StateRecordType.StateArtifactPruned,
    ];

    /// <summary>只保留最后一条的标记类记录（所有消费方都只取最后一条）。</summary>
    private static readonly HashSet<StateRecordType> KeepLast =
    [
        StateRecordType.AvailabilityLost,
        StateRecordType.AvailabilityRecovered,
        StateRecordType.FullAuditPerformed,
        StateRecordType.AuditDeferred,
        StateRecordType.TaskMetadata,
        StateRecordType.ScanCheckpoint,
    ];

    /// <summary>操作时间线记录：按 OperationId 判定「是否已收敛」。</summary>
    private static readonly HashSet<StateRecordType> OperationTimeline =
    [
        StateRecordType.OperationStarted,
        StateRecordType.OperationPrepared,
        StateRecordType.OperationTempCreated,
        StateRecordType.OperationCopying,
        StateRecordType.OperationTempFlushed,
        StateRecordType.OperationVerified,
        StateRecordType.OperationCommitIntent,
        StateRecordType.OperationTargetCommitted,
        StateRecordType.OperationBaselineUpdated,
        StateRecordType.OperationRecycled,
        StateRecordType.OperationRecyclePlaceholderCreated,
        StateRecordType.OperationSourceRemoved,
        StateRecordType.OperationCompleted,
    ];

    /// <summary>
    /// 操作结束标记。**两个都要算**：实测（50 文件真实 journal）每个操作的最后一条是
    /// <see cref="StateRecordType.OperationBaselineUpdated"/>，`OperationCompleted` 在它**之前** ——
    /// 只认 Completed 会把「提交后推进基线」的记录当成新的未完成工作，等于压缩永不生效。
    /// </summary>
    private static readonly HashSet<StateRecordType> OperationTerminal =
    [
        StateRecordType.OperationCompleted,
        StateRecordType.OperationBaselineUpdated,
    ];

    /// <summary>压缩结果（报告用）。</summary>
    public sealed record Result
    {
        /// <summary>是否真的重写了 journal；false 表示没有可丢的记录。</summary>
        public bool Performed { get; init; }

        /// <summary>压缩前的记录数。</summary>
        public int RecordsBefore { get; init; }

        /// <summary>压缩前的字节数。</summary>
        public long BytesBefore { get; init; }

        /// <summary>压缩后的记录数（含新写的压缩标记）。</summary>
        public int RecordsAfter { get; init; }

        /// <summary>压缩后的字节数。</summary>
        public long BytesAfter { get; init; }

        /// <summary>被整组保留的未收敛操作数。</summary>
        public int UnresolvedOperations { get; init; }
    }

    /// <summary>
    /// 压缩一个 journal 文件。调用方必须保证期间没有并发追加
    /// （<see cref="JournalStateStore"/> 用写锁 + 重建 writer 保证）。
    /// </summary>
    public static async Task<Result> CompactAsync(
        string journalPath,
        string taskId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(journalPath);
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        if (!File.Exists(journalPath))
        {
            return new Result { Performed = false };
        }

        var bytesBefore = new FileInfo(journalPath).Length;
        var scan = await ScanAsync(journalPath, ct).ConfigureAwait(false);

        if (scan.RequiresReadOnlyDiagnosis)
        {
            // 中间损坏时禁止压缩：压缩会重写文件，把诊断证据一起写掉。
            throw new InvalidOperationException(
                "journal 存在中间损坏，禁止压缩（先按只读诊断处理）。");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(journalPath)) ?? ".";
        var tempPath = Path.Combine(directory, $"state-{Guid.NewGuid():N}.compact");
        var recordsAfter = 0;
        long bytesAfter;

        try
        {
            using (var writer = new JournalWriter(tempPath, flushEachRecord: false, startSequence: 1))
            {
                var header = new CompactedHeaderPayload
                {
                    TaskId = taskId,
                    BoundarySequence = scan.LastSequence,
                    SourceRecords = scan.Records,
                    CompactedAtUtc = DateTimeOffset.UtcNow,
                    UnresolvedOperations = scan.UnresolvedOperations.Count,
                };

                await writer.AppendAsync(
                    StateRecordType.JournalCompacted,
                    taskId,
                    JsonSerializer.SerializeToUtf8Bytes(header, StorageJsonContext.Default.CompactedHeaderPayload),
                    ct).ConfigureAwait(false);
                recordsAfter++;

                await foreach (var record in ReadAsync(journalPath, ct).ConfigureAwait(false))
                {
                    if (!scan.ShouldKeep(record))
                    {
                        continue;
                    }

                    await writer.AppendAsync(record.Type, record.TaskId, record.Payload, ct).ConfigureAwait(false);
                    recordsAfter++;
                }

                // 替换前必须真正落盘：否则掉电可能留下比原文件更短的空洞。
                writer.FlushToDisk();
                bytesAfter = writer.Length;
            }

            if (recordsAfter >= scan.Records + 1)
            {
                // 一条都没丢：不重写文件（无收益，还平白多一次替换风险）。
                return new Result
                {
                    Performed = false,
                    RecordsBefore = scan.Records,
                    BytesBefore = bytesBefore,
                    RecordsAfter = scan.Records,
                    BytesAfter = bytesBefore,
                    UnresolvedOperations = scan.UnresolvedOperations.Count,
                };
            }

            await AtomicFileReplace.MoveAsync(tempPath, journalPath, overwrite: true, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        return new Result
        {
            Performed = true,
            RecordsBefore = scan.Records,
            BytesBefore = bytesBefore,
            RecordsAfter = recordsAfter,
            BytesAfter = bytesAfter,
            UnresolvedOperations = scan.UnresolvedOperations.Count,
        };
    }

    /// <summary>第一遍：统计记录、算出「未收敛操作」与「标记类记录的最后一条」。</summary>
    private static async Task<ScanResult> ScanAsync(string journalPath, CancellationToken ct)
    {
        var scan = new ScanResult();
        var reader = new JournalReader(journalPath);

        await foreach (var record in reader.ReplayAsync(0, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            scan.Records++;
            scan.LastSequence = Math.Max(scan.LastSequence, record.Sequence);

            if (KeepLast.Contains(record.Type))
            {
                scan.LastOfKind[record.Type] = record.Sequence;
            }

            if (!OperationTimeline.Contains(record.Type))
            {
                continue;
            }

            var operationId = ReadOperationId(record.Payload);
            if (operationId is null)
            {
                continue;
            }

            if (scan.IsRecentlyClosed(operationId))
            {
                // 已收敛操作的尾部记录（提交后推进基线）：不重新变成「未收敛」。
                // 认不出来时只会让操作留在未收敛集合里 → 多留记录，方向是安全的。
                continue;
            }

            if (OperationTerminal.Contains(record.Type))
            {
                // 已收敛：它之前的过程记录都可以丢。
                scan.UnresolvedOperations.Remove(operationId);
                scan.MarkClosed(operationId);
            }
            else
            {
                scan.UnresolvedOperations.Add(operationId);
            }
        }

        scan.RequiresReadOnlyDiagnosis = reader.Diagnosis.RequiresReadOnlyDiagnosis;
        return scan;
    }

    private static async IAsyncEnumerable<StateRecord> ReadAsync(
        string journalPath,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var reader = new JournalReader(journalPath);
        await foreach (var record in reader.ReplayAsync(0, ct).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    /// <summary>与 Executor / TemporaryFileCleaner 同一约定：payload 的 <c>OperationId</c> 属性。</summary>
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

    internal sealed record CompactedHeaderPayload
    {
        public required string TaskId { get; init; }

        /// <summary>压缩前 journal 的最后一条序号（诊断用；重编号后不再对得上）。</summary>
        public required long BoundarySequence { get; init; }

        /// <summary>压缩前的记录数（丢弃数 = 这个数 − (压缩后记录数 − 1)）。</summary>
        public required int SourceRecords { get; init; }

        public required DateTimeOffset CompactedAtUtc { get; init; }

        public required int UnresolvedOperations { get; init; }
    }

    private sealed class ScanResult
    {
        public int Records { get; set; }

        public long LastSequence { get; set; }

        public bool RequiresReadOnlyDiagnosis { get; set; }

        public HashSet<string> UnresolvedOperations { get; } = new(StringComparer.Ordinal);

        public Dictionary<StateRecordType, long> LastOfKind { get; } = [];

        /// <summary>
        /// 最近收敛的操作（有界窗口）。用途：识别「终态之后的尾部记录」而不必记住全部已收敛操作
        /// —— 记住全部会让 100 万文件规模下多占几十 MB，而窗口漏认的后果只是「多保留记录」，
        /// 不会丢证据。
        /// </summary>
        private readonly Queue<string> _closedOrder = new();

        private readonly HashSet<string> _closedWindow = new(StringComparer.Ordinal);

        private const int ClosedWindowSize = 1024;

        public bool IsRecentlyClosed(string operationId) => _closedWindow.Contains(operationId);

        public void MarkClosed(string operationId)
        {
            if (!_closedWindow.Add(operationId))
            {
                return;
            }

            _closedOrder.Enqueue(operationId);
            while (_closedOrder.Count > ClosedWindowSize)
            {
                _closedWindow.Remove(_closedOrder.Dequeue());
            }
        }

        /// <summary>这条记录压缩后是否保留。</summary>
        public bool ShouldKeep(StateRecord record)
        {
            if (NeverDrop.Contains(record.Type))
            {
                return true;
            }

            if (LastOfKind.TryGetValue(record.Type, out var lastSequence))
            {
                // 标记类：只留最后一条。
                return lastSequence == record.Sequence;
            }

            if (!OperationTimeline.Contains(record.Type))
            {
                // 未知类型：宁多留不少留 —— 新增记录类型时压缩不许静默吃掉它。
                return true;
            }

            var operationId = ReadOperationId(record.Payload);
            return operationId is not null && UnresolvedOperations.Contains(operationId);
        }
    }
}
