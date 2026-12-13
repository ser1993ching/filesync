using System.Buffers.Binary;
using System.IO.Hashing;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;

namespace FileSync.Storage.Index;

/// <summary>
/// 有序扫描索引段的 k 路归并（T1.8 扫描 checkpoint 续扫）。
///
/// 为什么需要它：续扫时「上一段已经写好（严格有序）」与「这一段重列后写出（也严格有序）」，
/// 但两段之间可能有重叠（被中断的那个目录要整个重列）。直接拼接会让索引不再是前序遍历序，
/// 而三方 merge-walk 严格依赖这一点（v3 同步引擎 §3.2）。所以用一次 k 路归并产出**一个**严格递增的索引：
/// <list type="bullet">
/// <item>同一路径出现多次时**后面的段胜出**（后写的观察更新）；</item>
/// <item>内存只与「同时打开的段数 × 单条记录」有关，与文件数无关（v3 低内存存储与扫描架构 §1、§4）；</item>
/// <item>段数超过 <c>maxOpenRuns</c> 时多轮归并，绝不一次打开全部文件。</item>
/// </list>
///
/// 输入段必须已经按同一前序遍历序排好（扫描器的排序保证这一点，
/// 读取时还会逐段做一次有序性校验：坏段不能被当成有序输入）。
/// </summary>
public static class ScanIndexSegmentMerger
{
    /// <summary>
    /// 把若干有序段归并成一个索引文件（完成尾形态，可直接被 <see cref="ScanIndexReader"/> 校验）。
    ///
    /// </summary>
    /// <param name="orderedSegmentPaths">按优先级排序的有序段路径（后面的段覆盖前面的同名路径）。</param>
    /// <param name="outputPath">输出索引路径。</param>
    /// <param name="epochId">输出索引记录的 ScanEpoch（续扫时是新的 epoch）。</param>
    /// <param name="endpointId">端点标识。</param>
    /// <param name="maxOpenRuns">归并时最多同时打开的段数（&lt; 2 视为 2）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>输出索引路径。</returns>
    public static async Task<string> MergeAsync(
        IReadOnlyList<string> orderedSegmentPaths,
        string outputPath,
        Guid epochId,
        string endpointId,
        int maxOpenRuns,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(orderedSegmentPaths);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        ArgumentNullException.ThrowIfNull(endpointId);

        var fanIn = Math.Max(2, maxOpenRuns);

        var outputFull = Path.GetFullPath(outputPath);
        foreach (var segment in orderedSegmentPaths)
        {
            // 输入与输出不得是同一个文件：归并是「读旧段 → 写新段」，原地重叠会自读。
            if (string.Equals(Path.GetFullPath(segment), outputFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("归并输出路径不能同时作为输入段。", nameof(orderedSegmentPaths));
            }
        }

        if (orderedSegmentPaths.Count == 0)
        {
            throw new ArgumentException("归并至少需要一段输入。", nameof(orderedSegmentPaths));
        }

        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var nameComparison = StringComparison.OrdinalIgnoreCase;

        // 单段：直接搬到输出位置（仍然要重写成带完成尾的索引，保留 epoch 语义）。
        var segments = new List<string>(orderedSegmentPaths);
        var round = 0;

        while (segments.Count > fanIn)
        {
            var next = new List<string>((segments.Count + fanIn - 1) / fanIn);

            for (var i = 0; i < segments.Count; i += fanIn)
            {
                var group = segments.GetRange(i, Math.Min(fanIn, segments.Count - i));
                if (group.Count == 1)
                {
                    next.Add(group[0]);
                    continue;
                }

                var intermediate = IntermediatePath(outputPath, round, next.Count);

                await MergeGroupAsync(group, intermediate, epochId, endpointId, nameComparison, ct).ConfigureAwait(false);

                next.Add(intermediate);
            }

            segments = next;
            round++;
        }

        await MergeGroupAsync(segments, outputPath, epochId, endpointId, nameComparison, ct).ConfigureAwait(false);

        // 输入段归调用方所有（它们可能是另一个扫描段，也可能被别处持有），本方法绝不删它们。
        return outputPath;
    }

    /// <summary>归并一组段到目标路径（写临时文件 → 校验 → 原子发布）。</summary>
    private static async Task MergeGroupAsync(
        IReadOnlyList<string> group,
        string outputPath,
        Guid epochId,
        string endpointId,
        StringComparison nameComparison,
        CancellationToken ct)
    {
        var tempPath = outputPath + ".merging-tmp";
        var bufferSize = ScanIndexFormat.MaxRecordLength;
        var scratch = new byte[bufferSize];
        var crc = new Crc32();
        long count = 0;

        var readers = new List<SegmentCursor>(group.Count);

        try
        {
            foreach (var path in group)
            {
                var cursor = new SegmentCursor(path);

                // 预读第一条：归并循环从「当前条目」开始比较，不预读就永远选不出候选。
                await cursor.AdvanceAsync(ct).ConfigureAwait(false);
                readers.Add(cursor);
            }

            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
            {
                var header = BuildHeader(epochId, endpointId);
                crc.Append(header);
                await stream.WriteAsync(header, ct).ConfigureAwait(false);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    // 选取当前键最小的段：优先级 = 段序号（后面的段胜出），
                    // 因此比较键相同时也取「段序号更大」的那一个。
                    var bestValue = -1;
                    for (var i = 0; i < readers.Count; i++)
                    {
                        var candidate = readers[i].Current;
                        if (candidate is null)
                        {
                            continue;
                        }

                        if (bestValue < 0)
                        {
                            bestValue = i;
                            continue;
                        }

                        var order = PathOrder.Compare(readers[bestValue].Current!.Path, candidate.Path, nameComparison);

                        if (order > 0 || (order == 0 && i > bestValue))
                        {
                            bestValue = i;
                        }
                    }

                    if (bestValue < 0)
                    {
                        break;
                    }

                    var entry = readers[bestValue].Current!;

                    // 同一路径在多个段里出现时，段序号更大的（后写的）胜出；
                    // 输掉的那几路也要推进，否则它的旧值会在下一轮又被选中。
                    for (var i = 0; i < readers.Count; i++)
                    {
                        var candidate = readers[i].Current;
                        if (candidate is null || i == bestValue)
                        {
                            continue;
                        }

                        if (PathOrder.Compare(candidate.Path, entry.Path, nameComparison) == 0)
                        {
                            await readers[i].AdvanceAsync(ct).ConfigureAwait(false);
                        }
                    }

                    var size = ScanIndexFormat.Encode(entry, scratch);
                    crc.Append(scratch.AsSpan(0, size));
                    await stream.WriteAsync(scratch.AsMemory(0, size), ct).ConfigureAwait(false);
                    count++;

                    await readers[bestValue].AdvanceAsync(ct).ConfigureAwait(false);
                }

                var footer = new byte[ScanIndexFormat.CompleteFooterLength];
                BinaryPrimitives.WriteInt64LittleEndian(footer, count);
                BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(long)), crc.GetCurrentHashAsUInt32());
                ScanIndexFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(long) + sizeof(uint)));

                await stream.WriteAsync(footer, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            // 重新读取验证：归并出来的索引同样不能只相信写入返回值。
            var verified = await VerifyAsync(tempPath, count, nameComparison, ct).ConfigureAwait(false);
            if (!verified)
            {
                throw new IOException($"归并出的扫描索引校验失败：{outputPath}（期望 {count} 条）。");
            }

            await AtomicFileReplace.MoveAsync(tempPath, outputPath, overwrite: true, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var reader in readers)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static byte[] BuildHeader(Guid epochId, string endpointId)
    {
        var endpointBytes = System.Text.Encoding.UTF8.GetByteCount(endpointId);
        var header = new byte[ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int) + endpointBytes];

        var position = 0;
        ScanIndexFormat.FileMagic.CopyTo(header.AsSpan(position));
        position += ScanIndexFormat.FileMagic.Length;

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), ScanIndexFormat.CurrentVersion);
        position += sizeof(int);

        epochId.TryWriteBytes(header.AsSpan(position, 16));
        position += 16;

        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(position), DateTimeOffset.UtcNow.UtcTicks);
        position += sizeof(long);

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), endpointBytes);
        position += sizeof(int);

        System.Text.Encoding.UTF8.GetBytes(endpointId, header.AsSpan(position));

        return header;
    }

    /// <summary>重新读取并校验（校验和 + 条目数 + 严格前序遍历序）。</summary>
    private static async Task<bool> VerifyAsync(
        string path,
        long expectedCount,
        StringComparison nameComparison,
        CancellationToken ct)
    {
        try
        {
            using var reader = ScanIndexReader.Open(path, requireOrdered: true, nameComparison: nameComparison);

            var count = 0L;
            await foreach (var _ in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
            {
                count++;
            }

            return reader.IsVerified
                && reader.FooterEntryCount == expectedCount
                && count == expectedCount
                && reader.Header.EpochId != Guid.Empty;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static string IntermediatePath(string outputPath, int round, int index) =>
        $"{outputPath}.merge-r{round}-{index:D5}.tmp";

    private static void SafeDelete(string path)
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
            // 清理失败不影响正确性：残留段文件不会被当成有效索引。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 归并游标：顺序读取一个有序段，只保留当前一条记录（内存与文件数无关）。
    /// </summary>
    private sealed class SegmentCursor : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private readonly byte[] _record = new byte[ScanIndexFormat.MaxRecordLength];
        private readonly byte[] _lengthBuffer = new byte[sizeof(int)];
        private readonly long _dataOffset;

        /// <summary>
        /// 这个段带不带文件头。
        ///
        /// 外部排序产出的**裸记录段**（<c>ScanRunFile</c>）没有任何头尾：
        /// 整个文件就是「长度前缀 + 记录」的串联，最后一条记录后面什么也没有。
        /// 因此要拿长度去探测「结束尾」的规则对它根本不适用。
        /// 不加这个区分，短小的裸段（例如只含 a、a/b 两条目录记录，总长不足 20 字节）
        /// 会被整段当成「完成尾」丢掉 —— 归并结果会静默少掉整段的内容。
        /// </summary>
        private readonly bool _hasHeader;

        public SegmentCursor(string path)
        {
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);

            // 段可能是 v2 可续扫格式（带可续扫头）：记录区从头之后开始，必须跳过头部。
            _dataOffset = ReadHeaderLength(_stream, out _hasHeader);
            _stream.Position = _dataOffset;
        }

        /// <summary>
        /// 返回记录区起始偏移。段文件与扫描索引同一格式，头部长度由端点标识长度决定；
        /// 可续扫段还多一个可续扫头。
        ///
        /// 归并是公开 API，输入段必须两种都接受：
        /// <list type="bullet">
        /// <item>写入器产出的索引（带 v1 头、可选 v2 可续扫头与结束尾）；</item>
        /// <item>外部排序产生的**裸记录段**（<c>ScanRunFile</c>：只有长度前缀 + 记录，没有任何文件头）。
        /// 裸段的第一个字节就是记录长度，不可能与 <see cref="ScanIndexFormat.FileMagic"/> 相同，
        /// 因此按魔数探测即可区分，不需要额外的格式标志。</item>
        /// </list>
        /// </summary>
        private static long ReadHeaderLength(FileStream stream, out bool hasHeader)
        {
            hasHeader = false;
            var fixedPartLength = ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int);

            // 短于固定头的文件不可能是带头的索引：当作裸记录段（空段也是合法输入）。
            if (stream.Length < fixedPartLength)
            {
                return 0;
            }

            var header = new byte[fixedPartLength];
            stream.ReadExactly(header);

            if (!header.AsSpan(0, ScanIndexFormat.FileMagic.Length).SequenceEqual(ScanIndexFormat.FileMagic))
            {
                // 没有文件头：裸记录段从偏移 0 开始。
                return 0;
            }

            hasHeader = true;

            var version = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(ScanIndexFormat.FileMagic.Length));
            var endpointLength = BinaryPrimitives.ReadInt32LittleEndian(
                header.AsSpan(ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long)));

            if (endpointLength < 0 || endpointLength > 64 * 1024)
            {
                throw new InvalidDataException("归并输入段的端点标识长度非法。");
            }

            stream.Position += endpointLength;
            var offset = stream.Position;

            if (version < 2)
            {
                return offset;
            }

            // 探测可续扫头（魔数 + 固定部分）。
            var probe = new byte[ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long) + sizeof(int)];
            if (stream.Length - stream.Position < probe.Length)
            {
                return offset;
            }

            stream.ReadExactly(probe);

            if (!probe.AsSpan(0, ScanIndexFormat.ResumableMagic.Length).SequenceEqual(ScanIndexFormat.ResumableMagic))
            {
                return offset;
            }

            var scannerLength = BinaryPrimitives.ReadInt32LittleEndian(
                probe.AsSpan(ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long)));

            if (scannerLength < 0 || scannerLength > 4096)
            {
                throw new InvalidDataException("归并输入段的可续扫头非法。");
            }

            stream.Position += scannerLength;

            var comparisonLengthBuffer = new byte[sizeof(int)];
            stream.ReadExactly(comparisonLengthBuffer);
            var comparisonLength = BinaryPrimitives.ReadInt32LittleEndian(comparisonLengthBuffer);

            if (comparisonLength < 0 || comparisonLength > 4096)
            {
                throw new InvalidDataException("归并输入段的可续扫头非法。");
            }

            stream.Position += comparisonLength;
            return stream.Position;
        }

        public ScanEntry? Current { get; private set; }

        /// <summary>读取末尾 <paramref name="count"/> 字节（不移动主读位置）。</summary>
        private async Task<byte[]> ReadTailAsync(int count, CancellationToken ct)
        {
            var buffer = new byte[count];
            var position = _stream.Position;
            _stream.Position = _stream.Length - count;

            try
            {
                await _stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            }
            finally
            {
                _stream.Position = position;
            }

            return buffer;
        }

        /// <summary>尾巴是否是指定类型的结束尾巴（魔数完全匹配）。</summary>
        private static bool IsFooter(byte[] tail, int footerLength, ReadOnlySpan<byte> magic) =>
            tail.Length >= footerLength
            && tail.AsSpan(tail.Length - magic.Length).SequenceEqual(magic);

        public async Task AdvanceAsync(CancellationToken ct)
        {
            Current = null;

            // 记录区结束于「结束尾」：完成尾或部分尾，两者都不能被当成记录。
            //
            // 两个尾长度不同（完成尾 20 B、部分尾 16 B），只靠长度判会漏：
            // 16..19 字节的尾巴会被错误地当成长度字段去解析，读出垃圾长度。
            // 因此按尾魔数精确判定，只剩「魔数完全对不上的半截尾」才用长度兜底。
            var remaining = _stream.Length - _stream.Position;
            if (remaining <= 0)
            {
                return;
            }

            // 裸记录段没有尾巴：整个文件都是记录，读完就是读完。
            // 对它做「剩余不足 20 字节就当作尾」的探测会把末尾的短小记录（甚至整段）吞掉。
            if (!_hasHeader)
            {
                var bareRemaining = _stream.Length - _stream.Position;
                if (bareRemaining <= 0 || bareRemaining < sizeof(int))
                {
                    return;
                }
            }

            if (_hasHeader && remaining <= ScanIndexFormat.CompleteFooterLength)
            {
                var tail = await ReadTailAsync((int)remaining, ct).ConfigureAwait(false);

                if (IsFooter(tail, ScanIndexFormat.PartialFooterLength, ScanIndexFormat.PartialMagic)
                    || IsFooter(tail, ScanIndexFormat.CompleteFooterLength, ScanIndexFormat.EndMagic))
                {
                    return;
                }
            }

            await _stream.ReadExactlyAsync(_lengthBuffer, ct).ConfigureAwait(false);

            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(_lengthBuffer);
            if (payloadLength < 0 || payloadLength > ScanIndexFormat.MaxRecordLength)
            {
                throw new InvalidDataException($"扫描索引段记录长度非法：{payloadLength}。");
            }

            // 读到结束尾之前停：记录区之后是尾巴，不能解码成记录。
            //
            // 裸记录段没有尾巴：上界就是文件末尾。留出尾巴的余量会把最后一条记录（甚至末尾整段）
            // 当成「尾巴的前半部分」直接丢弃 —— 归并结果会静默少掉内容。
            var limit = _hasHeader
                ? _stream.Length - ScanIndexFormat.PartialFooterLength
                : _stream.Length;

            if (_stream.Position + payloadLength > limit)
            {
                Current = null;
                return;
            }

            _lengthBuffer.CopyTo(_record, 0);
            await _stream.ReadExactlyAsync(_record.AsMemory(sizeof(int), payloadLength), ct).ConfigureAwait(false);

            ScanIndexFormat.Decode(_record.AsSpan(0, sizeof(int) + payloadLength), out var entry);
            Current = entry;
        }

        public async ValueTask DisposeAsync()
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
