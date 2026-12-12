using System.Buffers.Binary;
using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;

namespace FileSync.Storage.Index;

/// <summary>
/// 扫描索引的磁盘格式。
///
/// 索引是有序段（v3 低内存存储与扫描架构 §2.3「索引采用磁盘有序段……第一版优先实现简单可验证的有序段」）：
/// 文件头 → 记录流 → 文件尾。记录按前序遍历序排列，因此「某目录的全部子项」是连续区间，
/// 两侧端点的索引可以直接做 merge-walk。
///
/// 记录格式（每条记录自带长度，便于流式读取与外部归并）：
/// <code>
/// int32  recordLength   （其后负载字节数）
///   int32  pathByteCount
///   bytes  path          (UTF-8)
///   byte   kind
///   byte   flags         (bit0 = 墓碑)
///   int64  length
///   int64  lastWriteUtcTicks
///   int32  attributes
///   int32  fileIdByteCount
///   bytes  fileId        (UTF-8)
///   int32  hashByteCount
///   bytes  fullHash      (UTF-8, 十六进制)
///   int32  operationIdByteCount
///   bytes  operationId   (UTF-8)
/// </code>
/// </summary>
/// </summary>
public static class ScanIndexFormat
{
    /// <summary>当前格式版本。</summary>
    public const int CurrentVersion = 1;

    /// <summary>文件头魔数（8 字节）。</summary>
    public static ReadOnlySpan<byte> FileMagic => "FSIDX\0\0\0"u8;

    /// <summary>文件尾魔数（8 字节）。</summary>
    public static ReadOnlySpan<byte> EndMagic => "FSIDXEND"u8;

    /// <summary>单条记录的最大长度上限，防止损坏文件引发巨量分配。</summary>
    public const int MaxRecordLength = 64 * 1024;

    /// <summary>记录标志位：墓碑（已确认删除的基线记录）。</summary>
    public const byte TombstoneFlag = 1;

    /// <summary>把一条记录编码进缓冲区，返回写入的字节数。</summary>
    public static int Encode(ScanEntry entry, Span<byte> buffer)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var pathBytes = Encoding.UTF8.GetByteCount(entry.Path.Value);
        var fileIdBytes = entry.FileId is null ? 0 : Encoding.UTF8.GetByteCount(entry.FileId);
        var hashBytes = entry.FullHash is null ? 0 : Encoding.UTF8.GetByteCount(entry.FullHash);
        var operationIdBytes = entry.LastOperationId is null ? 0 : Encoding.UTF8.GetByteCount(entry.LastOperationId);

        var payloadLength = sizeof(int) + pathBytes
            + sizeof(byte)
            + sizeof(byte)
            + sizeof(long)
            + sizeof(long)
            + sizeof(int)
            + sizeof(int) + fileIdBytes
            + sizeof(int) + hashBytes
            + sizeof(int) + operationIdBytes;

        if (buffer.Length < payloadLength + sizeof(int))
        {
            throw new ArgumentException("缓冲区太小，无法容纳扫描记录。", nameof(buffer));
        }

        var position = 0;
        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], payloadLength);
        position += sizeof(int);

        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], pathBytes);
        position += sizeof(int);

        Encoding.UTF8.GetBytes(entry.Path.Value, buffer[position..]);
        position += pathBytes;

        buffer[position++] = (byte)entry.Kind;
        buffer[position++] = entry.IsTombstone ? (byte)TombstoneFlag : (byte)0;

        BinaryPrimitives.WriteInt64LittleEndian(buffer[position..], entry.Length);
        position += sizeof(long);

        BinaryPrimitives.WriteInt64LittleEndian(buffer[position..], entry.LastWriteTimeUtc.UtcTicks);
        position += sizeof(long);

        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], (int)entry.Attributes);
        position += sizeof(int);

        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], fileIdBytes);
        position += sizeof(int);
        if (fileIdBytes > 0)
        {
            Encoding.UTF8.GetBytes(entry.FileId!, buffer[position..]);
            position += fileIdBytes;
        }

        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], hashBytes);
        position += sizeof(int);
        if (hashBytes > 0)
        {
            Encoding.UTF8.GetBytes(entry.FullHash!, buffer[position..]);
            position += hashBytes;
        }

        BinaryPrimitives.WriteInt32LittleEndian(buffer[position..], operationIdBytes);
        position += sizeof(int);
        if (operationIdBytes > 0)
        {
            Encoding.UTF8.GetBytes(entry.LastOperationId!, buffer[position..]);
            position += operationIdBytes;
        }

        return position;
    }

    /// <summary>解码一条记录，返回消费的字节数。</summary>
    public static int Decode(ReadOnlySpan<byte> buffer, out ScanEntry entry)
    {
        entry = null!;

        if (buffer.Length < sizeof(int))
        {
            throw new InvalidDataException("扫描记录长度不足。");
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        if (payloadLength < 0 || payloadLength > MaxRecordLength || buffer.Length < payloadLength + sizeof(int))
        {
            throw new InvalidDataException($"扫描记录长度非法：{payloadLength}。");
        }

        var position = sizeof(int);
        var end = position + payloadLength;

        var pathLength = BinaryPrimitives.ReadInt32LittleEndian(buffer[position..]);
        position += sizeof(int);
        if (pathLength < 0 || position + pathLength > end)
        {
            throw new InvalidDataException("扫描记录的路径段非法。");
        }

        var path = Encoding.UTF8.GetString(buffer.Slice(position, pathLength));
        position += pathLength;

        var kind = (EntryKind)buffer[position++];

        var flags = buffer[position++];

        var length = BinaryPrimitives.ReadInt64LittleEndian(buffer[position..]);
        position += sizeof(long);

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer[position..]);
        position += sizeof(long);

        var attributes = (FileAttributes)BinaryPrimitives.ReadInt32LittleEndian(buffer[position..]);
        position += sizeof(int);

        var fileIdLength = BinaryPrimitives.ReadInt32LittleEndian(buffer[position..]);
        position += sizeof(int);
        string? fileId = null;
        if (fileIdLength > 0)
        {
            if (position + fileIdLength > end)
            {
                throw new InvalidDataException("扫描记录的文件身份段非法。");
            }

            fileId = Encoding.UTF8.GetString(buffer.Slice(position, fileIdLength));
            position += fileIdLength;
        }

        var hashLength = BinaryPrimitives.ReadInt32LittleEndian(buffer[position..]);
        position += sizeof(int);
        string? hash = null;
        if (hashLength > 0)
        {
            if (position + hashLength > end)
            {
                throw new InvalidDataException("扫描记录的摘要段非法。");
            }

            hash = Encoding.UTF8.GetString(buffer.Slice(position, hashLength));
            position += hashLength;
        }

        var operationIdLength = BinaryPrimitives.ReadInt32LittleEndian(buffer[position..]);
        position += sizeof(int);
        string? operationId = null;
        if (operationIdLength > 0)
        {
            if (position + operationIdLength > end)
            {
                throw new InvalidDataException("扫描记录的操作标识段非法。");
            }

            operationId = Encoding.UTF8.GetString(buffer.Slice(position, operationIdLength));
            position += operationIdLength;
        }

        if (!RelativePath.TryCreate(path, out var relativePath))
        {
            throw new InvalidDataException($"扫描记录包含非法相对路径：{path}");
        }

        entry = new ScanEntry
        {
            Path = relativePath,
            Kind = kind,
            Length = length,
            LastWriteTimeUtc = new DateTimeOffset(ticks, TimeSpan.Zero),
            Attributes = attributes,
            FileId = fileId,
            FullHash = hash,
            IsTombstone = (flags & TombstoneFlag) != 0,
            LastOperationId = operationId,
        };

        return position;
    }

    /// <summary>编码一条记录所需的最大字节数（含长度前缀）。</summary>
    public static int MaxEncodedSize(ScanEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var pathBytes = Encoding.UTF8.GetByteCount(entry.Path.Value);
        var fileIdBytes = entry.FileId is null ? 0 : Encoding.UTF8.GetByteCount(entry.FileId);
        var hashBytes = entry.FullHash is null ? 0 : Encoding.UTF8.GetByteCount(entry.FullHash);
        var operationIdBytes = entry.LastOperationId is null ? 0 : Encoding.UTF8.GetByteCount(entry.LastOperationId);

        return sizeof(int) + pathBytes + sizeof(byte) + sizeof(byte) + sizeof(long) + sizeof(long) + sizeof(int)
            + sizeof(int) + fileIdBytes + sizeof(int) + hashBytes + sizeof(int) + operationIdBytes;
    }
}
