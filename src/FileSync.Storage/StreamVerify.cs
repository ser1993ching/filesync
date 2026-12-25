namespace FileSync.Storage;

/// <summary>
/// 流式读回校验：把刚写好的临时文件按块读回来，与期望内容逐块比对。
///
/// 为什么要流式：旧的「<c>File.ReadAllBytesAsync</c> 整份读回」会把整个文件再物化成一个
/// <c>byte[]</c> —— checkpoint / manifest 还小，journal 快照能到 MB～10 MB 级
/// （WORKLOG §151.6 L6），而峰值 WS 正是被分配 churn 撑大的已提交堆：
/// 这份多余的整份大数组直接抬峰值，逐块比对即可消除。
/// </summary>
internal static class StreamVerify
{
    /// <summary>比对块大小（与内部状态文件的写入缓冲同规格）。</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>
    /// 文件内容与期望字节逐块相等返回 true；文件打不开（被占用 / 权限 / 消失）按不一致处理 ——
    /// 调用方的约定都是「校验不过就拒绝替换」，路径与内容不一致同罪。
    /// </summary>
    public static async Task<bool> FileMatchesAsync(string path, ReadOnlyMemory<byte> expected, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, FileOptions.SequentialScan);
            var buffer = new byte[ChunkSize];
            var offset = 0;

            while (true)
            {
                var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return offset == expected.Length;
                }

                if (offset + read > expected.Length
                    || !expected.Span.Slice(offset, read).SequenceEqual(buffer.AsSpan(0, read)))
                {
                    return false;
                }

                offset += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
