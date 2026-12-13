using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Text;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;

namespace FileSync.Storage.Index;

/// <summary>扫描索引文件头。</summary>
public sealed record ScanIndexHeader
{
    public required Guid EpochId { get; init; }

    public required string EndpointId { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required int Version { get; init; }

    /// <summary>
    /// 是否是可续扫格式（v2 且在 v1 头之后带可续扫头）。
    /// v1 索引永远为 false。
    /// </summary>
    public bool IsResumable { get; init; }

    /// <summary>续扫前已提交的条目数（仅 <see cref="IsResumable"/> 为 true 时有效）。</summary>
    public long BaseEntryCount { get; init; }

    /// <summary>写入该索引的扫描器版本（仅 <see cref="IsResumable"/> 为 true 时有效）。</summary>
    public string? ScannerVersion { get; init; }

    /// <summary>写入该索引的名称比较规则（仅 <see cref="IsResumable"/> 为 true 时有效）。</summary>
    public StringComparison? NameComparison { get; init; }

    /// <summary>文件是否结束了 v2 可续扫头（前导偏移，仅供读取端定位）。</summary>
    public int DataOffset { get; init; }
}

/// <summary>
/// 扫描索引读取器。流式读取，记录逐条产出，绝不把全量条目装进内存。
///
/// 读到文件尾时校验校验和：校验不通过即抛异常，索引不得被当作有效观察结果使用。
///
/// 版本分派（T1.8 扫描 checkpoint 续扫）：
/// <list type=\"bullet\">
/// <item>v1：行为与之前完全一致 —— 只认可「完成尾」，严格按前序遍历序校验。</item>
/// <item>v2：完成尾的索引与 v1 语义相同；带**部分尾**的索引是「扫描中断后留下的已刷盘观察」，
/// 只能通过 <see cref="IsPartial"/> + <see cref="ReadEntriesAsync"/> 读取（不做有序校验，
/// 因为它可能停在某个目录的中间），且永远 <see cref="IsVerified"/> = false，
/// 绝不能被当作该 ScanEpoch 的有效观察结果（v3 低内存存储与扫描架构 §3）。</item>
/// </list>
/// </summary>
public sealed class ScanIndexReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly bool _requireOrdered;
    private readonly StringComparison _nameComparison;
    private readonly Crc32 _crc = new();
    private readonly byte[] _buffer = new byte[ScanIndexFormat.MaxRecordLength];
    private readonly byte[] _footer = new byte[ScanIndexFormat.CompleteFooterLength];
    private readonly byte[] _lengthBuffer = new byte[sizeof(int)];

    private long _dataOffset;

    private bool _disposed;

    private ScanIndexReader(FileStream stream, bool requireOrdered, StringComparison nameComparison)
    {
        _stream = stream;
        _requireOrdered = requireOrdered;
        _nameComparison = nameComparison;
    }

    /// <summary>文件头。</summary>
    public ScanIndexHeader Header { get; private set; } = null!;

    /// <summary>是否已完整读取并通过校验。</summary>
    public bool IsVerified { get; private set; }

    /// <summary>
    /// 是否是「扫描中断留下的部分索引」（v2 带部分尾）。
    /// 部分索引没有校验和，也不能证明删除，只用于续扫时跳过已完成的子树。
    /// </summary>
    public bool IsPartial { get; private set; }

    /// <summary>部分索引尾里的状态值（<see cref="IsPartial"/> 为 true 时有效）。</summary>
    public int PartialStatus { get; private set; }

    /// <summary>文件尾记录的条目数（完整读取后有效；部分索引读完记录后同样有效）。</summary>
    public long FooterEntryCount { get; private set; }

    /// <summary>记录区起始的绝对偏移（v1 头之后，或 v2 可续扫头之后）。</summary>
    private long DataOffset => _dataOffset;

    /// <summary>打开一个扫描索引。</summary>
    /// <param name="path">索引文件路径。</param>
    /// <param name="requireOrdered">是否校验索引按前序遍历序严格递增。</param>
    /// <param name="nameComparison">排序时使用的大小写规则，必须与写入端一致。</param>
    public static ScanIndexReader Open(
        string path,
        bool requireOrdered = true,
        StringComparison nameComparison = StringComparison.OrdinalIgnoreCase)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.SequentialScan);

        try
        {
            var reader = new ScanIndexReader(stream, requireOrdered, nameComparison);
            reader.Header = reader.ReadHeader();
            reader._dataOffset = reader.Header.DataOffset;
            return reader;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 流式读取全部条目。枚举结束时校验校验和与条目数。
    ///
    /// 部分索引（<see cref="IsPartial"/>）同样逐条产出，但结束时只做记录数与部分尾的一致性检查，
    /// 并且不做有序校验：调用方必须自己判断能否使用（续扫路径只看「已完成目录」的前缀）。
    /// </summary>
    public async IAsyncEnumerable<ScanEntry> ReadEntriesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var previousPath = (RelativePath?)null;
        var count = 0L;

        if (_stream.Position != _dataOffset)
        {
            _stream.Position = _dataOffset;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = _stream.Length - _stream.Position;

            // 结束尾：完成尾（带校验和）或部分尾（无校验和）。
            if (remaining == ScanIndexFormat.CompleteFooterLength
                || remaining == ScanIndexFormat.PartialFooterLength)
            {
                await ReadFooterAsync((int)remaining, count, ct).ConfigureAwait(false);
                yield break;
            }

            if (remaining < ScanIndexFormat.PartialFooterLength)
            {
                throw new InvalidDataException("扫描索引被截断，文件已损坏。");
            }

            var lengthBuffer = _lengthBuffer;
            await _stream.ReadExactlyAsync(lengthBuffer, ct).ConfigureAwait(false);
            var recordLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);

            if (recordLength < 0 || recordLength > ScanIndexFormat.MaxRecordLength)
            {
                throw new InvalidDataException($"扫描索引记录长度非法：{recordLength}。");
            }

            var total = sizeof(int) + recordLength;
            if (_buffer.Length < total)
            {
                throw new InvalidDataException("扫描索引记录超出缓冲区上限。");
            }

            _buffer[0] = lengthBuffer[0];
            _buffer[1] = lengthBuffer[1];
            _buffer[2] = lengthBuffer[2];
            _buffer[3] = lengthBuffer[3];

            await _stream.ReadExactlyAsync(_buffer.AsMemory(sizeof(int), recordLength), ct).ConfigureAwait(false);
            _crc.Append(_buffer.AsSpan(0, total));

            ScanIndexFormat.Decode(_buffer.AsSpan(0, total), out var entry);

            // 部分索引可能停在某个目录中间，有序校验只对已完成的索引有意义。
            if (_requireOrdered && !IsPartial && previousPath is not null
                && PathOrder.Compare(previousPath.Value, entry.Path, _nameComparison) >= 0)
            {
                throw new InvalidDataException($"扫描索引未按前序遍历序排列：{previousPath.Value} → {entry.Path}。");
            }

            previousPath = entry.Path;
            count++;
            yield return entry;
        }
    }

    /// <summary>
    /// 读取并校验结束尾。部分尾只记录条目数与状态，不参与校验和（它不表达有效结果）。
    /// </summary>
    private async Task ReadFooterAsync(int footerLength, long count, CancellationToken ct)
    {
        await _stream.ReadExactlyAsync(_footer.AsMemory(0, footerLength), ct).ConfigureAwait(false);
        var footer = _footer.AsMemory(0, footerLength);
        var magicOffset = footerLength - 8;

        var isComplete = footer.Span[magicOffset..].SequenceEqual(ScanIndexFormat.EndMagic);
        var isPartial = footer.Span[magicOffset..].SequenceEqual(ScanIndexFormat.PartialMagic);

        if (isComplete)
        {
            var storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(footer.Span[sizeof(long)..]);
            var computed = _crc.GetCurrentHashAsUInt32();
            if (storedChecksum != computed)
            {
                throw new InvalidDataException($"扫描索引校验和不匹配：写入 0x{storedChecksum:X8}，读回 0x{computed:X8}。");
            }

            FooterEntryCount = BinaryPrimitives.ReadInt64LittleEndian(footer.Span);
            IsVerified = true;
            return;
        }

        if (!isPartial)
        {
            throw new InvalidDataException("扫描索引缺少结束标记，文件已损坏。");
        }

        // 部分尾只可能出现在 v2 索引里。
        if (Header.Version < 2 || !Header.IsResumable)
        {
            throw new InvalidDataException("扫描索引出现部分尾，但不是可续扫格式，文件已损坏。");
        }

        FooterEntryCount = BinaryPrimitives.ReadInt64LittleEndian(footer.Span);
        PartialStatus = BinaryPrimitives.ReadInt32LittleEndian(footer.Span[sizeof(long)..]);

        if (FooterEntryCount != count)
        {
            throw new InvalidDataException($"扫描索引记录数不一致：尾写 {FooterEntryCount}，读到 {count}。");
        }

        IsPartial = true;
    }

    /// <summary>
    /// 读取文件头。文件头同样参与校验和计算（写入端按同样口径计算）。
    /// v2 索引在 v1 头之后还带一段「可续扫头」，按魔数识别。
    /// </summary>
    private ScanIndexHeader ReadHeader()
    {
        var fixedPart = new byte[ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int)];

        if (_stream.Length < fixedPart.Length)
        {
            throw new InvalidDataException("扫描索引长度不足，文件不是扫描索引。");
        }

        _stream.ReadExactly(fixedPart);

        var endpointLength = BinaryPrimitives.ReadInt32LittleEndian(
            fixedPart.AsSpan(ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long)));

        if (endpointLength < 0 || endpointLength > 64 * 1024)
        {
            throw new InvalidDataException("扫描索引端点标识长度非法。");
        }

        var endpointBytes = new byte[endpointLength];
        _stream.ReadExactly(endpointBytes);

        var header = new byte[fixedPart.Length + endpointLength];
        fixedPart.CopyTo(header, 0);
        endpointBytes.CopyTo(header, fixedPart.Length);
        _crc.Append(header);

        if (!header.AsSpan(0, ScanIndexFormat.FileMagic.Length).SequenceEqual(ScanIndexFormat.FileMagic))
        {
            throw new InvalidDataException("扫描索引魔数不匹配，文件不是扫描索引。");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(
            header.AsSpan(ScanIndexFormat.FileMagic.Length));

        if (version > ScanIndexFormat.CurrentVersion)
        {
            throw new NotSupportedException($"扫描索引版本 {version} 高于当前支持的 {ScanIndexFormat.CurrentVersion}。");
        }

        var epochOffset = ScanIndexFormat.FileMagic.Length + sizeof(int);
        var epoch = new Guid(header.AsSpan(epochOffset, 16));

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(epochOffset + 16));

        var baseHeader = new ScanIndexHeader
        {
            EpochId = epoch,
            EndpointId = Encoding.UTF8.GetString(endpointBytes),
            CreatedAtUtc = new DateTimeOffset(ticks, TimeSpan.Zero),
            Version = version,
            DataOffset = (int)_stream.Position,
        };

        return version >= 2 ? ReadResumableHeader(baseHeader) : baseHeader;
    }

    /// <summary>
    /// 读取 v2 可续扫头。魔数只有 4 字节，必须足够保守：
    /// 不匹配就当作「没有可续扫头」（此时记录区紧跟 v1 头，行为与 v1 相同）。
    /// </summary>
    private ScanIndexHeader ReadResumableHeader(ScanIndexHeader baseHeader)
    {
        var fixedPart = new byte[ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long) + sizeof(int)];

        if (_stream.Length - _stream.Position < fixedPart.Length + ScanIndexFormat.PartialFooterLength)
        {
            return baseHeader;
        }

        _stream.ReadExactly(fixedPart);

        if (!fixedPart.AsSpan(0, ScanIndexFormat.ResumableMagic.Length).SequenceEqual(ScanIndexFormat.ResumableMagic))
        {
            // 不是可续扫 v2：回退到 v1 头之后，记录区从这里开始（DataOffset 已在 baseHeader 里）。
            _stream.Position = baseHeader.DataOffset;
            return baseHeader;
        }

        var resumableVersion = BinaryPrimitives.ReadInt32LittleEndian(
            fixedPart.AsSpan(ScanIndexFormat.ResumableMagic.Length));

        if (resumableVersion > ScanIndexFormat.ResumableVersion)
        {
            throw new NotSupportedException($"可续扫索引头版本 {resumableVersion} 高于当前支持的 {ScanIndexFormat.ResumableVersion}。");
        }

        var baseEntryCount = BinaryPrimitives.ReadInt64LittleEndian(
            fixedPart.AsSpan(ScanIndexFormat.ResumableMagic.Length + sizeof(int)));

        var scannerVersionLength = BinaryPrimitives.ReadInt32LittleEndian(
            fixedPart.AsSpan(ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long)));

        if (scannerVersionLength < 0 || scannerVersionLength > 4096)
        {
            throw new InvalidDataException("可续扫索引头的扫描器版本长度非法。");
        }

        var scannerVersionBytes = new byte[scannerVersionLength];
        _stream.ReadExactly(scannerVersionBytes);

        var comparisonLengthBuffer = new byte[sizeof(int)];
        _stream.ReadExactly(comparisonLengthBuffer);
        var comparisonLength = BinaryPrimitives.ReadInt32LittleEndian(comparisonLengthBuffer);

        if (comparisonLength < 0 || comparisonLength > 4096)
        {
            throw new InvalidDataException("可续扫索引头的名称比较规则长度非法。");
        }

        var comparisonBytes = new byte[comparisonLength];
        _stream.ReadExactly(comparisonBytes);

        // 可续扫头参与校验和：写入端按同样口径计算。
        var crcPart = new byte[fixedPart.Length + scannerVersionLength + sizeof(int) + comparisonLength];
        fixedPart.CopyTo(crcPart, 0);
        scannerVersionBytes.CopyTo(crcPart, fixedPart.Length);
        comparisonLengthBuffer.CopyTo(crcPart, fixedPart.Length + scannerVersionLength);
        comparisonBytes.CopyTo(crcPart, fixedPart.Length + scannerVersionLength + sizeof(int));
        _crc.Append(crcPart);

        baseHeader = baseHeader with
        {
            IsResumable = true,
            BaseEntryCount = baseEntryCount,
            ScannerVersion = Encoding.UTF8.GetString(scannerVersionBytes),
            NameComparison = ScanIndexFormat.FromWireName(Encoding.UTF8.GetString(comparisonBytes)),
            DataOffset = (int)_stream.Position,
        };

        return baseHeader;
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
}
