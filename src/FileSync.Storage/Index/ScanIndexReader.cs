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
}

/// <summary>
/// 扫描索引读取器。流式读取，记录逐条产出，绝不把全量条目装进内存。
///
/// 读到文件尾时校验校验和：校验不通过即抛异常，索引不得被当作有效观察结果使用。
/// </summary>
public sealed class ScanIndexReader : IDisposable
{
    private const int FooterLength = sizeof(long) + sizeof(uint) + 8;

    private readonly FileStream _stream;
    private readonly bool _requireOrdered;
    private readonly StringComparison _nameComparison;
    private readonly Crc32 _crc = new();
    private readonly byte[] _buffer = new byte[ScanIndexFormat.MaxRecordLength];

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

    /// <summary>文件尾记录的条目数（完整读取后有效）。</summary>
    public long FooterEntryCount { get; private set; }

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
    /// </summary>
    public async IAsyncEnumerable<ScanEntry> ReadEntriesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var previousPath = (RelativePath?)null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = _stream.Length - _stream.Position;
            if (remaining == FooterLength)
            {
                var footer = new byte[FooterLength];
                await _stream.ReadExactlyAsync(footer, ct).ConfigureAwait(false);

                if (!footer.AsSpan(sizeof(long) + sizeof(uint)).SequenceEqual(ScanIndexFormat.EndMagic))
                {
                    throw new InvalidDataException("扫描索引缺少结束标记，文件已损坏。");
                }

                var storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(sizeof(long)));
                var computed = _crc.GetCurrentHashAsUInt32();
                if (storedChecksum != computed)
                {
                    throw new InvalidDataException($"扫描索引校验和不匹配：写入 0x{storedChecksum:X8}，读回 0x{computed:X8}。");
                }

                FooterEntryCount = BinaryPrimitives.ReadInt64LittleEndian(footer);
                IsVerified = true;
                yield break;
            }

            if (remaining < FooterLength)
            {
                throw new InvalidDataException("扫描索引被截断，文件已损坏。");
            }

            var lengthBuffer = new byte[sizeof(int)];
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

            if (_requireOrdered && previousPath is not null
                && PathOrder.Compare(previousPath.Value, entry.Path, _nameComparison) >= 0)
            {
                throw new InvalidDataException($"扫描索引未按前序遍历序排列：{previousPath.Value} → {entry.Path}。");
            }

            previousPath = entry.Path;
            yield return entry;
        }
    }

    /// <summary>
    /// 读取文件头。文件头同样参与校验和计算（写入端按同样口径计算）。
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

        return new ScanIndexHeader
        {
            EpochId = epoch,
            EndpointId = Encoding.UTF8.GetString(endpointBytes),
            CreatedAtUtc = new DateTimeOffset(ticks, TimeSpan.Zero),
            Version = version,
        };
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
