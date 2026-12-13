using System.Buffers.Binary;
using System.IO.Hashing;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Storage;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 按**前序遍历序**把本轮观察流与旧索引归并成一条严格递增的记录流。
///
/// 为什么不直接把两段交给 <see cref="ScanIndexSegmentMerger"/>：归并器只懂「键相同则后段胜出」，
/// 那是**平序**语义；而扫描索引的序是**前序**（目录排在它的子项之前）。
/// 续扫时本轮会写出旧索引里已经存在的目录项（父目录重走时必须重新产出目录条目），
/// 于是同一条路径在旧索引里排在它自己的子项之前、在新流里排在一个更大的路径之后。
/// 按长度前缀流拼接，旧索引里那个目录项的子项就会排到它前面 —— 索引不再前序，
/// merge-walk 全盘失效。
///
/// 这里的做法（「按前序追加」）：
/// <list type="number">
/// <item>从本轮已经写好的段里读出本轮第一条记录的路径 <c>P</c>（程序的偏序保证：
/// 本轮观察到的每条路径都 ≥ P）；</item>
/// <item>从旧索引里流式复制所有前序序小于 <c>P</c> 的记录（子树跳过/丢弃区间之外），
/// 遇到第一条旧记录 <c>E</c> 满足前序序 <c>E ≥ P</c>（即「半路被中断的那个目录」）就停手；</item>
/// <item>把本轮段整段追加。</item>
/// </list>
/// 此时那个目录还没开始产出，「它之前」整段是旧的、「它及之后」整段是新的，
/// 拼接处天然是严格递增的。被打断目录之前已经完成、本轮被整体跳过的子树仍留在旧段里，
/// 位置与内容都不变；被打断目录的重列与本轮的新观察恰好从旧段停手的位置开始，
/// 因此既不会重复也不会缺项。
///
/// 两条不变量保证上面的推理成立，续扫计划构建时逐条校验：
/// 旧索引严格递增、本轮段严格递增、旧段第一段在本轮段第一段之前（见 <see cref="IsPrefixOf"/>）。
/// 内存只保留两路「当前记录」，与文件数无关（v3 低内存存储与扫描架构 §1）。
/// </summary>
internal sealed class ScanStreamMerge
{
    private readonly StringComparison _comparison;

    public ScanStreamMerge(StringComparison comparison) => _comparison = comparison;

    /// <summary>被丢弃的旧记录数（它们都在本轮的重走范围内）。</summary>
    public int DiscardedEntryCount { get; private set; }

    /// <summary>
    /// 判断旧段的第一条记录是否严格排在候选段的第一条记录之前。
    ///
    /// 抽出来单独判断的理由：没有旧记录时正常拼接；而旧段第一条不比候选段第一条小，
    /// 说明旧段里根本没有「本轮之前」的内容（或者一侧为空），两种情况都不该走拼接路径。
    /// </summary>
    public static async Task<bool> IsPrefixOfAsync(
        string candidatePrefix,
        string nextSegment,
        StringComparison comparison,
        CancellationToken ct)
    {
        await using var before = new StreamCursor(candidatePrefix, comparison);

        if (!await before.AdvanceAsync(ct).ConfigureAwait(false))
        {
            // 旧段里一条记录都没有：拼接没有意义。
            return false;
        }

        await using var next = new StreamCursor(nextSegment, comparison);

        if (!await next.AdvanceAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        // 旧段的首条记录必须不晚于新段的首条：两段可以以同一条记录开头
        // （续扫时根目录、被打断目录的祖先都在两段里各有一份），那是正常重叠，不是错位。
        return PathOrder.Compare(before.Current!.Path, next.Current!.Path, comparison) <= 0;
    }

    /// <summary>
    /// 把旧段 + 候选段拼成一条严格前序的记录流（只产出记录，不写头尾）。
    /// </summary>
    /// <param name="candidatePrefixes">旧段（按优先级，后面的段优先；通常只有一段）。</param>
    /// <param name="nextSegment">本轮段；它的条目按原顺序追加在旧段保留部分之后。</param>
    /// <param name="boundary">
    /// 分界线：旧段里**严格排在它之前**的记录原样保留，它及之后的旧记录一律交给本轮重写。
    /// 这是本类唯一的判据 —— 靠「这个路径是否属于某棵可复用子树」来决定去留是不成立的：
    /// 一个目录可能既没被复用、也不是被打断的那个（例如被打断目录的兄弟），
    /// 它的旧记录仍然必须原样保留，否则续扫会凭空丢掉已观察到的内容。
    /// </param>
    public async IAsyncEnumerable<ScanEntry> MergeAsync(
        IReadOnlyList<string> candidatePrefixes,
        string nextSegment,
        RelativePath boundary,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(candidatePrefixes);

        await using var next = new StreamCursor(nextSegment, _comparison);
        var hasNext = await next.AdvanceAsync(ct).ConfigureAwait(false);

        for (var index = 0; index < candidatePrefixes.Count; index++)
        {
            await using var cursor = new StreamCursor(candidatePrefixes[index], _comparison);
            var hitBoundary = false;

            while (await cursor.AdvanceAsync(ct).ConfigureAwait(false))
            {
                var existing = cursor.Current!;

                // 后面的段优先：同键记录已经在更后面的旧段里处理过了。
                if (index + 1 < candidatePrefixes.Count
                    && await ContainsPathAsync(candidatePrefixes[index + 1], existing.Path, ct).ConfigureAwait(false))
                {
                    continue;
                }

                if (PathOrder.Compare(existing.Path, boundary, _comparison) >= 0)
                {
                    // 到分界线为止：从这里起的旧记录都在本轮的重写范围内（被打断目录及其之后），
                    // 交给本轮段。旧段严格有序，因此可以直接停手。
                    //
                    // 必须用 break 而不是 yield break：后者会结束整个迭代器，
                    // 本轮段就再也不会被追加（续扫结果会凭空丢掉被打断目录及其后的全部内容）。
                    hitBoundary = true;
                    break;
                }

                yield return existing;
            }

            if (hitBoundary)
            {
                break;
            }
        }

        // 旧段已经用尽或停手：本轮段从分界线（含）开始追加。
        //
        // 不能「整段追加」：本轮段是从根重新走一遍写出来的，它开头必然包含旧段已经产出的
        // 那些记录（根、被打断目录的祖先、以及复用的目录项），整段拼上来会造成重复且破坏前序。
        // 所以从第一条 >= boundary 的记录开始接。
        while (hasNext && PathOrder.Compare(next.Current!.Path, boundary, _comparison) < 0)
        {
            hasNext = await next.AdvanceAsync(ct).ConfigureAwait(false);
        }

        if (!hasNext)
        {
            yield break;
        }

        do
        {
            ct.ThrowIfCancellationRequested();
            yield return next.Current!;
        }
        while (await next.AdvanceAsync(ct).ConfigureAwait(false));
    }

    /// <summary>流式判断某个旧段里是否还留着该路径（段很小，逐条比较即可；不物化）。</summary>
    private async Task<bool> ContainsPathAsync(string path, RelativePath target, CancellationToken ct)
    {
        await using var cursor = new StreamCursor(path, _comparison);

        while (await cursor.AdvanceAsync(ct).ConfigureAwait(false))
        {
            var order = PathOrder.Compare(cursor.Current!.Path, target, _comparison);

            if (order == 0)
            {
                return true;
            }

            if (order > 0)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 一条只保留「当前记录」的顺序游标，能直接读扫描索引（带完成尾/部分尾）或裸记录段。
    /// </summary>
    private sealed class StreamCursor : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private readonly StringComparison _comparison;
        private readonly byte[] _record = new byte[ScanIndexFormat.MaxRecordLength];
        private readonly byte[] _lengthBuffer = new byte[sizeof(int)];
        private readonly long _dataOffset;
        private readonly long _recordEnd;

        private RelativePath? _previous;

        public StreamCursor(string path, StringComparison comparison)
        {
            _comparison = comparison;

            // 允许覆盖与删除：归并结束后要把结果原子替换到同一个路径上（部分索引 → 完成索引），
            // 若这里只允许共享读，替换就会被自己的读句柄挡住（Windows 无 POSIX 的 unlink-on-open）。
            _stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);

            var (offset, end) = IndexLayout.Probe(_stream);
            _dataOffset = offset;
            _recordEnd = end;
            _stream.Position = _dataOffset;
        }

        public ScanEntry? Current { get; private set; }

        public async Task<bool> AdvanceAsync(CancellationToken ct)
        {
            Current = null;

            if (_stream.Position + sizeof(int) > _recordEnd)
            {
                if (_stream.Position != _recordEnd)
                {
                    // 落盘期间被切断的记录：序列到这里就结束了（它本来也不是有效观察）。
                    _stream.Position = _recordEnd;
                }

                return false;
            }

            await _stream.ReadExactlyAsync(_lengthBuffer, ct).ConfigureAwait(false);
            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(_lengthBuffer);

            if (payloadLength < 0
                || payloadLength > ScanIndexFormat.MaxRecordLength
                || _stream.Position + payloadLength > _recordEnd)
            {
                throw new InvalidDataException($"扫描索引段记录长度非法：{payloadLength}。");
            }

            _lengthBuffer.CopyTo(_record, 0);
            await _stream.ReadExactlyAsync(_record.AsMemory(sizeof(int), payloadLength), ct).ConfigureAwait(false);

            ScanIndexFormat.Decode(_record.AsSpan(0, sizeof(int) + payloadLength), out var entry);

            // 输入段必须严格有序：坏段不能被当成有序输入拼进新索引。
            if (_previous is { } previous && PathOrder.Compare(previous, entry.Path, _comparison) >= 0)
            {
                throw new InvalidDataException($"归并输入段未按前序遍历序排列：{previous.Value} → {entry.Path}。");
            }

            _previous = entry.Path;
            Current = entry;
            return true;
        }

        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }
}

/// <summary>
/// 探测一个索引/段的布局：记录区起点与终点。
///
/// 段文件有两种来源：写入器产出的索引（带 v1 头、可能带 v2 可续扫头与结束尾），
/// 以及外部排序产生的裸记录段（<c>ScanRunFile</c>：只有长度前缀 + 记录）。
/// 归并是公开 API，两种都必须能读，因此这里按魔数探测，而不是假设某种固定布局。
/// </summary>
internal static class IndexLayout
{
    /// <summary>返回（记录区起点，记录区终点）：终点就是结束尾的起点。</summary>
    public static (long DataOffset, long RecordEnd) Probe(FileStream stream)
    {
        var fixedPart = new byte[ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int)];

        if (stream.Length < fixedPart.Length)
        {
            // 太短，不可能是带头的索引：当成裸记录段（空段是合法的外部排序产物）。
            return (0, stream.Length);
        }

        var start = stream.Position;
        stream.Position = 0;
        stream.ReadExactly(fixedPart);

        if (!fixedPart.AsSpan(0, ScanIndexFormat.FileMagic.Length).SequenceEqual(ScanIndexFormat.FileMagic))
        {
            stream.Position = start;
            return (0, stream.Length);
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(fixedPart.AsSpan(ScanIndexFormat.FileMagic.Length));
        var endpointLength = BinaryPrimitives.ReadInt32LittleEndian(
            fixedPart.AsSpan(ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long)));

        if (endpointLength < 0 || endpointLength > 64 * 1024
            || fixedPart.Length + endpointLength > stream.Length)
        {
            stream.Position = start;
            return (0, stream.Length);
        }

        var dataOffset = fixedPart.Length + endpointLength;

        if (!TrySkipResumableHeader(stream, version, dataOffset, out var resumableOffset))
        {
            // 可续扫头识别失败：退回 v1 头之后，与读取端行为一致。
            resumableOffset = dataOffset;
        }

        return (resumableOffset, stream.Length - FooterLength(stream, resumableOffset));
    }

    /// <summary>结束尾的长度：完成尾 20 字节、部分尾 16 字节、裸段 0 字节。</summary>
    private static long FooterLength(FileStream stream, long dataOffset)
    {
        if (stream.Length - dataOffset >= ScanIndexFormat.CompleteFooterLength)
        {
            var magic = ReadTailMagic(stream, ScanIndexFormat.CompleteFooterLength);
            if (magic.AsSpan().SequenceEqual(ScanIndexFormat.EndMagic))
            {
                return ScanIndexFormat.CompleteFooterLength;
            }
        }

        if (stream.Length - dataOffset >= ScanIndexFormat.PartialFooterLength)
        {
            var magic = ReadTailMagic(stream, ScanIndexFormat.PartialFooterLength);
            if (magic.AsSpan().SequenceEqual(ScanIndexFormat.PartialMagic))
            {
                return ScanIndexFormat.PartialFooterLength;
            }
        }

        return 0;
    }

    private static byte[] ReadTailMagic(FileStream stream, int footerLength)
    {
        var position = stream.Position;
        var magic = new byte[8];

        try
        {
            stream.Position = stream.Length - 8;
            stream.ReadExactly(magic);
        }
        finally
        {
            stream.Position = position;
        }

        return magic;
    }

    private static bool TrySkipResumableHeader(FileStream stream, int version, long dataOffset, out long offset)
    {
        offset = dataOffset;

        if (version < 2)
        {
            return true;
        }

        var fixedPartLength = ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long) + sizeof(int);
        if (stream.Length - dataOffset < fixedPartLength)
        {
            return true;
        }

        var position = stream.Position;
        stream.Position = dataOffset;
        var fixedPart = new byte[fixedPartLength];
        stream.ReadExactly(fixedPart);
        stream.Position = position;

        if (!fixedPart.AsSpan(0, ScanIndexFormat.ResumableMagic.Length).SequenceEqual(ScanIndexFormat.ResumableMagic))
        {
            return true;
        }

        var scannerLength = BinaryPrimitives.ReadInt32LittleEndian(
            fixedPart.AsSpan(ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long)));

        if (scannerLength < 0 || scannerLength > 4096)
        {
            return false;
        }

        // 比较规则长度位于扫描器版本**之后**，不在固定头里：必须按扫描器版本长度再读一次。
        // 直接在当前缓冲区里按下标取会越界（扫描器版本一长就炸），这是本方法唯一会读两段的原因。
        var comparisonLengthOffset = dataOffset + fixedPartLength + scannerLength;
        if (stream.Length - comparisonLengthOffset < sizeof(int))
        {
            return false;
        }

        var comparisonLengthBytes = new byte[sizeof(int)];
        stream.Position = comparisonLengthOffset;
        stream.ReadExactly(comparisonLengthBytes);
        stream.Position = position;

        var comparisonLength = BinaryPrimitives.ReadInt32LittleEndian(comparisonLengthBytes);

        if (comparisonLength < 0 || comparisonLength > 4096)
        {
            return false;
        }

        offset = comparisonLengthOffset + sizeof(int) + comparisonLength;
        return offset <= stream.Length;
    }
}

/// <summary>
/// 记录流的写出与发布（续扫收尾用）。
///
/// 为什么不复用 <see cref="ScanIndexWriter"/>：写入器的批次/部分尾节奏是为「扫描边写边落盘」设计的，
/// 收尾时这里需要的只是「把归并好的记录流写成一份带完成尾、并通过重新读取校验的索引」。
/// </summary>
internal static class ScanIndexStreamWriter
{
    /// <summary>
    /// 写一份完成索引：头 → 记录流 → 完成尾 → Flush(flushToDisk) → 重新读取校验。
    /// 校验不通过即抛异常，绝不把未校验的索引留在最终路径上。
    /// </summary>
    public static async Task<long> WriteCompletedAsync(
        string path,
        Guid epochId,
        string endpointId,
        IAsyncEnumerable<ScanEntry> entries,
        StringComparison comparison,
        CancellationToken ct)
    {
        var tempPath = path + ".merge-tmp";
        var scratch = new byte[ScanIndexFormat.MaxRecordLength];
        var crc = new Crc32();
        long count = 0;

        await using (var stream = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.SequentialScan))
        {
            var header = BuildHeader(epochId, endpointId);
            crc.Append(header);
            await stream.WriteAsync(header, ct).ConfigureAwait(false);

            await foreach (var entry in entries.WithCancellation(ct).ConfigureAwait(false))
            {
                var size = ScanIndexFormat.Encode(entry, scratch);
                crc.Append(scratch.AsSpan(0, size));
                await stream.WriteAsync(scratch.AsMemory(0, size), ct).ConfigureAwait(false);
                count++;
            }

            var footer = new byte[ScanIndexFormat.CompleteFooterLength];
            BinaryPrimitives.WriteInt64LittleEndian(footer, count);
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(long)), crc.GetCurrentHashAsUInt32());
            ScanIndexFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(long) + sizeof(uint)));

            await stream.WriteAsync(footer, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        try
        {
            await VerifyAsync(tempPath, count, comparison, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Scanner.SafeDelete(tempPath);
            throw new IOException($"归并出的扫描索引校验失败：{path}（期望 {count} 条）。", ex);
        }

        await AtomicFileReplace.MoveAsync(tempPath, path, overwrite: true, ct).ConfigureAwait(false);
        return count;
    }

    /// <summary>重新读取并校验（校验和 + 条目数 + 严格前序遍历序）。</summary>
    private static async Task VerifyAsync(string path, long expectedCount, StringComparison comparison, CancellationToken ct)
    {
        using var reader = ScanIndexReader.Open(path, requireOrdered: true, nameComparison: comparison);

        var count = 0L;
        await foreach (var _ in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
        {
            count++;
        }

        if (!reader.IsVerified || reader.FooterEntryCount != expectedCount || count != expectedCount)
        {
            throw new InvalidDataException("归并出的索引没有通过写后回读校验。");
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
}
