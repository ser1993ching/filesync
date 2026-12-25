using System.Text.Json;
using FileSync.Storage;

namespace FileSync.Engine.Monitoring;

/// <summary>
/// 「需要强制全量对账」的跨轮状态（阶段 3 T3.4）。
/// </summary>
/// <param name="Dirty">当前是否处于「脏」状态（下一轮必须强制全量扫描）。</param>
/// <param name="Generation">
/// 代数（单调递增）。它让「清脏」变成一次**比较并交换**：
/// 引擎清脏时必须带上自己读到的那一代，代数变了就说明扫描期间又来了新变化，
/// 这时**不许**清 —— 否则会把扫描期间到达的变化悄悄抹掉。
/// </param>
/// <param name="Reason">置脏原因（可观测：用户要能知道为什么这一轮变慢了）。</param>
/// <param name="SinceUtc">置脏时刻。</param>
public sealed record DirtyFlagState
{
    /// <summary>是否脏。</summary>
    public required bool Dirty { get; init; }

    /// <summary>代数（单调递增）。</summary>
    public required long Generation { get; init; }

    /// <summary>置脏原因。</summary>
    public string? Reason { get; init; }

    /// <summary>置脏时刻。</summary>
    public DateTimeOffset? SinceUtc { get; init; }
}

/// <summary>
/// 「置脏 → 强制全量对账」的跨轮标记（阶段 3 T3.4）。
///
/// 为什么落一个**独立的小文件**而不是 journal：
/// <list type="number">
/// <item>变化提示的频率是「用户改文件」的频率 —— 每秒几十条很正常；
/// 写进 journal 会把 journal 撑成日志（journal 一轮同步就有 8–12 条/文件的量级），
/// 而这些记录**没有重放价值**：只有「现在脏不脏」这一位事实有意义。</item>
/// <item>journal 是追加式的，「清脏」在追加式日志里表达不出来；
/// 这里需要的是**可覆盖的状态**（代数 + 脏位）。</item>
/// <item>读它必须便宜：引擎每轮开头都要读一次，整本重放 journal 是不可接受的。</item>
/// </list>
///
/// 落盘方式沿用内部状态文件的规矩：写临时文件 → 原子替换（<see cref="AtomicFileReplace"/>），
/// 读的人要么看到旧内容，要么看到新内容，不会读到半个文件。
/// </summary>
public static class DirtyFlag
{
    // 落盘格式用 camelCase（小写开头），读的时候大小写不敏感：
    // 这个文件是**跨进程、跨版本**的约定，格式必须显式定死，不能跟着 C# 属性名漂移。
    // 这两条都钉在 <see cref="DirtyFlagJsonContext"/> 的源生成选项里。

    /// <summary>
    /// 读当前状态。文件不存在 = 从来没脏过（返回 null）。
    ///
    /// 读不出来（损坏 / 被占用）时**保守按脏处理**并返回代数 0：
    /// 「不知道」不等于「干净」。代数 0 让后续的清脏比较必然失配（除非期间没人写过），
    /// 代价只是多跑一轮全量扫描，方向是安全的。
    /// </summary>
    public static async Task<DirtyFlagState?> ReadAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            // 流式反序列化（L6）：不再把整份文件物化成 byte[] 再解析；
            // 文件极小（几十字节），但这条路径每轮开头都要走，顺手消掉一份分配。
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var state = await JsonSerializer.DeserializeAsync(stream, DirtyFlagJsonContext.Default.FlagPayload, ct).ConfigureAwait(false);

            if (state is null)
            {
                return Corrupt(path);
            }

            return new DirtyFlagState
            {
                Dirty = state.Dirty,
                Generation = state.Generation,
                Reason = state.Reason,
                SinceUtc = state.SinceUtc,
            };
        }
        catch (FileNotFoundException)
        {
            // 原子替换期间路径短暂不存在：当作「没脏」是错的，但这种情况极罕见；
            // 保守起见按脏处理。
            return Corrupt(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Corrupt(path);
        }
    }

    /// <summary>
    /// 置脏（幂等合并）：已经是脏的就**不重写**，代数不变。
    ///
    /// 合并是刻意的：变化提示可能每秒几十条，而每一轮同步只需要知道「脏过」这一位事实。
    /// 已经脏的时候再写一次只会制造无谓的磁盘写入。
    /// </summary>
    /// <param name="path">标记文件路径。</param>
    /// <param name="reason">原因（第一次置脏的原因会被保留 —— 它是最早的线索）。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<DirtyFlagState> MarkDirtyAsync(
        string path,
        string reason,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(reason);

        var current = await ReadAsync(path, ct).ConfigureAwait(false);

        if (current is { Dirty: true })
        {
            return current;
        }

        var next = new DirtyFlagState
        {
            Dirty = true,
            Generation = (current?.Generation ?? 0) + 1,
            Reason = reason,
            SinceUtc = DateTimeOffset.UtcNow,
        };

        await WriteAsync(path, next, ct).ConfigureAwait(false);

        return next;
    }

    /// <summary>
    /// 清脏（比较并交换）：只有当文件里的代数**仍等于**引擎读到的那一代时才清。
    ///
    /// 返回 true = 已清；false = 期间来了新变化（代数变了），保持脏。
    ///
    /// 这个比较是整件事的安全阀：引擎跑一轮全量扫描要花时间，
    /// 这期间用户又改了文件 —— 那份「新的脏」绝不能被这一轮的收尾抹掉。
    /// </summary>
    public static async Task<bool> ClearIfUnchangedAsync(
        string path,
        long generation,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var current = await ReadAsync(path, ct).ConfigureAwait(false);

        if (current is null)
        {
            // 根本没有标记文件：没什么可清的。
            return true;
        }

        if (!current.Dirty)
        {
            return true;
        }

        if (current.Generation != generation)
        {
            // 期间又置脏了（代数变了）：不许清。
            return false;
        }

        await WriteAsync(
            path,
            current with { Dirty = false },
            ct).ConfigureAwait(false);

        return true;
    }

    /// <summary>写标记文件（临时文件 → 原子替换）。</summary>
    private static async Task WriteAsync(string path, DirtyFlagState state, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        Directory.CreateDirectory(directory);

        var payload = new FlagPayload
        {
            Dirty = state.Dirty,
            Generation = state.Generation,
            Reason = state.Reason,
            SinceUtc = state.SinceUtc ?? DateTimeOffset.UtcNow,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, DirtyFlagJsonContext.Default.FlagPayload);
        var temp = Path.Combine(directory, $"dirty-{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            await AtomicFileReplace.MoveAsync(temp, path, overwrite: true, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // 临时文件残留由孤儿清理流程兜底，不影响本轮结论。
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上。
                }
            }
        }
    }

    private static DirtyFlagState Corrupt(string path) => new()
    {
        Dirty = true,
        Generation = 0,
        Reason = $"对账标记文件不可读（{path}），保守按需要对账处理",
        SinceUtc = null,
    };

    /// <summary>落盘格式。</summary>
    internal sealed class FlagPayload
    {
        public bool Dirty { get; set; }

        public long Generation { get; set; }

        public string? Reason { get; set; }

        public DateTimeOffset? SinceUtc { get; set; }
    }
}
