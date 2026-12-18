using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileSync.Abstractions.Paths;

namespace FileSync.Storage.Index;

/// <summary>
/// 扫描 checkpoint 的内容（T1.8 扫描 checkpoint 续扫）。
///
/// 尺寸有界是硬约束：它只记录「已完成目录」与「栈上未完成目录」，
/// 两者都不能随文件数增长（v3 低内存存储与扫描架构 §1）：
/// <list type="bullet">
/// <item>已完成目录只保留一段**前缀**：前 N 个目录的路径（N = CompletedPrefixCapacity），
/// 完整子树已被索引连续覆盖，续扫时按路径前缀整体跳过；</item>
/// <item>未完成目录就是中断那一刻 DFS 栈上的帧，深度随目录深度增长（通常个位数），
/// 与文件数无关；每帧只存「目录路径 + 目录 fileId + 已产出子项数」。</item>
/// </list>
///
/// 语义边界（v3 低内存存储与扫描架构 §3）：checkpoint 只说明「哪些子树已经看过」，
/// 永远不能说明「哪些路径不存在」。因此续扫结果必须自行重新判断 IsComplete。
/// </summary>
public sealed record ScanCheckpointData
{
    /// <summary>当前 schema 版本。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>已完成目录前缀的默认容量（有界）。</summary>
    public const int DefaultCompletedPrefixCapacity = 1024;

    /// <summary>checkpoint 文件扩展名（与索引同目录）。</summary>
    public const string FileExtension = ".ckpt";

    /// <summary>schema 版本；高于 <see cref="CurrentSchemaVersion"/> 的 checkpoint 一律当作不存在。</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>
    /// 这次观察所属的 ScanEpoch。续扫时新 epoch 会记录它作为「旧 epoch 观察」的证据
    /// （<c>ResumedAcrossEpochs</c>）。
    /// </summary>
    public Guid EpochId { get; init; }

    /// <summary>端点标识；与其他端点不匹配时 checkpoint 作废。</summary>
    public string EndpointId { get; init; } = string.Empty;

    /// <summary>根目录身份；变化时旧 checkpoint 一律作废。</summary>
    public string RootIdentity { get; init; } = string.Empty;

    /// <summary>名称比较规则（<see cref="StringComparison"/> 名称）。</summary>
    public string NameComparison { get; init; } = string.Empty;

    /// <summary>扫描器版本；变化时旧 checkpoint 一律作废。</summary>
    public string ScannerVersion { get; init; } = string.Empty;

    /// <summary>
    /// 排除规则的**稳定签名**（<see cref="Abstractions.Paths.ExcludeRuleSet.Signature"/>）。
    ///
    /// 规则变了，旧观察就不能拿来续扫：旧观察里被剪掉的子树在新规则下可能不再被剪掉，
    /// 拿它续扫会把「没观察到」当成「不存在」→ 删除结论。
    /// 空签名（老版本写的 checkpoint）一律视为不匹配 → 整轮重扫。
    /// </summary>
    public string ExcludeSignature { get; init; } = string.Empty;

    /// <summary>部分索引文件路径（与 checkpoint 同目录，记录文件名而非绝对路径便于迁移）。</summary>
    public string PartialIndexFileName { get; init; } = string.Empty;

    /// <summary>
    /// 已刷盘的部分索引条目数。续扫时先按它截断索引，丢掉「未完成目录已被写入」的残留记录。
    /// </summary>
    public long ObservedEntryCount { get; init; }

    /// <summary>最后一个已完成目录（前序遍历序）。空串表示根目录本身从未完成过。</summary>
    public string LastCompletedDirectory { get; init; } = string.Empty;

    /// <summary>
    /// 被打断前最后一个**枚举结束**的目录（前序遍历序）。
    ///
    /// 它与 <see cref="LastCompletedDirectory"/> 不同：被打断目录的父目录枚举已经结束，
    /// 但自己还没出栈（子树还没走完）。续扫靠它定位「旧记录与新记录的分界线」：
    /// 分界线之前的旧记录原样保留，之后的内容由本轮重写。
    /// </summary>
    public string LastEnumeratedDirectory { get; init; } = string.Empty;

    /// <summary>已完成目录总数（可能大于前缀长度）。</summary>
    public int CompletedDirectoryCount { get; init; }

    /// <summary>已完成目录前缀（按前序遍历序）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> CompletedDirectoryPrefix { get; init; } = [];

    /// <summary>
    /// 这条 checkpoint 是不是「扫描被中断」（异常/取消）留下的。
    ///
    /// checkpoint 只在被打断时落盘，因此这个字段的真正用途是让读端把两种「有未完成目录」区分开：
    /// <c>true</c> → <see cref="PendingFrames"/> 是活的 DFS 栈，栈顶就是被打断的地方；
    /// <c>false</c> → 帧序列只是「需要补扫的目录」（未来用于「跑完但不完整」的增量续扫）。
    /// 缺省为 true：旧版本写出的 checkpoint 都只可能是被打断的那一种。
    /// </summary>
    public bool Interrupted { get; init; } = true;

    /// <summary>中断时栈上的未完成目录（从根到栈顶）。</summary>
    public IReadOnlyList<ScanCheckpointFrame> PendingFrames { get; init; } = [];

    /// <summary>已完成子树的观察计数（续扫时作为基数）。</summary>
    public long FileCount { get; init; }

    public long DirectoryCount { get; init; }

    public long TotalBytes { get; init; }

    public long TemporaryFileCount { get; init; }

    public long SkippedPathCount { get; init; }

    public int FailedDirectoryCount { get; init; }

    public bool HasAccessErrors { get; init; }

    public bool HasPermissionErrors { get; init; }

    public bool HasSkippedPaths { get; init; }

    /// <summary>已完成目录里发生名称冲突的路径（有界）。</summary>
    public IReadOnlyList<string> ConflictedPaths { get; init; } = [];

    /// <summary>已完成目录里被跳过的路径（有界）。</summary>
    public IReadOnlyList<string> SkippedPaths { get; init; } = [];

    /// <summary>已完成目录里失败的目录（有界）。</summary>
    public IReadOnlyList<string> FailedDirectories { get; init; } = [];

    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// checkpoint 里记录的「未完成目录」帧：中断那一刻 DFS 栈上的一层。
/// 栈顶那一层就是「被中断的目录」——它的子项只写了一部分，续扫时必须整个重列。
/// </summary>
public sealed record ScanCheckpointFrame
{
    /// <summary>目录相对路径（根目录为空串）。</summary>
    public required string Directory { get; init; }

    /// <summary>目录的端点文件身份（若可用），用于续扫时校验「还是同一个目录」。</summary>
    public string? DirectoryFileId { get; init; }

    /// <summary>
    /// 该目录在中断前已经产出（并已写入索引）的直接子项数。
    /// 只用于计数复核，不用于「跳过已产出的子项」——
    /// 重列该目录会重新产出同样的子项，而残留记录会在续扫前被截断。
    /// </summary>
    public int ProducedChildCount { get; init; }
}

/// <summary>
/// 扫描 checkpoint 的原子读写（T1.8）。
///
/// 写入流程与 Snapshot manifest 一致：写临时文件 → Flush(flushToDisk) → 读回校验 → 原子替换。
/// 读不出来就当作「没有 checkpoint」（<see cref="ReadAsync"/> 返回 null 并删除损坏文件）：
/// 续扫是优化，不是正确性的必要条件；损坏的 checkpoint 绝不能把扫描拖成崩溃。
/// </summary>
public static class ScanCheckpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    /// <summary>checkpoint 文件的后缀（<c>&lt;index&gt;.ckpt</c>）。</summary>
    public const string FileExtension = ScanCheckpointData.FileExtension;

    /// <summary>
    /// 由索引路径推导 checkpoint 路径。
    ///
    /// 放在**索引自身的临时路径**旁边（<c>&lt;index&gt;.tmp.ckpt</c>），
    /// 这样它与部分索引一起被丢弃/替换，不会出现「checkpoint 指向已消失的索引」。
    /// </summary>
    public static string ForIndex(string indexPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexPath);

        return indexPath + FileExtension;
    }

    /// <summary>原子写入 checkpoint。</summary>
    public static async Task WriteAsync(string path, ScanCheckpointData data, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(data);

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + ".write-tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);

        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.None))
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        // 重新读取验证：不能只相信写入返回值。
        var readBack = await File.ReadAllBytesAsync(tempPath, ct).ConfigureAwait(false);
        if (!readBack.AsSpan().SequenceEqual(bytes))
        {
            SafeDelete(tempPath);
            throw new IOException("扫描 checkpoint 重新读取校验失败，拒绝替换。");
        }

        // 原子替换：目标文件被别的句柄短暂占用时（索引器/IDE/备份代理）要有界重试，
        // 不能一撞上就让整轮扫描失败（WORKLOG §35.5.1）。
        await AtomicFileReplace.MoveAsync(tempPath, path, overwrite: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取 checkpoint。文件不存在、损坏、版本过高一律返回 null（并删除不可用文件）。
    /// </summary>
    public static async Task<ScanCheckpointData?> ReadAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var data = await JsonSerializer.DeserializeAsync<ScanCheckpointData>(stream, JsonOptions, ct).ConfigureAwait(false);

            if (data is null || data.SchemaVersion > ScanCheckpointData.CurrentSchemaVersion)
            {
                // 版本过高：不是「损坏」，但本版本读不懂，当作没有 checkpoint。
                SafeDelete(path);
                return null;
            }

            // 只拒绝「无法据此续扫」的 checkpoint。
            //
            // 不要在这里强求 ScannerVersion 非空：实现端自己写出的 checkpoint 由实现端决定要不要带，
            // 读端拿不认识的字段值就作废，会让「同一个版本写、同一个版本读」都不成立。
            // 真正的版本一致性校验在 Scanner 里做（ScannerVersion 不匹配 → 不复用）。
            // EndpointId 为空则无法判断是哪个端点，属于不可用。
            if (string.IsNullOrEmpty(data.EndpointId))
            {
                SafeDelete(path);
                return null;
            }

            return data;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            // 续扫是优化：损坏的 checkpoint 只能退化成「整轮重扫」，绝不能把扫描拖成崩溃。
            SafeDelete(path);
            return null;
        }
    }

    /// <summary>删除 checkpoint（不存在时静默返回）。</summary>
    public static void Delete(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        SafeDelete(path);
        SafeDelete(path + ".write-tmp");
    }

    /// <summary>
    /// 把 checkpoint 里的目录字符串还原成相对路径。
    ///
    /// 根目录的相对路径是**空串**，而 <see cref="RelativePath.TryCreate"/> 会拒绝空串，
    /// 因此这里必须显式识别根：否则每个含根帧的 checkpoint 都会被误判为不可信。
    /// </summary>
    public static bool TryParseDirectory(string? value, out RelativePath directory)
    {
        if (string.IsNullOrEmpty(value))
        {
            directory = RelativePath.Root;
            return true;
        }

        return RelativePath.TryCreate(value, out directory);
    }

    /// <summary>
    /// 从已完成目录列表里截取有界前缀：保留「连续覆盖」的最长一段。
    /// 只有前缀才允许被续扫整体跳过 —— 后面的路径可能因为前缀截断而缺少覆盖。
    /// </summary>
    public static IReadOnlyList<string> BoundPrefix(IReadOnlyList<string> completed, int capacity)
    {
        ArgumentNullException.ThrowIfNull(completed);

        if (capacity < 1 || completed.Count <= capacity)
        {
            return completed;
        }

        var prefix = new string[capacity];
        for (var i = 0; i < capacity; i++)
        {
            prefix[i] = completed[i];
        }

        return prefix;
    }

    /// <summary>
    /// 判断某个目录是否落在已完成前缀的覆盖范围内。
    ///
    /// 覆盖判定用前序路径比较：目录 D 已完成意味着「D 的子项记录 + D 里所有子目录的子树」
    /// 都已连续写入索引；前缀里只要有一个 item 在前序序上排在 D 之后，
    /// 就说明 D 的整段已经走完（前缀按前序序排列，可二分）。
    /// </summary>
    public static bool IsCoveredPrefix(IReadOnlyList<string> prefix, RelativePath directory, StringComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        var low = 0;
        var high = prefix.Count - 1;

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);

            if (!RelativePath.TryCreate(prefix[mid], out var parsed))
            {
                // 前缀里出现非法路径：前缀不可信，一律不覆盖。
                return false;
            }

            if (PathOrder.Compare(parsed, directory, comparison) > 0)
            {
                return true;
            }

            low = mid + 1;
        }

        return false;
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
            // 清理失败不影响正确性：损坏的 checkpoint 读取时还会再被判一次。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>把 checkpoint 序列化成 UTF-8 字节（诊断与测试辅助）。</summary>
    public static byte[] Serialize(ScanCheckpointData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
    }

    /// <summary>从 UTF-8 字节反序列化（诊断与测试辅助）。</summary>
    public static ScanCheckpointData? Deserialize(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return JsonSerializer.Deserialize<ScanCheckpointData>(Encoding.UTF8.GetString(utf8), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
