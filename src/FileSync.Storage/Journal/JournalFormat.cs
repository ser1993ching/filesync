using System.Buffers.Binary;

namespace FileSync.Storage.Journal;

/// <summary>
/// Journal 记录格式（v3 低内存存储 §2.2）。
///
/// ~~~text
/// 偏移  长度  字段
///   0     4  Magic = 'F','S','J','R'（小端）
///   4     2  FormatVersion
///   6     2  RecordType
///   8     8  Sequence（单调递增）
///  16     4  PayloadLength
///  20     2  TaskIdLength（字节）
///  22     2  Flags（校验和算法标识）
///  24     4  Reserved（保留）
///  28     4  校验和（CRC-32/ISO-HDLC，覆盖 [0,28) + TaskId + Payload）
///  32   ...  TaskId（UTF-8）
///  ...   ...  Payload
/// ~~~
/// </summary>
public static class JournalFormat
{
    /// <summary>'F','S','J','R' 的小端序 uint32。</summary>
    public const uint Magic = 0x524A5346;

    /// <summary>当前格式版本。未知的关键版本必须拒绝写入，不得静默降级。</summary>
    public const ushort FormatVersion = 1;

    public const int HeaderSize = 32;

    /// <summary>单条记录的最大 payload 长度。</summary>
    public const int MaxPayloadLength = 1024 * 1024;

    /// <summary>TaskId 的最大字节长度。</summary>
    public const int MaxTaskIdLength = 256;

    public const int OffsetMagic = 0;
    public const int OffsetFormatVersion = 4;
    public const int OffsetRecordType = 6;
    public const int OffsetSequence = 8;
    public const int OffsetPayloadLength = 16;
    public const int OffsetTaskIdLength = 20;
    public const int OffsetFlags = 22;
    public const int OffsetReserved = 24;
    public const int OffsetChecksum = 28;

    /// <summary>
    /// 校验和算法标识，写入 Flags 字段，使记录自描述。
    /// 规范允许「CRC32C 或等效校验」；当前实现使用 CRC-32/ISO-HDLC（多项式 0xEDB88320）。
    /// </summary>
    public const ushort ChecksumAlgorithmCrc32Iso = 1;

    public static void WriteHeader(
        Span<byte> header,
        ushort recordType,
        long sequence,
        int payloadLength,
        int taskIdLength)
    {
        header.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header[OffsetMagic..], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[OffsetFormatVersion..], FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header[OffsetRecordType..], recordType);
        BinaryPrimitives.WriteUInt64LittleEndian(header[OffsetSequence..], (ulong)sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(header[OffsetPayloadLength..], (uint)payloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(header[OffsetTaskIdLength..], (ushort)taskIdLength);
        BinaryPrimitives.WriteUInt16LittleEndian(header[OffsetFlags..], ChecksumAlgorithmCrc32Iso);
    }

    public static ushort ReadChecksumAlgorithm(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt16LittleEndian(header[OffsetFlags..]);

    public static uint ReadMagic(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt32LittleEndian(header[OffsetMagic..]);

    public static ushort ReadFormatVersion(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt16LittleEndian(header[OffsetFormatVersion..]);

    public static ushort ReadRecordType(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt16LittleEndian(header[OffsetRecordType..]);

    public static long ReadSequence(ReadOnlySpan<byte> header) =>
        (long)BinaryPrimitives.ReadUInt64LittleEndian(header[OffsetSequence..]);

    public static int ReadPayloadLength(ReadOnlySpan<byte> header) =>
        (int)BinaryPrimitives.ReadUInt32LittleEndian(header[OffsetPayloadLength..]);

    public static int ReadTaskIdLength(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt16LittleEndian(header[OffsetTaskIdLength..]);

    public static uint ReadChecksum(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt32LittleEndian(header[OffsetChecksum..]);

    public static void WriteChecksum(Span<byte> header, uint checksum) =>
        BinaryPrimitives.WriteUInt32LittleEndian(header[OffsetChecksum..], checksum);
}
