using FileSync.Abstractions.State;

namespace FileSync.Tests;

/// <summary>
/// 内存状态存储（测试用）。
///
/// 行为与真实 journal 一致的关键点：序号单调递增、只能追加、重放按序号顺序返回。
/// </summary>
public class InMemoryStateStore : IStateStore
{
    private readonly List<StateRecord> _records = [];

    private long _sequence;

    /// <summary>已写入的记录（顺序即写入顺序）。</summary>
    public IReadOnlyList<StateRecord> Records => _records;

    /// <summary>记录类型序列。</summary>
    public IReadOnlyList<StateRecordType> Types => _records.Select(record => record.Type).ToArray();

    /// <summary>最后一条记录。</summary>
    public StateRecord? Last => _records.Count == 0 ? null : _records[^1];

    public ValueTask InitializeAsync(CancellationToken ct) => ValueTask.CompletedTask;

    public ValueTask<StateRecord> AppendAsync(
        StateRecordType type,
        string taskId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        var record = new StateRecord
        {
            Sequence = ++_sequence,
            Type = type,
            TaskId = taskId,
            Payload = payload.ToArray(),
            Checksum = 0,
            WrittenAtUtc = DateTimeOffset.UtcNow,
        };

        _records.Add(record);
        return ValueTask.FromResult(record);
    }

    public async IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var record in _records.Where(record => record.Sequence > fromSequenceExclusive))
        {
            ct.ThrowIfCancellationRequested();
            yield return record;
            await Task.CompletedTask;
        }
    }

    public ValueTask<StateSnapshotInfo> WriteSnapshotAsync(IAsyncEnumerable<StateRecord> records, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct) =>
        ValueTask.FromResult<StateSnapshotInfo?>(null);

    public virtual ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct) =>
        ValueTask.FromResult(new StateRecoveryReport
        {
            Healthy = true,
            LastCompleteSequence = _sequence,
            TruncatedBytes = 0,
        });
}
