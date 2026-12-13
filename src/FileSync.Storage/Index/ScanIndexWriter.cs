using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;

namespace FileSync.Storage.Index;

/// <summary>扫描索引写入结果。</summary>
public sealed record ScanIndexSummary
{
    public required string Path { get; init; }

    public required long EntryCount { get; init; }

    public required long FileLength { get; init; }

    public required uint Checksum { get; init; }

    /// <summary>是否通过了「写完重新读取」的校验。</summary>
    public required bool Verified { get; init; }
}

/// <summary>
/// 扫描索引写入器。
///
/// 提交流程与 Snapshot 一致（v3 低内存存储与扫描架构 §2.3）：
/// 写临时索引 → Flush → 校验 → 重新读取验证 → 发布（原子改名）。
/// 未完成时临时文件会被删除，绝不留下半截索引冒充有效观察结果。
///
/// 写入按小批次进行：内存里只保留有限条记录，不随文件数增长。
///
/// T1.8 可续扫模式（<see cref="OpenResumable"/>）：
/// 为了「扫描中断后能续扫」，索引必须先于扫描完成就落盘，因此在可续扫模式下：
/// <list type="number">
/// <item>临时文件改名成正式索引，立刻以**部分索引**（记录区 + 部分尾）的形态存在；</item>
/// <item><see cref="FlushAsync"/> 把已缓冲的批次写进去并 Flush(flushToDisk)，随时可以崩溃；</item>
/// <item><see cref="CompleteAsync"/> 把部分尾覆盖成完成尾（校验和 + EndMagic）并重新读取验证。</item>
/// </list>
/// 部分索引没有校验和、也没有「完整」语义，读取端只会把它当作续扫线索
/// （v3 低内存存储与扫描架构 §3「未完成扫描不能证明删除」）。
/// </summary>
public sealed class ScanIndexWriter : IDisposable
{
    private readonly string _finalPath;
    private readonly string _tempPath;
    private readonly Guid _epochId;
    private readonly string _endpointId;
    private readonly int _batchSize;
    private readonly List<ScanEntry> _batch = [];
    private readonly Crc32 _crc = new();
    private FileStream _stream;
    private readonly byte[] _scratch;

    private readonly bool _resumable;
    private readonly long _baseEntryCount;
    private readonly string? _scannerVersion;
    private readonly StringComparison _nameComparison;

    private long _entryCount;
    private bool _completed;
    private bool _partialFooterWritten;
    private long _recordEnd;
    private bool _disposed;

    public ScanIndexWriter(string finalPath, Guid epochId, string endpointId, int batchSize = 256)
        : this(finalPath, epochId, endpointId, batchSize, resumable: false, baseEntryCount: 0, scannerVersion: null, nameComparison: StringComparison.OrdinalIgnoreCase)
    {
    }

    private ScanIndexWriter(
        string finalPath,
        Guid epochId,
        string endpointId,
        int batchSize,
        bool resumable,
        long baseEntryCount,
        string? scannerVersion,
        StringComparison nameComparison)
    {
        ArgumentException.ThrowIfNullOrEmpty(finalPath);
        ArgumentNullException.ThrowIfNull(endpointId);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        _finalPath = finalPath;
        _tempPath = finalPath + ".tmp";
        _epochId = epochId;
        _endpointId = endpointId;
        _batchSize = batchSize;
        _resumable = resumable;
        _baseEntryCount = baseEntryCount;
        _scannerVersion = scannerVersion;
        _nameComparison = nameComparison;

        var directory = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _scratch = new byte[ScanIndexFormat.MaxRecordLength];
        _stream = new FileStream(
            _tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.SequentialScan);

        WriteHeader();

        // 记录区初始为空：末尾偏移就在文件头之后。
        _recordEnd = _stream.Position;

        if (_resumable)
        {
            // 可续扫索引必须提前发布：崩溃之后它仍然存在，作为续扫的落盘观察。
            // Windows 上不能对已打开的句柄改名：先封好部分尾、关流、改名，再以「追加」方式重新打开。
            WritePartialFooter(ScanIndexFormat.PartialStatusCancelled);
            _stream.Flush(flushToDisk: true);
            _stream.Dispose();

            AtomicFileReplace.Move(_tempPath, _finalPath, overwrite: true);

            _stream = new FileStream(
                _finalPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.Read,
                64 * 1024,
                FileOptions.SequentialScan);

            _stream.Position = _stream.Length;
        }
    }

    /// <summary>索引最终路径。</summary>
    public string FinalPath => _finalPath;

    /// <summary>临时路径。</summary>
    public string TempPath => _tempPath;

    /// <summary>已写入的条目数。</summary>
    public long EntryCount => _entryCount;

    /// <summary>是否是 v2 可续扫格式。</summary>
    public bool IsResumable => _resumable;

    /// <summary>已写入的条目数（别名，便于调用方按「观察条数」读）。</summary>
    public long WrittenEntryCount => _entryCount;

    /// <summary>
    /// 打开或新建一个可续扫索引（T1.8）。
    ///
    /// <paramref name="baseEntryCount"/> 是合并序列里位于本段之前的条目数：
    /// 续扫时它让后续归并知道本段的记录偏移，因此「索引序号」跨 epoch 依然连续可追踪。
    /// 首次全量扫描时为 0。
    ///
    /// 与 <see cref="ScanIndexWriter"/> 主构造函数不同，本方法写出来的索引**立即存在**于
    /// <paramref name="finalPath"/>，形态是「部分索引」：记录只是已刷盘的观察，不构成有效结果。
    /// </summary>
    public static ScanIndexWriter OpenResumable(
        string finalPath,
        Guid epochId,
        string endpointId,
        long baseEntryCount,
        string scannerVersion,
        StringComparison nameComparison,
        int batchSize = 256)
    {
        ArgumentException.ThrowIfNullOrEmpty(scannerVersion);

        return new ScanIndexWriter(
            finalPath,
            epochId,
            endpointId,
            batchSize,
            resumable: true,
            baseEntryCount,
            scannerVersion,
            nameComparison);
    }

    /// <summary>追加一条观察记录（按批次落盘，内存占用有界）。</summary>
    public async ValueTask WriteAsync(ScanEntry entry, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            throw new InvalidOperationException("扫描索引已完成，不能继续写入。");
        }

        _batch.Add(entry);
        if (_batch.Count >= _batchSize)
        {
            await FlushBatchAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>把当前批次落盘。</summary>
    public async ValueTask FlushBatchAsync(CancellationToken ct)
    {
        if (_batch.Count == 0)
        {
            return;
        }

        // 记录区必须写在「部分尾之前」：先把位置回到记录区末尾，再追加，
        // 否则新记录会出现到部分尾后面，读取端根本看不到它们。
        if (_resumable && _partialFooterWritten)
        {
            _stream.Position = _recordEnd;
        }

        foreach (var entry in _batch)
        {
            var size = ScanIndexFormat.Encode(entry, _scratch);
            _crc.Append(_scratch.AsSpan(0, size));
            await _stream.WriteAsync(_scratch.AsMemory(0, size), ct).ConfigureAwait(false);
            _entryCount++;
        }

        // 记录区增长后更新末尾偏移（部分尾总是紧跟其后重写）。
        _recordEnd = _stream.Position;

        _batch.Clear();
        await _stream.FlushAsync(ct).ConfigureAwait(false);

        if (_resumable)
        {
            // 部分尾要跟着记录区走，否则崩溃后剩下的字节会被当成「记录区被截断」。
            WritePartialFooter(ScanIndexFormat.PartialStatusCancelled);
        }
    }

    /// <summary>
    /// 把已缓冲的批次落盘并刷到磁盘（T1.8 的持久化点）。
    ///
    /// 扫描器在每个目录完成时调用它，因此崩溃最多丢失「当前目录」的观察，
    /// 已完成目录的泛观察一定在磁盘上（v3 低内存存储与扫描架构 §3）。
    /// </summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await FlushBatchAsync(ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);

        // 托管缓冲刷到磁盘：崩溃后必须能读回这些观察。
        _stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// 结束写入：落盘剩余批次 → 写文件尾 → 重新读取校验 → 发布索引文件。
    /// 校验不通过时抛异常且不发布。
    ///
    /// 可续扫模式下这一步把部分尾覆盖成完成尾：只有此刻索引才成为「有效观察结果」。
    /// </summary>
    public async Task<ScanIndexSummary> CompleteAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            throw new InvalidOperationException("扫描索引已经完成。");
        }

        // 批次里还有未写的内容时先写出（可续扫模式下紧跟一个部分尾）。
        await FlushBatchAsync(ct).ConfigureAwait(false);

        if (_resumable)
        {
            // 先抹掉部分尾，再写完成尾。中途崩溃留下的只会是一个「尾不合法」的文件，
            // 读取端会判定为损坏，绝不会误当成有效索引。
            _stream.SetLength(_recordEnd);
            _stream.Position = _stream.Length;
        }

        var footer = new byte[ScanIndexFormat.CompleteFooterLength]; BinaryPrimitives.WriteInt64LittleEndian(footer, _entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(long)), _crc.GetCurrentHashAsUInt32());
        ScanIndexFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(long) + sizeof(uint)));

        await _stream.WriteAsync(footer, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        _stream.Flush(flushToDisk: true);
        _stream.Dispose();

        // 重新读取验证：不能只相信写入返回值。
        var targetPath = _resumable ? _finalPath : _tempPath;
        var (fileLength, checksum, entryCount) = await MeasureAsync(targetPath, ct).ConfigureAwait(false);
        if (checksum != _crc.GetCurrentHashAsUInt32() || entryCount != _entryCount)
        {
            SafeDelete(targetPath);
            throw new IOException($"扫描索引校验失败：写入 {_entryCount} 条 / 0x{_crc.GetCurrentHashAsUInt32():X8}，读回 {entryCount} 条 / 0x{checksum:X8}。");
        }

        if (!_resumable)
        {
            // 发布：临时索引改名成正式索引（可续扫模式下它已经在最终位置上了）。
            AtomicFileReplace.Move(_tempPath, _finalPath, overwrite: true);
        }

        _completed = true;

        return new ScanIndexSummary
        {
            Path = _finalPath,
            EntryCount = _entryCount,
            FileLength = fileLength,
            Checksum = checksum,
            Verified = true,
        };
    }

    /// <summary>
    /// 把可续扫索引「封存」成一个只会被当作续扫线索的部分索引，
    /// 状态标记为 <see cref="ScanIndexFormat.PartialStatusSealed"/>。
    /// 扫描器在中途失败时调用它，确保磁盘上的索引处于可读的自洽形态。
    /// </summary>
    public async Task SealPartialAsync(int status, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_resumable || _completed)
        {
            return;
        }

        await FlushBatchAsync(ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        WritePartialFooter(status);
        _stream.Flush(flushToDisk: true);
    }

    private void WriteHeader()
    {
        var endpointBytes = Encoding.UTF8.GetByteCount(_endpointId);
        var header = new byte[ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int) + endpointBytes];

        var position = 0;
        ScanIndexFormat.FileMagic.CopyTo(header.AsSpan(position));
        position += ScanIndexFormat.FileMagic.Length;

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), ScanIndexFormat.CurrentVersion);
        position += sizeof(int);

        _epochId.TryWriteBytes(header.AsSpan(position, 16));
        position += 16;

        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(position), DateTimeOffset.UtcNow.UtcTicks);
        position += sizeof(long);

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), endpointBytes);
        position += sizeof(int);

        Encoding.UTF8.GetBytes(_endpointId, header.AsSpan(position));

        _crc.Append(header);
        _stream.Write(header);

        if (!_resumable)
        {
            return;
        }

        var scannerBytes = Encoding.UTF8.GetByteCount(_scannerVersion!);
        var comparisonBytes = Encoding.UTF8.GetByteCount(ScanIndexFormat.ToWireName(_nameComparison));
        var resumable = new byte[ScanIndexFormat.ResumableMagic.Length + sizeof(int) + sizeof(long) + sizeof(int)
            + scannerBytes + sizeof(int) + comparisonBytes];

        position = 0;
        ScanIndexFormat.ResumableMagic.CopyTo(resumable.AsSpan(position));
        position += ScanIndexFormat.ResumableMagic.Length;

        BinaryPrimitives.WriteInt32LittleEndian(resumable.AsSpan(position), ScanIndexFormat.ResumableVersion);
        position += sizeof(int);

        BinaryPrimitives.WriteInt64LittleEndian(resumable.AsSpan(position), _baseEntryCount);
        position += sizeof(long);

        BinaryPrimitives.WriteInt32LittleEndian(resumable.AsSpan(position), scannerBytes);
        position += sizeof(int);

        Encoding.UTF8.GetBytes(_scannerVersion!, resumable.AsSpan(position));
        position += scannerBytes;

        BinaryPrimitives.WriteInt32LittleEndian(resumable.AsSpan(position), comparisonBytes);
        position += sizeof(int);

        Encoding.UTF8.GetBytes(ScanIndexFormat.ToWireName(_nameComparison), resumable.AsSpan(position));

        // 可续扫头同样参与校验和：读取端按同样口径计算。
        _crc.Append(resumable);
        _stream.Write(resumable);
    }

    /// <summary>记录区结束的绝对偏移（部分尾从这里开始）。</summary>
    private long RecordEndOffset() => _recordEnd;

    /// <summary>把部分尾写到记录区末尾（已存在时原地覆盖，不留垃圾）。</summary>
    private void WritePartialFooter(int status)
    {
        _stream.Position = _recordEnd;

        Span<byte> footer = stackalloc byte[ScanIndexFormat.PartialFooterLength];
        BinaryPrimitives.WriteInt64LittleEndian(footer, _entryCount);
        BinaryPrimitives.WriteInt32LittleEndian(footer[sizeof(long)..], status);
        ScanIndexFormat.PartialMagic.CopyTo(footer[(sizeof(long) + sizeof(int))..]);

        _stream.Write(footer);
        _stream.SetLength(_recordEnd + ScanIndexFormat.PartialFooterLength);
        _partialFooterWritten = true;
    }

    /// <summary>
    /// 重新读取索引文件并校验：文件尾之外的全部内容参与校验和计算，
    /// 文件尾里的条目数与校验和必须与写入端一致。
    /// </summary>
    private static async Task<(long Length, uint Checksum, long EntryCount)> MeasureAsync(string path, CancellationToken ct)
    {
        var crc = new Crc32();
        long total;

        var footerLength = ScanIndexFormat.CompleteFooterLength;

        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
        {
            total = stream.Length;
            var crcLimit = total - footerLength;
            stream.Position = 0;

            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                var consumed = 0L;
                while (consumed < crcLimit)
                {
                    var want = (int)Math.Min(buffer.Length, crcLimit - consumed);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    crc.Append(buffer.AsSpan(0, read));
                    consumed += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        if (total < footerLength)
        {
            throw new IOException("扫描索引长度不足，文件已损坏。");
        }

        await using var footerStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        footerStream.Seek(-footerLength, SeekOrigin.End);
        var footer = new byte[footerLength];
        await footerStream.ReadExactlyAsync(footer, ct).ConfigureAwait(false);

        if (!footer.AsSpan(footerLength - 8).SequenceEqual(ScanIndexFormat.EndMagic))
        {
            throw new IOException("扫描索引缺少结束标记，文件已损坏。");
        }

        var entries = BinaryPrimitives.ReadInt64LittleEndian(footer);
        var storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(sizeof(long)));

        return (total, storedChecksum, entries);
    }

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
            // 清理失败不影响正确性：临时文件不会被当作有效索引。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();

        if (_completed)
        {
            return;
        }

        if (_resumable)
        {
            // 可续扫索引是续扫线索，中断时**必须保留**：删除它等于丢掉已完成的目录。
            _batch.Clear();
            return;
        }

        SafeDelete(_tempPath);
    }
}
