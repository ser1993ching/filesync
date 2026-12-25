using System.Text.Json;
using FileSync.Abstractions;
using FileSync.Abstractions.State;
using FileSync.Storage.Snapshots;

namespace FileSync.Storage.Journal;

/// <summary>
/// 基于 Journal 文件的状态存储实现。
///
/// 用途：让启动恢复器（<c>FileSync.Engine.Recovery</c>）跑在**真实**的追加式 journal 上：
/// - 追加必须接续已有序号（实验八结论 8），否则重放会判定「序号不连续 → 中间损坏」；
/// - 尾部半写按截断规则处理并记录损坏位置；
/// - 中间损坏 / 序号不连续必须停机（不得继续写入）。
/// </summary>
public sealed class JournalStateStore : IStateStore, IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly SnapshotStore? _snapshots;

    private JournalWriter? _writer;

    private bool _disposed;

    public JournalStateStore(string journalPath, SnapshotStore? snapshots = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(journalPath);

        JournalPath = journalPath;
        _snapshots = snapshots;
    }

    /// <summary>journal 文件路径。</summary>
    public string JournalPath { get; }

    public async ValueTask InitializeAsync(CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(JournalPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (!File.Exists(JournalPath))
        {
            using var stream = new FileStream(JournalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<StateRecord> AppendAsync(
        StateRecordType type,
        string taskId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var writer = await EnsureWriterAsync().ConfigureAwait(false);
            return await writer.AppendAsync(type, taskId, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// 压缩 journal（丢弃已完成操作的过程记录，保留未收敛操作与终局记录）。
    ///
    /// 必须与追加互斥，且**压缩后旧 writer 失效**：压缩会重编号，旧 writer 的
    /// <c>_nextSequence</c> 就不对了，必须丢弃重建（否则下一次追加会让重放判「序号不连续」）。
    /// </summary>
    public async ValueTask<JournalCompactor.Result> CompactAsync(string taskId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _writer?.Dispose();
            _writer = null;

            return await JournalCompactor.CompactAsync(JournalPath, taskId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// 按阈值收敛 journal（2026-12-25 内存优化 L1）。
    ///
    /// 为什么需要：journal 只增不减 —— 一轮 1 万文件约 +1.15 MB，15 分钟一轮约 +110 MB/天。
    /// 实测：journal 5.4 MB 时进程 WS 51.3 MB、10.2 MB 时 69.7–86.6 MB。
    /// 收敛（压缩）后回落到 51.3 MB。
    ///
    /// 这里只做「体积超阈值才收敛」的门控；真正的收敛逻辑在
    /// <see cref="JournalCompactor"/>（已验证：压缩前后**未收敛操作集合完全一致**）。
    /// </summary>
    public async ValueTask<StateCompactionResult> CompactIfNeededAsync(
        string taskId,
        long minBytes,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        if (minBytes <= 0 || !File.Exists(JournalPath))
        {
            return new StateCompactionResult { Supported = true };
        }

        var bytesBefore = new FileInfo(JournalPath).Length;
        if (bytesBefore < minBytes)
        {
            return new StateCompactionResult
            {
                Supported = true,
                BytesBefore = bytesBefore,
                BytesAfter = bytesBefore,
            };
        }

        var result = await CompactAsync(taskId, ct).ConfigureAwait(false);

        return new StateCompactionResult
        {
            Supported = true,
            Performed = result.Performed,
            BytesBefore = result.BytesBefore,
            BytesAfter = result.BytesAfter,
            RecordsBefore = result.RecordsBefore,
            RecordsAfter = result.RecordsAfter,
            UnresolvedOperations = result.UnresolvedOperations,
        };
    }

    public async IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var reader = new JournalReader(JournalPath);
        await foreach (var record in reader.ReplayAsync(fromSequenceExclusive, ct).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    public async IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        JournalReplayPolicy policy,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var reader = new JournalReader(JournalPath);
        await foreach (var record in reader.ReplayAsync(fromSequenceExclusive, policy, ct).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    public async ValueTask<StateSnapshotInfo> WriteSnapshotAsync(
        IAsyncEnumerable<StateRecord> records,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_snapshots is null)
        {
            throw new NotSupportedException("未配置快照存储，无法写入快照。");
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 快照内容用 JSON 行序列化：流式写，不把全部记录装进内存。
            var tempPath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(JournalPath)) ?? ".",
                $"snapshot-{Guid.NewGuid():N}.jsonl");

            long sequence = 0;
            long length = 0;

            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    await foreach (var record in records.WithCancellation(ct).ConfigureAwait(false))
                    {
                        var line = JsonSerializer.SerializeToUtf8Bytes(
                            new SnapshotRecord
                            {
                                Sequence = record.Sequence,
                                Type = (int)record.Type,
                                TaskId = record.TaskId,
                                Payload = record.Payload.ToArray(),
                                Checksum = record.Checksum,
                                WrittenAtUtc = record.WrittenAtUtc,
                            },
                            StorageJsonContext.Default.SnapshotRecord);

                        await stream.WriteAsync(line, ct).ConfigureAwait(false);
                        await stream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);

                        sequence = record.Sequence;
                        length += line.Length + 1;
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                var result = await _snapshots.WriteSnapshotAsync(sequence, await File.ReadAllBytesAsync(tempPath, ct).ConfigureAwait(false), ct)
                    .ConfigureAwait(false);

                return new StateSnapshotInfo
                {
                    Sequence = result.Manifest.CurrentSnapshotSequence,
                    FilePath = result.Manifest.CurrentSnapshotFile ?? string.Empty,
                    LengthBytes = result.Manifest.CurrentSnapshotLength,
                    Checksum = result.Manifest.CurrentSnapshotChecksum,
                    CreatedAtUtc = result.Manifest.UpdatedAtUtc,
                };
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct)
    {
        if (_snapshots is null)
        {
            return null;
        }

        var manifest = await _snapshots.ReadManifestAsync(ct).ConfigureAwait(false);
        if (manifest is null)
        {
            return null;
        }

        return new StateSnapshotInfo
        {
            Sequence = manifest.CurrentSnapshotSequence,
            FilePath = manifest.CurrentSnapshotFile ?? string.Empty,
            LengthBytes = manifest.CurrentSnapshotLength,
            Checksum = manifest.CurrentSnapshotChecksum,
            CreatedAtUtc = manifest.UpdatedAtUtc,
        };
    }

    /// <summary>
    /// journal 恢复：尾部半写按截断规则处理并记录损坏位置；中间损坏必须停机。
    /// </summary>
    public async ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct)
    {
        var reader = new JournalReader(JournalPath);
        var diagnosis = await reader.RecoverAsync(ct).ConfigureAwait(false);

        return new StateRecoveryReport
        {
            Healthy = !diagnosis.RequiresReadOnlyDiagnosis,
            LastCompleteSequence = diagnosis.LastCompleteSequence,
            TruncatedBytes = diagnosis.TruncatedBytes,
            CorruptAtSequence = diagnosis.CorruptAtOffset is null ? null : diagnosis.LastCompleteSequence + 1,
            CorruptAtOffset = diagnosis.CorruptAtOffset,
            RequiresReadOnlyDiagnosis = diagnosis.RequiresReadOnlyDiagnosis,
            Diagnostics = diagnosis.Diagnostics,
        };
    }

    /// <summary>取（必要时打开）写入器；打开时按现有尾记录接续序号。</summary>
    private async Task<JournalWriter> EnsureWriterAsync()
    {
        if (_writer is not null)
        {
            return _writer;
        }

        var start = await ReadLastSequenceAsync().ConfigureAwait(false);
        _writer = new JournalWriter(JournalPath, flushEachRecord: true, startSequence: start);
        return _writer;
    }

    /// <summary>
    /// 读出最后一条完整记录的序号 + 1（下一个可用的序号）。
    /// 追加必须接续这个序号（实验八结论 8），否则重放会判定「序号不连续」。
    ///
    /// 快路径（2026-12-25 内存优化）：**只读文件尾部**，不整本重放。
    /// 旧实现为了拿一个数字把整本 journal 重放一遍，10 万条记录时白白分配几十 MB。
    /// 尾部探测拿不准时（读不满 / 候选校验不过）回退到整本重放 —— 宁可慢，不可错。
    ///
    /// 注意：异步迭代器（async iterator）的 <c>MoveNextAsync()</c> 返回值**不能阻塞等待**
    /// （<c>GetAwaiter().GetResult()</c> 会抛 NotSupportedException），必须用 <c>await foreach</c>。
    /// </summary>
    private async Task<long> ReadLastSequenceAsync()
    {
        var fast = await JournalReader
            .ProbeNextSequenceAsync(JournalPath, CancellationToken.None)
            .ConfigureAwait(false);

        if (fast is not null)
        {
            return fast.Value;
        }

        var reader = new JournalReader(JournalPath);
        long last = 0;

        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            last = record.Sequence;
        }

        return last + 1;
    }
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writer?.Dispose();
        _writeLock.Dispose();
    }

    /// <summary>快照里的一条记录。</summary>
    internal sealed class SnapshotRecord
    {
        public long Sequence { get; init; }

        public int Type { get; init; }

        public string TaskId { get; init; } = string.Empty;

        public byte[] Payload { get; init; } = [];

        public uint Checksum { get; init; }

        public DateTimeOffset WrittenAtUtc { get; init; }
    }
}
