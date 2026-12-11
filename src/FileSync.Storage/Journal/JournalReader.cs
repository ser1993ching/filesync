using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Text;
using FileSync.Abstractions.State;

namespace FileSync.Storage.Journal;

/// <summary>
/// Journal 重放诊断结果。
/// </summary>
public sealed record JournalDiagnosis
{
    /// <summary>最后一条完整记录的结束偏移。</summary>
    public long LastCompleteOffset { get; init; }

    /// <summary>最后一条完整记录的序号。</summary>
    public long LastCompleteSequence { get; init; }

    /// <summary>尾部不完整记录的字节数；0 表示尾部完整。</summary>
    public long TruncatedBytes { get; init; }

    /// <summary>中间损坏的起始偏移；非 null 表示进入只读诊断模式。</summary>
    public long? CorruptAtOffset { get; init; }

    /// <summary>损坏原因。</summary>
    public string? CorruptReason { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>尾部半写可以截断处理；中间损坏必须停机诊断。</summary>
    public bool HasTailTruncation => TruncatedBytes > 0 && CorruptAtOffset is null;

    public bool RequiresReadOnlyDiagnosis => CorruptAtOffset is not null;

    public bool IsHealthy => TruncatedBytes == 0 && CorruptAtOffset is null;
}

/// <summary>
/// 流式重放 Journal。内存占用与记录数无关：逐条读取、逐条产出。
/// </summary>
public sealed class JournalReader
{
    private const int ReadBufferSize = 64 * 1024;

    private readonly string _path;
    private readonly Crc32 _crc = new();

    public JournalReader(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
    }

    /// <summary>最近一次重放得到的诊断结果。</summary>
    public JournalDiagnosis Diagnosis { get; private set; } = new();

    /// <summary>
    /// 从指定序号之后重放记录。遇到尾部半写会停止并记录诊断；遇到中间损坏会停止并要求只读诊断。
    /// </summary>
    public async IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!File.Exists(_path))
        {
            Diagnosis = new JournalDiagnosis { Diagnostics = ["journal 文件不存在"] };
            yield break;
        }

        var diagnostics = new List<string>();
        long lastCompleteOffset = 0;
        long lastCompleteSequence = 0;
        long truncatedBytes = 0;
        long? corruptAtOffset = null;
        string? corruptReason = null;
        long expectedSequence = 0;

        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ReadBufferSize, FileOptions.SequentialScan);
        var header = new byte[JournalFormat.HeaderSize];

        while (true)
        {
            var recordStart = stream.Position;

            var headerRead = await ReadAtLeastAsync(stream, header, JournalFormat.HeaderSize, ct).ConfigureAwait(false);
            if (headerRead < JournalFormat.HeaderSize)
            {
                truncatedBytes = stream.Length - recordStart;
                diagnostics.Add($"尾部存在不完整记录：起始偏移 {recordStart}，剩余 {truncatedBytes} 字节。");
                break;
            }

            if (JournalFormat.ReadMagic(header) != JournalFormat.Magic)
            {
                corruptAtOffset = recordStart;
                corruptReason = "记录头 Magic 不匹配";
                diagnostics.Add($"偏移 {recordStart} 处 Magic 不匹配，判定为中间损坏。");
                break;
            }

            var version = JournalFormat.ReadFormatVersion(header);
            if (version > JournalFormat.FormatVersion)
            {
                corruptAtOffset = recordStart;
                corruptReason = $"未知的记录格式版本 {version}，拒绝写入与继续重放";
                diagnostics.Add($"偏移 {recordStart} 处记录版本 {version} 高于当前支持的 {JournalFormat.FormatVersion}。");
                break;
            }

            var payloadLength = JournalFormat.ReadPayloadLength(header);
            var taskIdLength = JournalFormat.ReadTaskIdLength(header);
            if (payloadLength < 0 || payloadLength > JournalFormat.MaxPayloadLength
                || taskIdLength < 0 || taskIdLength > JournalFormat.MaxTaskIdLength)
            {
                corruptAtOffset = recordStart;
                corruptReason = "记录长度字段越界";
                diagnostics.Add($"偏移 {recordStart} 处长度字段越界（payload={payloadLength}, taskId={taskIdLength}）。");
                break;
            }

            var checksumAlgorithm = JournalFormat.ReadChecksumAlgorithm(header);
            if (checksumAlgorithm != JournalFormat.ChecksumAlgorithmCrc32Iso)
            {
                corruptAtOffset = recordStart;
                corruptReason = $"未知的校验和算法标识 {checksumAlgorithm}";
                diagnostics.Add($"偏移 {recordStart} 处校验和算法标识 {checksumAlgorithm} 不受支持，拒绝继续重放。");
                break;
            }

            var bodyLength = payloadLength + taskIdLength;
            var body = new byte[bodyLength];
            var bodyRead = bodyLength == 0 ? 0 : await ReadAtLeastAsync(stream, body, bodyLength, ct).ConfigureAwait(false);
            if (bodyRead < bodyLength)
            {
                truncatedBytes = stream.Length - recordStart;
                diagnostics.Add($"尾部存在不完整记录：起始偏移 {recordStart}，剩余 {truncatedBytes} 字节。");
                break;
            }

            var crc = _crc;
            crc.Reset();
            crc.Append(header.AsSpan(0, JournalFormat.OffsetChecksum));
            crc.Append(body);
            var actualChecksum = crc.GetCurrentHashAsUInt32();
            var expectedChecksum = JournalFormat.ReadChecksum(header);
            if (actualChecksum != expectedChecksum)
            {
                // 长度完整但校验失败：若这是文件最后一条记录，按尾部半写处理（可安全截断）；
                // 否则是中间损坏，必须进入只读诊断。
                var recordEnd = recordStart + JournalFormat.HeaderSize + bodyLength;
                if (recordEnd >= stream.Length)
                {
                    truncatedBytes = stream.Length - recordStart;
                    diagnostics.Add($"尾部记录校验失败（期望 0x{expectedChecksum:X8}，实际 0x{actualChecksum:X8}），按尾部半写截断处理。");
                    break;
                }

                corruptAtOffset = recordStart;
                corruptReason = $"CRC 校验失败（期望 0x{expectedChecksum:X8}，实际 0x{actualChecksum:X8}）";
                diagnostics.Add($"偏移 {recordStart} 处 CRC 校验失败，判定为中间损坏。");
                break;
            }

            var sequence = JournalFormat.ReadSequence(header);
            if (expectedSequence != 0 && sequence != expectedSequence)
            {
                corruptAtOffset = recordStart;
                corruptReason = $"序号不连续（期望 {expectedSequence}，实际 {sequence}）";
                diagnostics.Add($"偏移 {recordStart} 处序号不连续，判定为中间损坏。");
                break;
            }

            expectedSequence = sequence + 1;
            lastCompleteOffset = recordStart + JournalFormat.HeaderSize + bodyLength;
            lastCompleteSequence = sequence;

            if (sequence <= fromSequenceExclusive)
            {
                continue;
            }

            yield return new StateRecord
            {
                Sequence = sequence,
                Type = (StateRecordType)JournalFormat.ReadRecordType(header),
                TaskId = Encoding.UTF8.GetString(body.AsSpan(0, taskIdLength)),
                Payload = body.AsSpan(taskIdLength).ToArray(),
                Checksum = expectedChecksum,
                WrittenAtUtc = DateTimeOffset.MinValue,
            };
        }

        Diagnosis = new JournalDiagnosis
        {
            LastCompleteOffset = lastCompleteOffset,
            LastCompleteSequence = lastCompleteSequence,
            TruncatedBytes = truncatedBytes,
            CorruptAtOffset = corruptAtOffset,
            CorruptReason = corruptReason,
            Diagnostics = diagnostics,
        };
    }

    /// <summary>
    /// 尾部半写恢复：重放以确定最后一条完整记录，然后截断尾部。
    /// 中间损坏时不做任何截断，返回只读诊断结论。
    /// </summary>
    public async Task<JournalDiagnosis> RecoverAsync(CancellationToken ct)
    {
        await foreach (var _ in ReplayAsync(0, ct).ConfigureAwait(false))
        {
        }

        var diagnosis = Diagnosis;
        if (!diagnosis.HasTailTruncation)
        {
            return diagnosis;
        }

        var removed = diagnosis.TruncatedBytes;
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.SetLength(diagnosis.LastCompleteOffset);
            stream.Flush(flushToDisk: true);
        }

        // 截断之后文件已经是完整的：TruncatedBytes 归零，半写字节数保留在诊断文本里。
        var recovered = diagnosis with
        {
            TruncatedBytes = 0,
            Diagnostics = [.. diagnosis.Diagnostics, $"已截断尾部 {removed} 字节到偏移 {diagnosis.LastCompleteOffset}。"],
        };

        Diagnosis = recovered;
        return recovered;
    }

    private static async ValueTask<int> ReadAtLeastAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
