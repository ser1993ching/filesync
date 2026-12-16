using System.Text.Json;
using System.Text.Json.Serialization;
using FileSync.Abstractions.Ipc;

namespace FileSync.Host.Ipc;

/// <summary>
/// 预览差异索引（**Host 侧的磁盘清单**，UI 永远只拿一页）。
///
/// ### 为什么要有这个文件
///
/// 首次同步的预览要展示「哪些文件不一样」，10 万条差异时不可能都在内存里，
/// 也不可能让 UI 自己算 —— UI 只能问 Host 要。
/// 于是 Host 把这一轮的判定结果**流式写成一个磁盘索引**，UI 按页来取。
/// 这正是规范 §3 里的 <c>firstrun.idx</c> 思路（引擎侧只读、UI 侧分页）。
///
/// ### 格式：JSON Lines
///
/// 一行一个差异项。为什么不是二进制：
/// <list type="bullet">
/// <item>这个文件是**给人排障看的**（出了不一致要能直接打开看），JSON 行可以直接 cat；</item>
/// <item>它的读取方只有 Host 自己（UI 拿到的是 JSON 应答），不需要极致紧凑；</item>
/// <item>写侧是流式的（边判定边写），读侧是流式的（边跳边读），两边都不需要全量载入。</item>
/// </list>
///
/// ### 内存
///
/// 写侧与读侧都只保留当前项；页大小由调用方限制（≤ 100）。
/// </summary>
public static class PreviewIndex
{
    /// <summary>序列化选项（与 IPC 同一套习惯：camelCase、枚举写字符串、中文不转义）。</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>写预览索引（流式；一行一个差异项）。</summary>
    public sealed class Writer : IDisposable
    {
        private readonly StreamWriter _writer;

        private bool _disposed;

        /// <summary>构造写入器（覆盖既有文件）。</summary>
        public Writer(string path)
        {
            ArgumentException.ThrowIfNullOrEmpty(path);

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _writer = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 32 * 1024, FileOptions.SequentialScan),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = false,
                NewLine = "\n",
            };
        }

        /// <summary>已写入的条目数。</summary>
        public int Count { get; private set; }

        /// <summary>写一条差异项。</summary>
        public async Task WriteAsync(PreviewEntry entry, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ObjectDisposedException.ThrowIf(_disposed, this);

            ct.ThrowIfCancellationRequested();

            var line = JsonSerializer.Serialize(entry, Options);

            await _writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);

            Count++;
        }

        /// <summary>收尾（刷盘并关闭）。</summary>
        public async Task CompleteAsync(CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _writer.Dispose();
        }
    }

    /// <summary>
    /// 读一页差异项。
    ///
    /// 跳过的部分**照样要读**（JSONL 没有随机访问）—— 但只解析需要的行：
    /// 跳过阶段只数行号，命中页范围才反序列化，内存与页大小一致。
    /// </summary>
    /// <param name="path">索引文件路径。</param>
    /// <param name="offset">起始下标。</param>
    /// <param name="limit">本页最多多少条。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>本页条目与总条目数。</returns>
    public static async Task<(IReadOnlyList<PreviewEntry> Items, int TotalCount)> ReadPageAsync(
        string path,
        int offset,
        int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (!File.Exists(path))
        {
            return ([], 0);
        }

        var items = new List<PreviewEntry>(Math.Max(0, Math.Min(limit, 64)));
        var total = 0;

        using var reader = new StreamReader(
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024, FileOptions.SequentialScan),
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            var index = total++;

            if (index < offset || items.Count >= limit)
            {
                continue;
            }

            var entry = JsonSerializer.Deserialize<PreviewEntry>(line, Options);

            if (entry is not null)
            {
                items.Add(entry);
            }
        }

        return (items, total);
    }
}
