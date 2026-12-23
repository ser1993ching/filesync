using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Core.Model;
using FileSync.Storage;
using FileSync.Engine.Model;

namespace FileSync.Engine.Plan;

/// <summary>
/// 同步计划的磁盘格式（v3 低内存存储与扫描架构 §4「SyncPlan 持久化到磁盘计划段；
/// 引擎只加载当前执行窗口」）。
///
/// 格式：文件头 → 记录流 → 文件尾（条目数 + CRC-32 + 结束魔数）。
/// 记录自带长度，便于流式读取与「只加载当前执行窗口」。
/// </summary>
public static class PlanFormat
{
    /// <summary>
    /// 计划格式版本。
    ///
    /// v2：回收位置字段从「端点根下的相对路径」改为「回收区命名空间路径」
    /// （<c>&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;</c>）。语义变了就不能静默复用旧计划，
    /// 因此 v1 计划直接拒绝。
    ///
    /// v3：新增两个字段 —— <see cref="SyncPlanItem.RenameCleanup"/>（这条删除是不是「改名清理」）
    /// 与 <see cref="SyncPlanItem.MoveSourcePath"/>（改名搬移的来源路径）。
    /// 两者都直接决定「能不能把「复制 + 删旧」改成「原地搬名」」，
    /// 旧格式读不出来就没法区分「用户主动删的」与「改名留下的旧副本」——
    /// 宁可拒绝旧计划（触发重扫），也不能猜。
    ///
    /// v4：新增 <see cref="SyncPlanItem.MoveSourceIsDirectory"/>（这次搬移是不是整棵目录搬）。
    /// 读不出来就分不清「搬一个文件」与「搬一棵树」，执行层会拿错口径。
    /// </summary>
    public const int CurrentVersion = 5;

    public static ReadOnlySpan<byte> FileMagic => "FSPLN\0\0\0"u8;

    public static ReadOnlySpan<byte> EndMagic => "FSPLNEND"u8;

    public const int MaxRecordLength = 64 * 1024;

    /// <summary>把一条计划项编码进缓冲区，返回写入的字节数。</summary>
    public static int Encode(SyncPlanItem item, Span<byte> buffer)
    {
        ArgumentNullException.ThrowIfNull(item);

        var operationId = Encoding.UTF8.GetByteCount(item.OperationId);
        var taskId = Encoding.UTF8.GetByteCount(item.TaskId);
        var path = Encoding.UTF8.GetByteCount(item.RelativePath.Value);
        var sourceHash = item.ExpectedSourceFingerprint?.Value is { Length: > 0 } sh ? Encoding.UTF8.GetByteCount(sh) : 0;
        var sourceFileId = item.ExpectedSourceFileId is null ? 0 : Encoding.UTF8.GetByteCount(item.ExpectedSourceFileId);
        var targetHash = item.ExpectedTargetFingerprint?.Value is { Length: > 0 } th ? Encoding.UTF8.GetByteCount(th) : 0;
        var targetFileId = item.ExpectedTargetFileId is null ? 0 : Encoding.UTF8.GetByteCount(item.ExpectedTargetFileId);
        var recyclePath = item.RecyclePath is { } recycle ? Encoding.UTF8.GetByteCount(recycle.Value) : 0;
        var alternatePath = Encoding.UTF8.GetByteCount(PathText(item.AlternateTargetPath));
        var moveSourcePath = Encoding.UTF8.GetByteCount(PathText(item.MoveSourcePath));

        var payloadLength = sizeof(int) + operationId
            + sizeof(int) + taskId
            + 16
            + sizeof(byte)
            + sizeof(byte)
            + sizeof(int) + path
            + sizeof(int) + sourceHash
            + sizeof(long)
            + sizeof(int) + sourceFileId
            + sizeof(long)
            + sizeof(long)
            + sizeof(int) + targetHash
            + sizeof(long)
            + sizeof(int) + targetFileId
            + sizeof(byte)
            + sizeof(int) + recyclePath
            + sizeof(int) + alternatePath
            + sizeof(byte)
            + sizeof(int) + moveSourcePath
            + sizeof(byte)
            + sizeof(byte);

        if (buffer.Length < payloadLength + sizeof(int))
        {
            throw new ArgumentException("缓冲区太小，无法容纳计划项。", nameof(buffer));
        }

        var position = 0;
        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], payloadLength);
        position += sizeof(int);

        position = WriteString(buffer, position, item.OperationId);
        position = WriteString(buffer, position, item.TaskId);
        item.ScanEpochId.TryWriteBytes(buffer[position..]);
        position += 16;
        buffer[position++] = (byte)item.Action;
        buffer[position++] = (byte)item.Direction;
        position = WriteString(buffer, position, item.RelativePath.Value);
        position = WriteString(buffer, position, item.ExpectedSourceFingerprint?.Value);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[position..], item.ExpectedSourceFingerprint?.Length ?? 0);
        position += sizeof(long);
        position = WriteString(buffer, position, item.ExpectedSourceFileId);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[position..], SourceMtimeTicks(item.ExpectedSourceLastWriteTimeUtc));
        position += sizeof(long);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[position..], item.ExpectedLength);
        position += sizeof(long);
        position = WriteString(buffer, position, item.ExpectedTargetFingerprint?.Value);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[position..], item.ExpectedTargetFingerprint?.Length ?? 0);
        position += sizeof(long);
        position = WriteString(buffer, position, item.ExpectedTargetFileId);
        buffer[position++] = item.TargetExpectedToExist ? (byte)1 : (byte)0;
        position = WriteString(buffer, position, item.RecyclePath?.Value);
        position = WriteString(buffer, position, PathText(item.AlternateTargetPath));
        buffer[position++] = (byte)item.RetryClass;
        position = WriteString(buffer, position, PathText(item.MoveSourcePath));
        buffer[position++] = item.RenameCleanup ? (byte)1 : (byte)0;
        buffer[position++] = item.MoveSourceIsDirectory ? (byte)1 : (byte)0;

        return position;
    }

    /// <summary>解码一条计划项，返回消费的字节数。</summary>
    public static int Decode(ReadOnlySpan<byte> buffer, out SyncPlanItem item)
    {
        item = null!;

        if (buffer.Length < sizeof(int))
        {
            throw new InvalidDataException("计划项长度不足。");
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        if (payloadLength < 0 || payloadLength > MaxRecordLength || buffer.Length < payloadLength + sizeof(int))
        {
            throw new InvalidDataException($"计划项长度非法：{payloadLength}。");
        }

        var position = sizeof(int);
        var end = position + payloadLength;

        var operationId = ReadString(buffer, ref position, end);
        var taskId = ReadString(buffer, ref position, end);
        if (string.IsNullOrWhiteSpace(operationId) || string.IsNullOrWhiteSpace(taskId))
        {
            throw new InvalidDataException("计划项必须包含非空 OperationId 和 TaskId。");
        }

        EnsureAvailable(position, end, 16);
        var epochBytes = buffer.Slice(position, 16);
        position += 16;
        var epochId = new Guid(epochBytes);

        EnsureAvailable(position, end, sizeof(byte) * 2);
        var action = (SyncAction)buffer[position++];
        var direction = (PlanDirection)buffer[position++];

        var path = ReadString(buffer, ref position, end);
        var sourceHash = ReadString(buffer, ref position, end);
        EnsureAvailable(position, end, sizeof(long));
        var sourceHashLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(position, sizeof(long)));
        position += sizeof(long);
        var sourceFileId = ReadString(buffer, ref position, end);
        EnsureAvailable(position, end, sizeof(long));
        var sourceMtimeTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(position, sizeof(long)));
        position += sizeof(long);
        EnsureAvailable(position, end, sizeof(long));
        var expectedLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(position, sizeof(long)));
        position += sizeof(long);
        var targetHash = ReadString(buffer, ref position, end);
        EnsureAvailable(position, end, sizeof(long));
        var targetHashLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(position, sizeof(long)));
        position += sizeof(long);
        var targetFileId = ReadString(buffer, ref position, end);
        EnsureAvailable(position, end, sizeof(byte));
        var targetExistsByte = buffer[position++];
        if (targetExistsByte is not (0 or 1))
        {
            throw new InvalidDataException($"计划项目标存在标记无效：{targetExistsByte}。");
        }

        var targetExists = targetExistsByte == 1;
        var recycleText = ReadString(buffer, ref position, end);
        var alternatePath = ReadString(buffer, ref position, end);
        EnsureAvailable(position, end, sizeof(byte));
        var retryClass = (RetryClass)buffer[position++];
        var moveSourceText = ReadString(buffer, ref position, end);
        EnsureAvailable(position, end, sizeof(byte));
        var renameCleanupByte = buffer[position++];
        if (renameCleanupByte is not (0 or 1))
        {
            throw new InvalidDataException($"计划项改名清理标记无效：{renameCleanupByte}。");
        }

        EnsureAvailable(position, end, sizeof(byte));
        var moveSourceIsDirectoryByte = buffer[position++];
        if (moveSourceIsDirectoryByte is not (0 or 1))
        {
            throw new InvalidDataException($"计划项目录搬移标记无效：{moveSourceIsDirectoryByte}。");
        }

        if (position != end)
        {
            throw new InvalidDataException($"计划项包含未识别的尾随数据：{end - position} 字节。");
        }

        if (!Enum.IsDefined(typeof(SyncAction), action))
        {
            throw new InvalidDataException($"计划项动作值无效：{(byte)action}。");
        }

        if (!Enum.IsDefined(typeof(PlanDirection), direction))
        {
            throw new InvalidDataException($"计划项方向值无效：{(byte)direction}。");
        }

        if (!Enum.IsDefined(typeof(RetryClass), retryClass))
        {
            throw new InvalidDataException($"计划项重试分类值无效：{(byte)retryClass}。");
        }

        if (!RelativePath.TryCreate(path, out var relativePath))
        {
            throw new InvalidDataException($"计划项包含非法相对路径：{path}");
        }

        RecyclePath? recyclePath = null;
        if (recycleText.Length > 0)
        {
            if (!RecyclePath.TryParse(recycleText, out var parsedRecycle))
            {
                throw new InvalidDataException($"计划项包含非法回收区路径：{recycleText}");
            }

            recyclePath = parsedRecycle;
        }

        RelativePath? moveSourcePath = null;
        if (moveSourceText.Length > 0)
        {
            if (!RelativePath.TryCreate(moveSourceText, out var parsedMoveSource))
            {
                throw new InvalidDataException($"计划项包含非法改名来源路径：{moveSourceText}");
            }

            moveSourcePath = parsedMoveSource;
        }

        item = new SyncPlanItem
        {
            OperationId = operationId,
            TaskId = taskId,
            ScanEpochId = epochId,
            Action = action,
            Direction = direction,
            RelativePath = relativePath,
            ExpectedSourceFingerprint = sourceHash.Length > 0
                ? new ContentFingerprint { Kind = FingerprintKind.Full, Value = sourceHash, Length = sourceHashLength }
                : null,
            ExpectedSourceFileId = sourceFileId,
            ExpectedSourceLastWriteTimeUtc = sourceMtimeTicks == MissingMtimeTicks
                ? null
                : new DateTimeOffset(sourceMtimeTicks, TimeSpan.Zero),
            ExpectedLength = expectedLength,
            ExpectedTargetFingerprint = targetHash.Length > 0
                ? new ContentFingerprint { Kind = FingerprintKind.Full, Value = targetHash, Length = targetHashLength }
                : null,
            ExpectedTargetFileId = targetFileId,
            TargetExpectedToExist = targetExists,
            RecyclePath = recyclePath,
            AlternateTargetPath = alternatePath.Length > 0 ? RelativePath.Parse(alternatePath) : null,
            RetryClass = retryClass,
            RenameCleanup = renameCleanupByte == 1,
            MoveSourcePath = moveSourcePath,
            MoveSourceIsDirectory = moveSourceIsDirectoryByte == 1,
        };

        return position;
    }

    private static int WriteString(Span<byte> buffer, int position, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], 0);
            return position + sizeof(int);
        }

        var length = Encoding.UTF8.GetByteCount(value);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], length);
        position += sizeof(int);
        Encoding.UTF8.GetBytes(value, buffer[position..]);
        return position + length;
    }

    private static string ReadString(ReadOnlySpan<byte> buffer, ref int position, int end)
    {
        EnsureAvailable(position, end, sizeof(int));
        var length = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(position, sizeof(int)));
        position += sizeof(int);

        if (length < 0 || length > end - position)
        {
            throw new InvalidDataException("计划项字符串段非法。");
        }

        var value = Encoding.UTF8.GetString(buffer.Slice(position, length));
        position += length;
        return value;
    }

    private static void EnsureAvailable(int position, int end, int requiredLength)
    {
        if (requiredLength < 0 || position < 0 || position > end - requiredLength)
        {
            throw new InvalidDataException("计划项记录字段被截断。");
        }
    }

    /// <summary>编码一条计划项所需的最大字节数（含长度前缀）。</summary>
    public static int MaxEncodedSize(SyncPlanItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var total = sizeof(int) + sizeof(int) + sizeof(int) + 16 + sizeof(byte) + sizeof(byte)
            + sizeof(long) + sizeof(byte) + sizeof(byte);

        total += sizeof(int) + Encoding.UTF8.GetByteCount(item.OperationId);
        total += sizeof(int) + Encoding.UTF8.GetByteCount(item.TaskId);
        total += sizeof(int) + Encoding.UTF8.GetByteCount(item.RelativePath.Value);
        total += sizeof(int) + (item.ExpectedSourceFingerprint?.Value is { Length: > 0 } sh ? Encoding.UTF8.GetByteCount(sh) : 0);
        total += sizeof(long);
        total += sizeof(int) + (item.ExpectedSourceFileId is null ? 0 : Encoding.UTF8.GetByteCount(item.ExpectedSourceFileId));
        total += sizeof(long);
        total += sizeof(int) + (item.ExpectedTargetFingerprint?.Value is { Length: > 0 } th ? Encoding.UTF8.GetByteCount(th) : 0);
        total += sizeof(long);
        total += sizeof(int) + (item.ExpectedTargetFileId is null ? 0 : Encoding.UTF8.GetByteCount(item.ExpectedTargetFileId));
        total += sizeof(int) + (item.RecyclePath is { } recycle ? Encoding.UTF8.GetByteCount(recycle.Value) : 0);
        total += sizeof(int) + Encoding.UTF8.GetByteCount(PathText(item.AlternateTargetPath));
        total += sizeof(int) + Encoding.UTF8.GetByteCount(PathText(item.MoveSourcePath));

        return total;
    }

    /// <summary>可空相对路径的文本表示（空串表示无）。</summary>
    private static string PathText(RelativePath? path) => path.HasValue ? path.Value.Value : string.Empty;

    /// <summary>「源端修改时间不存在」的哨兵值（<see cref="long.MinValue"/>）。</summary>
    private const long MissingMtimeTicks = long.MinValue;

    /// <summary>把可空的修改时间编码成 ticks（不存在时用哨兵值）。</summary>
    private static long SourceMtimeTicks(DateTimeOffset? value) => value?.UtcTicks ?? MissingMtimeTicks;
}

/// <summary>计划文件头。</summary>
public sealed record PlanHeader
{
    public required string PlanId { get; init; }

    public required string TaskId { get; init; }

    public required Guid ScanEpochId { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>计划写入结果。</summary>
public sealed record PlanWriteSummary
{
    public required string Path { get; init; }

    public required int ItemCount { get; init; }

    public required bool Verified { get; init; }
}

/// <summary>
/// 计划文件读写。写入按小批次进行（内存占用有界），
/// 写完重新读取校验后才改名发布；未完成时临时文件被删除。
/// </summary>
public sealed class PlanWriter : IDisposable
{
    private const int FooterLength = sizeof(int) + sizeof(uint) + 8;

    private readonly string _finalPath;
    private readonly string _tempPath;
    private readonly FileStream _stream;
    private readonly Crc32 _crc = new();
    private readonly byte[] _scratch = new byte[PlanFormat.MaxRecordLength + sizeof(int)];
    private readonly List<SyncPlanItem> _batch = [];

    private int _itemCount;
    private bool _completed;
    private bool _disposed;

    public PlanWriter(string finalPath, PlanHeader header, int batchSize = 128)
    {
        ArgumentException.ThrowIfNullOrEmpty(finalPath);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        _finalPath = finalPath;
        _tempPath = finalPath + ".tmp";
        BatchSize = batchSize;

        var directory = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        WriteHeader(header);
    }

    public int BatchSize { get; }

    public string FinalPath => _finalPath;

    public int ItemCount => _itemCount;

    /// <summary>追加一条计划项。</summary>
    public async ValueTask WriteAsync(SyncPlanItem item, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _batch.Add(item);
        if (_batch.Count >= BatchSize)
        {
            await FlushBatchAsync(ct).ConfigureAwait(false);
        }
    }

    private async ValueTask FlushBatchAsync(CancellationToken ct)
    {
        foreach (var item in _batch)
        {
            var size = PlanFormat.Encode(item, _scratch);
            _crc.Append(_scratch.AsSpan(0, size));
            await _stream.WriteAsync(_scratch.AsMemory(0, size), ct).ConfigureAwait(false);
            _itemCount++;
        }

        _batch.Clear();
    }

    /// <summary>结束写入：落盘 → 写文件尾 → 重新读取校验 → 发布。</summary>
    public async Task<PlanWriteSummary> CompleteAsync(CancellationToken ct)
    {
        await FlushBatchAsync(ct).ConfigureAwait(false);

        var footer = new byte[FooterLength];
        BinaryPrimitives.WriteInt32LittleEndian(footer, _itemCount);
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(int)), _crc.GetCurrentHashAsUInt32());
        PlanFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(int) + sizeof(uint)));

        await _stream.WriteAsync(footer, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        _stream.Flush(flushToDisk: true);
        _stream.Dispose();

        var stored = await MeasureAsync(_tempPath, ct).ConfigureAwait(false);
        if (stored.Checksum != _crc.GetCurrentHashAsUInt32() || stored.ItemCount != _itemCount)
        {
            SafeDelete(_tempPath);
            throw new IOException($"同步计划校验失败：写入 {_itemCount} 条，读回 {stored.ItemCount} 条。");
        }

        // 同时通过正式读取器完整重放一次，验证记录边界、字段结构与文件尾条目数。
        try
        {
            using var reader = PlanReader.Open(_tempPath);
            await foreach (var _ in reader.ReadItemsAsync(ct).ConfigureAwait(false))
            {
            }

            if (!reader.IsVerified || reader.ItemCount != _itemCount)
            {
                throw new IOException($"同步计划回读条目数不匹配：写入 {_itemCount} 条，读回 {reader.ItemCount} 条。");
            }
        }
        catch
        {
            SafeDelete(_tempPath);
            throw;
        }

        await AtomicFileReplace.MoveAsync(_tempPath, _finalPath, overwrite: true, ct).ConfigureAwait(false);
        _completed = true;

        return new PlanWriteSummary
        {
            Path = _finalPath,
            ItemCount = _itemCount,
            Verified = true,
        };
    }

    private void WriteHeader(PlanHeader header)
    {
        var planId = Encoding.UTF8.GetByteCount(header.PlanId);
        var taskId = Encoding.UTF8.GetByteCount(header.TaskId);

        var bytes = new byte[PlanFormat.FileMagic.Length + sizeof(int) + sizeof(int) + planId + sizeof(int) + taskId + 16 + sizeof(long)];
        var position = 0;

        PlanFormat.FileMagic.CopyTo(bytes.AsSpan(position));
        position += PlanFormat.FileMagic.Length;

        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(position), PlanFormat.CurrentVersion);
        position += sizeof(int);

        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(position), planId);
        position += sizeof(int);
        Encoding.UTF8.GetBytes(header.PlanId, bytes.AsSpan(position));
        position += planId;

        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(position), taskId);
        position += sizeof(int);
        Encoding.UTF8.GetBytes(header.TaskId, bytes.AsSpan(position));
        position += taskId;

        header.ScanEpochId.TryWriteBytes(bytes.AsSpan(position));
        position += 16;

        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(position), header.CreatedAtUtc.UtcTicks);

        _crc.Append(bytes);
        _stream.Write(bytes);
    }

    private static async Task<(int ItemCount, uint Checksum)> MeasureAsync(string path, CancellationToken ct)
    {
        var crc = new Crc32();
        int itemCount;

        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
        {
            var length = stream.Length;
            var limit = length - FooterLength;
            stream.Position = 0;

            var buffer = new byte[64 * 1024];
            var consumed = 0L;
            while (consumed < limit)
            {
                var want = (int)Math.Min(buffer.Length, limit - consumed);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                crc.Append(buffer.AsSpan(0, read));
                consumed += read;
            }
        }

        await using var footerStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        footerStream.Seek(-FooterLength, SeekOrigin.End);
        var footer = new byte[FooterLength];
        await footerStream.ReadExactlyAsync(footer, ct).ConfigureAwait(false);

        if (!footer.AsSpan(sizeof(int) + sizeof(uint)).SequenceEqual(PlanFormat.EndMagic))
        {
            throw new IOException("同步计划缺少结束标记，文件已损坏。");
        }

        itemCount = BinaryPrimitives.ReadInt32LittleEndian(footer);
        var stored = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(sizeof(int)));
        var computed = crc.GetCurrentHashAsUInt32();

        if (stored != computed)
        {
            throw new IOException(
                $"同步计划回读校验失败：文件尾 CRC 为 0x{stored:X8}，实际内容 CRC 为 0x{computed:X8}。");
        }

        return (itemCount, computed);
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

/// <summary>计划文件读取器：流式读取计划项，校验和与写入端一致。</summary>
public sealed class PlanReader : IDisposable
{
    private const int FooterLength = sizeof(int) + sizeof(uint) + 8;

    private readonly FileStream _stream;
    private readonly byte[] _buffer = new byte[PlanFormat.MaxRecordLength + sizeof(int)];
    private readonly Crc32 _crc = new();
    private int _readItemCount;
    private bool _disposed;

    private PlanReader(FileStream stream)
    {
        _stream = stream;
    }

    public PlanHeader Header { get; private set; } = null!;

    public int ItemCount { get; private set; }

    public bool IsVerified { get; private set; }

    public static PlanReader Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        try
        {
            var reader = new PlanReader(stream);
            reader.Header = reader.ReadHeader();
            return reader;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>流式读取全部计划项。</summary>
    public async IAsyncEnumerable<SyncPlanItem> ReadItemsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            var remaining = _stream.Length - _stream.Position;
            if (remaining == FooterLength)
            {
                var footer = new byte[FooterLength];
                await _stream.ReadExactlyAsync(footer, ct).ConfigureAwait(false);

                if (!footer.AsSpan(sizeof(int) + sizeof(uint)).SequenceEqual(PlanFormat.EndMagic))
                {
                    throw new InvalidDataException("同步计划缺少结束标记，文件已损坏。");
                }

                var stored = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(sizeof(int)));
                var computed = _crc.GetCurrentHashAsUInt32();
                if (stored != computed)
                {
                    throw new InvalidDataException($"同步计划校验和不匹配：写入 0x{stored:X8}，读回 0x{computed:X8}。");
                }

                var storedItemCount = BinaryPrimitives.ReadInt32LittleEndian(footer);
                if (storedItemCount != _readItemCount)
                {
                    throw new InvalidDataException(
                        $"同步计划条目数不匹配：文件尾声明 {storedItemCount} 条，实际读取 {_readItemCount} 条。");
                }

                ItemCount = storedItemCount;
                IsVerified = true;
                yield break;
            }

            if (remaining < FooterLength)
            {
                throw new InvalidDataException("同步计划被截断，文件已损坏。");
            }

            var lengthBuffer = new byte[sizeof(int)];
            await _stream.ReadExactlyAsync(lengthBuffer, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);

            if (length < 0 || length > PlanFormat.MaxRecordLength)
            {
                throw new InvalidDataException($"同步计划记录长度非法：{length}。");
            }

            var total = sizeof(int) + length;
            lengthBuffer.CopyTo(_buffer, 0);
            await _stream.ReadExactlyAsync(_buffer.AsMemory(sizeof(int), length), ct).ConfigureAwait(false);
            _crc.Append(_buffer.AsSpan(0, total));

            PlanFormat.Decode(_buffer.AsSpan(0, total), out var item);
            _readItemCount++;
            yield return item;
        }
    }

    /// <summary>读取文件头（参与校验和计算，口径与写入端一致）。</summary>
    private PlanHeader ReadHeader()
    {
        var bytes = new List<byte>();

        void Append(ReadOnlySpan<byte> chunk)
        {
            foreach (var value in chunk)
            {
                bytes.Add(value);
            }
        }

        var magic = new byte[PlanFormat.FileMagic.Length];
        _stream.ReadExactly(magic);
        Append(magic);

        if (!magic.AsSpan().SequenceEqual(PlanFormat.FileMagic))
        {
            throw new InvalidDataException("同步计划魔数不匹配。");
        }

        var versionBuffer = new byte[sizeof(int)];
        _stream.ReadExactly(versionBuffer);
        Append(versionBuffer);
        var version = BinaryPrimitives.ReadInt32LittleEndian(versionBuffer);

        if (version > PlanFormat.CurrentVersion)
        {
            throw new NotSupportedException($"同步计划版本 {version} 高于当前支持的 {PlanFormat.CurrentVersion}。");
        }

        if (version < PlanFormat.CurrentVersion)
        {
            throw new InvalidDataException($"同步计划版本 {version} 已不受支持；当前版本为 {PlanFormat.CurrentVersion}。");
        }

        var planId = ReadString(bytes);
        var taskId = ReadString(bytes);

        var epochBuffer = new byte[16];
        _stream.ReadExactly(epochBuffer);
        Append(epochBuffer);

        var ticksBuffer = new byte[sizeof(long)];
        _stream.ReadExactly(ticksBuffer);
        Append(ticksBuffer);

        _crc.Append(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes));

        return new PlanHeader
        {
            PlanId = planId,
            TaskId = taskId,
            ScanEpochId = new Guid(epochBuffer),
            CreatedAtUtc = new DateTimeOffset(BinaryPrimitives.ReadInt64LittleEndian(ticksBuffer), TimeSpan.Zero),
        };
    }

    private string ReadString(List<byte> accumulator)
    {
        var lengthBuffer = new byte[sizeof(int)];
        _stream.ReadExactly(lengthBuffer);
        accumulator.AddRange(lengthBuffer);

        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);

        if (length < 0 || length > PlanFormat.MaxRecordLength)
        {
            throw new InvalidDataException("同步计划字符串长度非法。");
        }

        var bytes = new byte[length];
        _stream.ReadExactly(bytes);
        accumulator.AddRange(bytes);
        return Encoding.UTF8.GetString(bytes);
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
