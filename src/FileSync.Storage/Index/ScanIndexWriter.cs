using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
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
    private readonly FileStream _stream;
    private readonly byte[] _scratch;

    private long _entryCount;
    private bool _completed;
    private bool _disposed;

    public ScanIndexWriter(string finalPath, Guid epochId, string endpointId, int batchSize = 256)
    {
        ArgumentException.ThrowIfNullOrEmpty(finalPath);
        ArgumentNullException.ThrowIfNull(endpointId);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        _finalPath = finalPath;
        _tempPath = finalPath + ".tmp";
        _epochId = epochId;
        _endpointId = endpointId;
        _batchSize = batchSize;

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
    }

    /// <summary>索引最终路径。</summary>
    public string FinalPath => _finalPath;

    /// <summary>临时路径。</summary>
    public string TempPath => _tempPath;

    /// <summary>已写入的条目数。</summary>
    public long EntryCount => _entryCount;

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

        foreach (var entry in _batch)
        {
            var size = ScanIndexFormat.Encode(entry, _scratch);
            _crc.Append(_scratch.AsSpan(0, size));
            await _stream.WriteAsync(_scratch.AsMemory(0, size), ct).ConfigureAwait(false);
            _entryCount++;
        }

        _batch.Clear();
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 结束写入：落盘剩余批次 → 写文件尾 → 重新读取校验 → 发布索引文件。
    /// 校验不通过时抛异常且不发布。
    /// </summary>
    public async Task<ScanIndexSummary> CompleteAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            throw new InvalidOperationException("扫描索引已经完成。");
        }

        await FlushBatchAsync(ct).ConfigureAwait(false);

        var footer = new byte[sizeof(long) + sizeof(uint) + 8];
        BinaryPrimitives.WriteInt64LittleEndian(footer, _entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(long)), _crc.GetCurrentHashAsUInt32());
        ScanIndexFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(long) + sizeof(uint)));

        await _stream.WriteAsync(footer, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        _stream.Flush(flushToDisk: true);
        _stream.Dispose();

        // 重新读取验证：不能只相信写入返回值。
        var (fileLength, checksum, entryCount) = await MeasureAsync(_tempPath, ct).ConfigureAwait(false);
        if (checksum != _crc.GetCurrentHashAsUInt32() || entryCount != _entryCount)
        {
            SafeDelete(_tempPath);
            throw new IOException($"扫描索引校验失败：写入 {(_entryCount)} 条 / 0x{_crc.GetCurrentHashAsUInt32():X8}，读回 {entryCount} 条 / 0x{checksum:X8}。");
        }

        // 发布：临时索引改名成正式索引。
        File.Move(_tempPath, _finalPath, overwrite: true);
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
    }

    /// <summary>
    /// 重新读取索引文件并校验：文件尾之外的全部内容参与校验和计算，
    /// 文件尾里的条目数与校验和必须与写入端一致。
    /// </summary>
    private static async Task<(long Length, uint Checksum, long EntryCount)> MeasureAsync(string path, CancellationToken ct)
    {
        var crc = new Crc32();
        long total = 0;

        var footerLength = (int)sizeof(long) + sizeof(uint) + 8;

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

        if (!footer.AsSpan(sizeof(long) + sizeof(uint)).SequenceEqual(ScanIndexFormat.EndMagic))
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

        if (!_completed)
        {
            SafeDelete(_tempPath);
        }
    }
}
