using System.Security.Cryptography;

namespace FileSync.Abstractions.Content;

/// <summary>
/// 完整内容摘要（SHA-256）。
///
/// 放在 Abstractions 层的原因：平台适配层（提交前复核临时文件、提交后复核正式文件）与
/// 引擎层（扫描指纹、判定内容是否相同）都要用它，而 v3 总览 §3 要求依赖只能向下，
/// 两者无法互相引用。规范全文统一使用 SHA-256，不允许各层各写一套。
///
/// 全程使用固定缓冲增量计算，任何时候都不把整个文件读进内存。
/// </summary>
public static class ContentDigest
{
    /// <summary>增量计算使用的缓冲大小。</summary>
    public const int BufferSize = 128 * 1024;

    /// <summary>计算文件的完整摘要（十六进制大写）。</summary>
    public static string OfFile(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            BufferSize,
            FileOptions.SequentialScan);

        return OfStream(stream, ct);
    }

    /// <summary>计算流的完整摘要（十六进制大写）。流不会被重置位置。</summary>
    public static string OfStream(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];

        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer.AsSpan(0, read));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>比较两个摘要是否一致（大小写不敏感的十六进制比较）。</summary>
    public static bool Matches(string? expected, string actual) =>
        !string.IsNullOrEmpty(expected)
        && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
}
