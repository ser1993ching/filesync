using System.Buffers;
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
///
/// **为什么缓冲与哈希器都从池里租**（T1.12 低内存验收实测，1 万文件口径）：
/// 摘要计算在「扫描取指纹 → 提交前复核临时文件 → 提交后复核正式文件」里每个文件要走三遍。
/// 每遍都 new 一个 128 KB 缓冲 + new 一个 IncrementalHash（带终结器）：
/// 池化前扫描作业的 GC 累计分配是 1.28 GB、累计暂停 268 ms、Gen0 回收 424 次；
/// 池化后同一作业降到 44.9 MB / 6.6 ms / 7 次（work-scan-10k → work-scan-10k-opt 同机同口径对照）。
/// </summary>
public static class ContentDigest
{
    /// <summary>增量计算使用的缓冲大小。</summary>
    public const int BufferSize = 128 * 1024;

    /// <summary>
    /// 摘要缓冲池。
    ///
    /// **不用共享池**（<c>ArrayPool&lt;byte&gt;.Shared</c>）：共享池按核分栈，
    /// 24 个逻辑核最多能留住几十个 128 KB 的数组 —— 而 128 KB 大于 85 KB，
    /// 这些数组全在大对象堆（LOH）上，留着就是实打实的常驻内存。
    ///
    /// 自建池只留 2 个槽：摘要计算在引擎里是串行的，2 个槽足够，
    /// 内存上限就是 2 × 128 KB。
    /// </summary>
    private static readonly ArrayPool<byte> BufferPool =
        ArrayPool<byte>.Create(BufferSize, maxArraysPerBucket: 2);

    /// <summary>池里最多保留几个哈希器（引擎里并发摘要计算的数量是个位数）。</summary>
    private const int MaxPooledHashes = 4;

    /// <summary>
    /// 增量哈希器池。
    ///
    /// <see cref="IncrementalHash"/> 带终结器且包着原生哈希状态：
    /// 每文件新建一个，等于每个文件都往终结器队列里塞一个对象，
    /// 终结器跑得慢就会把托管堆顶起来（实测扫描期托管堆原始峰值从 3.8 MB 涨到 13.2 MB）。
    /// <see cref="IncrementalHash.GetHashAndReset"/> 取完摘要会把哈希器复位回初始状态，
    /// 所以**只有复位过的哈希器**才能放回池里复用（见 <see cref="ReturnHash"/>）。
    ///
    /// 用带锁的栈而不是 <c>ConcurrentBag</c>：池子上限是固定的小数字，
    /// <c>ConcurrentBag.Count</c> 每次调用都要锁住所有分片栈并遍历，收益为负。
    /// </summary>
    private static readonly object HashPoolGate = new();
    private static readonly Stack<IncrementalHash> HashPool = new(MaxPooledHashes);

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

        var hash = RentHash();

        // 复用标志：只有走完 GetHashAndReset（哈希器已被复位）的哈希器才能放回池里。
        // 异常路径（取消、IO 失败）上哈希器里可能残留半截数据，放回去会污染下一次摘要。
        var reusable = false;

        try
        {
            var buffer = BufferPool.Rent(BufferSize);

            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, BufferSize)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hash.AppendData(buffer.AsSpan(0, read));
                }
            }
            finally
            {
                BufferPool.Return(buffer);
            }

            var digest = Convert.ToHexString(hash.GetHashAndReset());
            reusable = true;
            return digest;
        }
        finally
        {
            if (reusable)
            {
                ReturnHash(hash);
            }
            else
            {
                // 半途失败的哈希器带脏数据，直接丢弃，绝不复用。
                hash.Dispose();
            }
        }
    }

    /// <summary>比较两个摘要是否一致（大小写不敏感的十六进制比较）。</summary>
    public static bool Matches(string? expected, string actual) =>
        !string.IsNullOrEmpty(expected)
        && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private static IncrementalHash RentHash()
    {
        lock (HashPoolGate)
        {
            if (HashPool.Count > 0)
            {
                return HashPool.Pop();
            }
        }

        return IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    }

    /// <summary>把**已复位**的哈希器放回池里；池满则直接丢弃让 GC 收。</summary>
    private static void ReturnHash(IncrementalHash hash)
    {
        lock (HashPoolGate)
        {
            if (HashPool.Count < MaxPooledHashes)
            {
                HashPool.Push(hash);
                return;
            }
        }

        hash.Dispose();
    }
}
