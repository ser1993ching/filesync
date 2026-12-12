using System.Buffers.Binary;
using FileSync.Abstractions.Scans;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 外部排序的临时段文件读写。
///
/// 段文件就是「长度前缀 + 记录」的连续序列，与扫描索引使用同一套记录编码，
/// 因此归并时不必做格式转换。
/// </summary>
internal static class ScanRunFile
{
    /// <summary>把一批条目写入段文件。</summary>
    public static async Task WriteAsync(string path, IReadOnlyList<ScanEntry> entries, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.SequentialScan);

        var scratch = new byte[ScanIndexFormat.MaxRecordLength];
        foreach (var entry in entries)
        {
            var size = ScanIndexFormat.Encode(entry, scratch);
            await stream.WriteAsync(scratch.AsMemory(0, size), ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>把单个条目追加到已打开的段文件。</summary>
    public static async Task WriteAsync(Stream stream, ScanEntry entry, CancellationToken ct)
    {
        var scratch = new byte[ScanIndexFormat.MaxRecordLength];
        var size = ScanIndexFormat.Encode(entry, scratch);
        await stream.WriteAsync(scratch.AsMemory(0, size), ct).ConfigureAwait(false);
    }

    /// <summary>顺序读取段文件里的全部条目。</summary>
    public static async IAsyncEnumerable<ScanEntry> ReadAsync(
        string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.SequentialScan);

        var buffer = new byte[ScanIndexFormat.MaxRecordLength];

        while (true)
        {
            var lengthBuffer = new byte[sizeof(int)];
            var read = await stream.ReadAsync(lengthBuffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                yield break;
            }

            if (read != sizeof(int))
            {
                throw new InvalidDataException("排序段被截断。");
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
            if (length < 0 || length > ScanIndexFormat.MaxRecordLength)
            {
                throw new InvalidDataException($"排序段记录长度非法：{length}。");
            }

            await stream.ReadExactlyAsync(buffer.AsMemory(sizeof(int), length), ct).ConfigureAwait(false);
            Buffer.BlockCopy(lengthBuffer, 0, buffer, 0, sizeof(int));

            ScanIndexFormat.Decode(buffer.AsSpan(0, sizeof(int) + length), out var entry);
            yield return entry;
        }
    }
}
