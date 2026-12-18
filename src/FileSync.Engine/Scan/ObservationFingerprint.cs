using System.Security.Cryptography;
using System.Text;
using FileSync.Engine.Model;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 观察指纹：把「这一轮看到了什么」压成一个内容级摘要（T4.3 决策契约）。
///
/// ### 为什么需要它
///
/// 首次同步的流程是「只读预览 → 用户决策 → 执行」。用户做决策时看到的是**预览那一刻**的清单，
/// 而执行发生在几秒甚至几分钟后 —— 这中间数据可能已经变了。
/// 若照旧清单执行破坏性动作（覆盖、删除），用户批准的其实是「另一个状态下的操作」。
///
/// 规范 §5 的要求是：「decide 请求带上启动时的清单指纹；引擎比对当前指纹，不一致则拒绝」。
/// 本类就是那个「指纹」的实现。
///
/// ### 口径（重要）
///
/// 指纹**只由观察内容决定**，与运行时刻、epoch、扫描器版本、计划内容都无关：
/// <list type="number">
/// <item>参与计算：相对路径、条目类型、长度、最后修改时间、内容摘要、排除标记；</item>
/// <item>不参与：扫描 epoch（每轮都变）、索引文件头（含创建时间与 epoch）、
/// 文件 id（不同机器/不同挂载方式下不保证一致）、属性位（复制会改它）。</item>
/// </list>
///
/// 因此同一份内容扫两遍得到同一个指纹，而内容变了（哪怕只是 mtime 变了）就一定不同 ——
/// 保守方向是「宁可判成过期」。
///
/// ### 内存
///
/// 逐条流式计算，内存与文件数无关（与扫描器、判定器同一纪律）。
/// </summary>
public static class ObservationFingerprint
{
    /// <summary>
    /// 计算两侧扫描结果的观察指纹。
    /// </summary>
    /// <param name="a">A 侧扫描结果（必须有 <see cref="ScanResult.IndexPath"/>）。</param>
    /// <param name="b">B 侧扫描结果（必须有 <see cref="ScanResult.IndexPath"/>）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>小写十六进制摘要（SHA-256）。</returns>
    /// <exception cref="ArgumentException">某一侧没有索引路径。</exception>
    public static async Task<string> ComputeAsync(ScanResult a, ScanResult b, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (string.IsNullOrEmpty(a.IndexPath) || string.IsNullOrEmpty(b.IndexPath))
        {
            throw new ArgumentException("两侧扫描结果都必须带索引路径才能计算观察指纹。");
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        await AppendSideAsync(hasher, a, 'A', ct).ConfigureAwait(false);
        await AppendSideAsync(hasher, b, 'B', ct).ConfigureAwait(false);

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>把一侧的索引内容并进摘要。</summary>
    private static async Task AppendSideAsync(
        IncrementalHash hasher,
        ScanResult scan,
        char side,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        hasher.AppendData([(byte)side]);

        using var reader = ScanIndexReader.Open(scan.IndexPath!, requireOrdered: false);

        var buffer = new byte[512];
        var count = 0L;

        await foreach (var entry in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
        {
            count++;

            var position = 0;

            position = AppendString(buffer, position, entry.Path.Value);
            buffer[position++] = (byte)entry.Kind;
            position = AppendInt64(buffer, position, entry.Length);
            position = AppendInt64(buffer, position, entry.LastWriteTimeUtc.UtcTicks);
            position = AppendString(buffer, position, entry.FullHash);

            // 排除标记也参与：规则一变（某个路径从「排除」变成「不排除」），
            // 指纹必须跟着变，否则预览会拿旧决策去执行新观察。
            buffer[position++] = entry.IsExcluded ? (byte)1 : (byte)0;

            hasher.AppendData(buffer.AsSpan(0, position));
        }

        // 条目数也参与：内容相同但条目数不同不可能，但显式写进去能挡掉「拼接歧义」。
        hasher.AppendData(BitConverter.GetBytes(count));
    }

    /// <summary>追加一个长度前缀字符串（长度用 int32 小端，避免路径分隔歧义）。</summary>
    private static int AppendString(byte[] buffer, int position, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            BitConverter.TryWriteBytes(buffer.AsSpan(position, sizeof(int)), 0);
            return position + sizeof(int);
        }

        var bytes = Encoding.UTF8.GetByteCount(value);

        if (position + sizeof(int) + bytes > buffer.Length)
        {
            throw new InvalidOperationException("指纹缓冲不足（路径过长）。");
        }

        BitConverter.TryWriteBytes(buffer.AsSpan(position, sizeof(int)), bytes);
        position += sizeof(int);

        Encoding.UTF8.GetBytes(value, buffer.AsSpan(position, bytes));

        return position + bytes;
    }

    /// <summary>追加一个 int64（小端）。</summary>
    private static int AppendInt64(byte[] buffer, int position, long value)
    {
        BitConverter.TryWriteBytes(buffer.AsSpan(position, sizeof(long)), value);
        return position + sizeof(long);
    }
}
