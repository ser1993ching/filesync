using System.Buffers;
using System.IO.Hashing;
using System.Text;
using FileSync.Abstractions.State;

namespace FileSync.Storage.Journal;

/// <summary>
/// 追加式 Journal 写入器。禁止原地改写历史记录。
/// 同一个 Operation 的状态更新必须由单一状态提交者串行调用本写入器。
/// </summary>
public sealed class JournalWriter : IDisposable
{
    private const int WriteBufferSize = 64 * 1024;

    private readonly FileStream _stream;
    private readonly bool _flushEachRecord;
    private long _nextSequence;
    private bool _disposed;

    public JournalWriter(string path, bool flushEachRecord = true, long startSequence = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        _flushEachRecord = flushEachRecord;
        _nextSequence = startSequence;
        _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, WriteBufferSize, FileOptions.None);
        _stream.Seek(0, SeekOrigin.End);
    }

    public long NextSequence => _nextSequence;

    public long Length => _stream.Length;

    /// <summary>
    /// 追加一条记录。调用方负责串行化；本方法不做并发保护。
    /// </summary>
    public async ValueTask<StateRecord> AppendAsync(
        StateRecordType type,
        string taskId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(taskId);

        var taskIdBytes = Encoding.UTF8.GetBytes(taskId);
        if (taskIdBytes.Length > JournalFormat.MaxTaskIdLength)
        {
            throw new ArgumentOutOfRangeException(nameof(taskId), $"TaskId 超过 {JournalFormat.MaxTaskIdLength} 字节上限。");
        }

        if (payload.Length > JournalFormat.MaxPayloadLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"payload 超过 {JournalFormat.MaxPayloadLength} 字节上限。");
        }

        var total = JournalFormat.HeaderSize + taskIdBytes.Length + payload.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(total);
        uint checksum;

        try
        {
            // Span 不能跨 await 存活，组包与校验必须放在同步方法里。
            checksum = BuildRecord(buffer.AsSpan(0, total), type, _nextSequence, taskIdBytes, payload);

            await _stream.WriteAsync(buffer.AsMemory(0, total), ct).ConfigureAwait(false);

            if (_flushEachRecord)
            {
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var record = new StateRecord
        {
            Sequence = _nextSequence,
            Type = type,
            TaskId = taskId,
            Payload = payload.ToArray(),
            Checksum = checksum,
            WrittenAtUtc = DateTimeOffset.UtcNow,
        };

        _nextSequence++;
        return record;
    }

    /// <summary>把已写入的字节刷到设备。持久化等级更高的场景在提交前调用。</summary>
    public void FlushToDisk()
    {
        _stream.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }

    /// <summary>
    /// 组装一条完整记录并写入校验和。校验和字段在计算时必须为 0，
    /// 因此先写头（含清零）、再写 TaskId 与 payload、最后回填校验和。
    /// </summary>
    private static uint BuildRecord(
        Span<byte> span,
        StateRecordType type,
        long sequence,
        byte[] taskIdBytes,
        ReadOnlyMemory<byte> payload)
    {
        JournalFormat.WriteHeader(span, (ushort)type, sequence, payload.Length, taskIdBytes.Length);
        taskIdBytes.CopyTo(span[JournalFormat.HeaderSize..]);
        payload.Span.CopyTo(span[(JournalFormat.HeaderSize + taskIdBytes.Length)..]);

        // 校验和覆盖 头部[0,28) + TaskId + Payload，不含校验和字段本身。
        var crc = new Crc32();
        crc.Append(span[..JournalFormat.OffsetChecksum]);
        crc.Append(span[JournalFormat.HeaderSize..]);
        var checksum = crc.GetCurrentHashAsUInt32();

        JournalFormat.WriteChecksum(span, checksum);
        return checksum;
    }
}
