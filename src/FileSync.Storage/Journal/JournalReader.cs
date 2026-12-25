using System.Buffers;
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

    /// <summary>body 缓冲初始租用大小（按需增长到单条记录的实际长度）。</summary>
    private const int BodyBufferInitialSize = 64 * 1024;

    /// <summary>尾部探测窗口：必须装得下最大的一条记录（头 + TaskId + payload）。</summary>
    private const int TailProbeWindowSize =
        JournalFormat.HeaderSize + JournalFormat.MaxTaskIdLength + JournalFormat.MaxPayloadLength;

    /// <summary>Magic 'F','S','J','R' 的逐字节形式（扫描尾部时用）。</summary>
    private const byte MagicByte0 = (byte)'F';

    private const byte MagicByte1 = (byte)'S';
    private const byte MagicByte2 = (byte)'J';
    private const byte MagicByte3 = (byte)'R';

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
    public IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        CancellationToken ct) =>
        ReplayAsync(fromSequenceExclusive, JournalReplayPolicy.All, ct);

    /// <summary>
    /// 按策略从指定序号之后重放记录。
    ///
    /// ### 内存口径（2026-12-25 优化）
    ///
    /// - body 缓冲从 <see cref="ArrayPool{T}.Shared"/> 借用并复用：旧实现每条记录
    ///   <c>new byte[bodyLength]</c>，1.2 万条记录就是 1.2 万次大块分配；
    /// - 载荷按 <see cref="JournalReplayPolicy"/> 裁剪：只看记录类型的消费方
    ///   不再为用不到的载荷付一次 <c>ToArray()</c> 拷贝。
    ///
    /// 两条都不改变读到的记录条数、顺序、序号连续性校验与 CRC 校验结果。
    /// </summary>
    public async IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        JournalReplayPolicy policy,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(policy);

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

        // FileShare.Delete：读者不能因为「打开着文件」而挡住 journal 压缩时的原子替换
        // （压缩是写临时文件 + 替换原文件；读者持有句柄会让替换失败）。
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ReadBufferSize, FileOptions.SequentialScan);
        var header = new byte[JournalFormat.HeaderSize];

        // body 缓冲：整本重放复用一块，按需增长（池化租用，最后归还）。
        var bodyBuffer = ArrayPool<byte>.Shared.Rent(BodyBufferInitialSize);

        try
        {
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
                if (bodyLength > bodyBuffer.Length)
                {
                    ArrayPool<byte>.Shared.Return(bodyBuffer);
                    bodyBuffer = ArrayPool<byte>.Shared.Rent(bodyLength);
                }

                var bodyRead = bodyLength == 0 ? 0 : await ReadAtLeastAsync(stream, bodyBuffer, bodyLength, ct).ConfigureAwait(false);
                if (bodyRead < bodyLength)
                {
                    truncatedBytes = stream.Length - recordStart;
                    diagnostics.Add($"尾部存在不完整记录：起始偏移 {recordStart}，剩余 {truncatedBytes} 字节。");
                    break;
                }

                var crc = _crc;
                crc.Reset();
                crc.Append(header.AsSpan(0, JournalFormat.OffsetChecksum));
                crc.Append(bodyBuffer.AsSpan(0, bodyLength));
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

                var recordType = (StateRecordType)JournalFormat.ReadRecordType(header);
                var materializePayload = policy.MaterializePayload
                    && (policy.PayloadTypeFilter is null || policy.PayloadTypeFilter(recordType));

                yield return new StateRecord
                {
                    Sequence = sequence,
                    Type = recordType,
                    TaskId = policy.MaterializeTaskId
                        ? Encoding.UTF8.GetString(bodyBuffer.AsSpan(0, taskIdLength))
                        : string.Empty,
                    Payload = materializePayload
                        ? bodyBuffer.AsSpan(taskIdLength, payloadLength).ToArray()
                        : ReadOnlyMemory<byte>.Empty,
                    Checksum = expectedChecksum,
                    WrittenAtUtc = DateTimeOffset.MinValue,
                };
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bodyBuffer);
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
    /// 尾部探测：只读文件末尾的一段，求「最后一条完整记录的序号 + 1」。
    ///
    /// ### 为什么需要（2026-12-25 内存优化）
    ///
    /// <see cref="JournalStateStore"/> 打开写入器前只需要一个数字（下一个序号），
    /// 旧实现却是**整本重放**一遍：10 万条记录、几十 MB 文件，
    /// 光这一下就分配几十 MB —— 而这些字节全是白扔的（用完即弃）。
    ///
    /// ### 口径（与整本重放一致）
    ///
    /// 只认「长度完整且校验通过」的记录；尾部半写一律忽略（半写 = 追加没落完）。
    /// 任何不确定的情况（读不满、找不到候选、候选校验不过）都返回 null，
    /// 由调用方回退到整本重放 —— **宁可慢，不可错**。
    /// </summary>
    /// <param name="path">journal 路径。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>下一个可用的序号；无法确定时返回 null。</returns>
    public static async Task<long?> ProbeNextSequenceAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return 1;
        }

        var length = new FileInfo(path).Length;
        if (length == 0)
        {
            return 1;
        }

        // 窗口必须能装下**最大的一条记录**（头 + TaskId + payload），
        // 否则最后一条记录的头部可能落在窗口外。
        var window = (int)Math.Min(length, TailProbeWindowSize);
        var buffer = ArrayPool<byte>.Shared.Rent(window);

        try
        {
            using (var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                ReadBufferSize,
                FileOptions.SequentialScan))
            {
                stream.Seek(length - window, SeekOrigin.Begin);

                var read = 0;
                while (read < window)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(read, window - read), ct).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    read += count;
                }

                if (read < window)
                {
                    // 文件在读的过程中变短了（有人在删/改）：不可信。
                    return null;
                }
            }

            var sequence = ProbeLastCompleteSequence(buffer, window, length - window, length);
            return sequence is null ? null : sequence.Value + 1;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 在缓冲区里从后往前找最后一条完整记录（返回它的序号）。
    /// 找不到、或候选校验不过 → null（调用方回退整本重放）。
    /// </summary>
    /// <param name="buffer">池化缓冲区（长度可能大于 <paramref name="length"/>，只能读前 length 字节）。</param>
    /// <param name="length">缓冲区内**有效**字节数。</param>
    /// <param name="bufferStart">有效字节在文件中的起始偏移。</param>
    /// <param name="fileLength">文件总长度。</param>
    private static long? ProbeLastCompleteSequence(byte[] buffer, int length, long bufferStart, long fileLength)
    {
        var crc = new Crc32();

        for (var i = length - 4; i >= 0; i--)
        {
            if (buffer[i] != MagicByte0 || buffer[i + 1] != MagicByte1
                || buffer[i + 2] != MagicByte2 || buffer[i + 3] != MagicByte3)
            {
                continue;
            }

            // 头必须完整落在缓冲区内。
            if (i + JournalFormat.HeaderSize > length)
            {
                continue;
            }

            var header = buffer.AsSpan(i, JournalFormat.HeaderSize);
            if (JournalFormat.ReadMagic(header) != JournalFormat.Magic)
            {
                continue;
            }

            if (JournalFormat.ReadFormatVersion(header) > JournalFormat.FormatVersion)
            {
                continue;
            }

            if (JournalFormat.ReadChecksumAlgorithm(header) != JournalFormat.ChecksumAlgorithmCrc32Iso)
            {
                continue;
            }

            var payloadLength = JournalFormat.ReadPayloadLength(header);
            var taskIdLength = JournalFormat.ReadTaskIdLength(header);
            if (payloadLength < 0 || payloadLength > JournalFormat.MaxPayloadLength
                || taskIdLength < 0 || taskIdLength > JournalFormat.MaxTaskIdLength)
            {
                continue;
            }

            var bodyLength = payloadLength + taskIdLength;
            var recordStart = bufferStart + i;
            var recordEnd = recordStart + JournalFormat.HeaderSize + bodyLength;

            if (recordEnd > fileLength)
            {
                // payload 里的字节凑巧撞上 magic：不可能是一条完整记录。
                continue;
            }

            if (i + JournalFormat.HeaderSize + bodyLength <= length)
            {
                // 整条记录都在窗口内：校验和必须过。
                crc.Reset();
                crc.Append(header[..JournalFormat.OffsetChecksum]);
                crc.Append(buffer.AsSpan(i + JournalFormat.HeaderSize, bodyLength));
                if (crc.GetCurrentHashAsUInt32() != JournalFormat.ReadChecksum(header))
                {
                    // 校验不过：可能是损坏的尾巴，也可能压根不是记录。
                    // 交给整本重放去分辨（尾部半写 vs 中间损坏），这里不猜。
                    return null;
                }
            }
            else
            {
                // 记录没完整落在窗口内 → 校验不了 → 不敢认。
                // （正常文件不会走到这里：窗口 = 头 + TaskId + 最大 payload，
                //   而单条记录最大就这么多字节，最后一条必然完整落在窗口内。）
                return null;
            }

            return JournalFormat.ReadSequence(header);
        }

        return null;
    }

    /// <summary>
    /// 尾部半写恢复：重放以确定最后一条完整记录，然后截断尾部。
    /// 中间损坏时不做任何截断，返回只读诊断结论。
    /// </summary>
    public async Task<JournalDiagnosis> RecoverAsync(CancellationToken ct)
    {
        // 尾部半写恢复只关心「记录读到哪儿了、校验过没过」，不关心载荷内容：
        // 用只校验策略，避免为一次纯校验付整本载荷的物化成本。
        await foreach (var _ in ReplayAsync(0, JournalReplayPolicy.ValidateOnly, ct).ConfigureAwait(false))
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
