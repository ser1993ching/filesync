using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Model;
using FileSync.Storage;

namespace FileSync.Engine.State;

/// <summary>台账里的一条连续失败记录。</summary>
public sealed record PermanentFailureEntry
{
    /// <summary>连续失败次数（成功一次即清零）。</summary>
    public required int Count { get; init; }

    /// <summary>第一次失败的时间。</summary>
    public required DateTimeOffset FirstFailedAtUtc { get; init; }

    /// <summary>最近一次失败的时间。</summary>
    public required DateTimeOffset LastFailedAtUtc { get; init; }

    /// <summary>最近一次失败的错误分类。</summary>
    public required string LastErrorKind { get; init; }

    /// <summary>最近一次失败的原因。</summary>
    public required string LastMessage { get; init; }
}

/// <summary>台账的磁盘格式。</summary>
internal sealed class PermanentFailureLedgerFile
{
    public int Version { get; set; } = PermanentFailureLedger.CurrentVersion;

    public Dictionary<string, PermanentFailureEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 连续永久失败台账（WORKLOG §21.3 遗留债）。
///
/// 背景：永久失败的计划项（例如"目录非空，删不掉"）会在**每一轮**计划里重复出现，
/// 反复重试既没有意义，又把真正需要人处理的问题淹没在日志里。
/// 本台账把「同一个（side, action, path）连续永久失败 N 次」这件事记下来，
/// 达到阈值后该路径不再进计划，改列为**需人工处理**。
///
/// 三条设计取舍（实现侧，规范未规定）：
/// 1. **独立文件，不写 journal**：`OperationFailed` 不是恢复器的终态记录，
///    往 journal 里追加会让恢复器把这些操作当成"未完成操作"反复接管；
///    台账是纯旁路状态，坏了自己降级成空台账即可。
/// 2. **只记能分类的永久失败**：错误分类为 `Unknown`（无法判断是不是暂时问题）时**不记** ——
///    证据不足就不降级，和"不猜"是同一条原则。
/// 3. **成功即清零**：同一个键成功执行过一次，连续计数归零。
///
/// 人工清账：<see cref="ClearAndSave"/>（Host / UI 的恢复中心在 T1.13 / 阶段 4 暴露）。
/// </summary>
public sealed class PermanentFailureLedger
{
    /// <summary>台账文件格式版本。</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// 连续失败多少次后降级为"需人工处理"。
    ///
    /// 取 3 的理由：1 次太松（偶发失败就把路径打入人工处理），5 次太紧
    /// （用户要等 5 轮才看到提示，正好复现"每轮重复出现在计划里"的毛病）。
    /// </summary>
    public const int DefaultMaxConsecutiveFailures = 3;

    private readonly string _path;

    private readonly Dictionary<string, PermanentFailureEntry> _entries;

    public PermanentFailureLedger(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        _path = path;
        _entries = Load(path);
    }

    /// <summary>台账文件路径。</summary>
    public string FilePath => _path;

    /// <summary>当前台账内容（键 → 记录）。</summary>
    public IReadOnlyDictionary<string, PermanentFailureEntry> Entries => _entries;

    /// <summary>
    /// 台账键：<c>side|action|path</c>。
    ///
    /// 带 side 是因为同一个相对路径在 A、B 两端是两条独立的操作；
    /// 带 action 是因为同一路径上的"复制"与"目录删除"是两种完全不同的失败。
    /// </summary>
    public static string KeyOf(string side, SyncAction action, string path) =>
        $"{side}|{action}|{path}";

    /// <summary>
    /// 计划项的目标端（side）。
    ///
    /// 与执行器口径完全一致（<c>ToB → b</c>，其余一律 <c>a</c>），
    /// 否则计划侧抑制的键和执行侧记录的键对不上，降级策略就形同虚设。
    /// </summary>
    public static string SideOf(PlanDirection direction) => direction == PlanDirection.ToB ? "b" : "a";

    /// <summary>记一次永久失败（连续计数 +1）。</summary>
    public void Record(string key, EndpointErrorKind kind, string message, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (_entries.TryGetValue(key, out var existing))
        {
            _entries[key] = existing with
            {
                Count = existing.Count + 1,
                LastFailedAtUtc = now,
                LastErrorKind = kind.ToString(),
                LastMessage = message,
            };

            return;
        }

        _entries[key] = new PermanentFailureEntry
        {
            Count = 1,
            FirstFailedAtUtc = now,
            LastFailedAtUtc = now,
            LastErrorKind = kind.ToString(),
            LastMessage = message,
        };
    }

    /// <summary>清掉一个键（成功执行过、或人工批准重试）。返回是否真的清掉了。</summary>
    public bool Clear(string key) => _entries.Remove(key);

    /// <summary>清掉一个键并立即落盘（人工批准重试时用）。</summary>
    public bool ClearAndSave(string key)
    {
        if (!Clear(key))
        {
            return false;
        }

        Save();
        return true;
    }

    /// <summary>连续失败次数达到阈值的键集合（这些路径不再进计划）。</summary>
    public IReadOnlySet<string> GetSuppressedKeys(int maxConsecutiveFailures)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pair in _entries)
        {
            if (pair.Value.Count >= maxConsecutiveFailures)
            {
                keys.Add(pair.Key);
            }
        }

        return keys;
    }

    /// <summary>把台账原子写回磁盘（临时文件 + 改名）。</summary>
    public void Save()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var file = new PermanentFailureLedgerFile { Version = CurrentVersion };

        foreach (var pair in _entries)
        {
            file.Entries[pair.Key] = pair.Value;
        }

        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(file, EngineIndentedJsonContext.Default.PermanentFailureLedgerFile));
        AtomicFileReplace.Move(temporary, _path, overwrite: true);
    }

    /// <summary>
    /// 台账文件是否「存在但读不出来」（损坏 / 版本不符 / 无权限）。
    ///
    /// 为什么需要：<see cref="Load"/> 读不出来时故意降级成空台账（引擎侧的取舍：
    /// 宁可多试几次），但**人**在清账前需要知道这个区别 ——
    /// 「清了 0 条」到底是因为本来就没有，还是因为文件早坏了？
    ///
    /// 格式知识留在引擎这一侧（不把一个 internal 的 source-gen 上下文挖给 Host 用），
    /// Host 只是问一句「坏了吗」。文件不存在不算损坏（从没失败过）。
    /// </summary>
    /// <param name="path">台账文件路径。</param>
    /// <param name="exists">文件是否存在（不存在时恒返回 false）。</param>
    public static bool IsDamaged(string path, out bool exists)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        exists = File.Exists(path);

        if (!exists)
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(path);
            var file = JsonSerializer.Deserialize(json, EngineIndentedJsonContext.Default.PermanentFailureLedgerFile);

            return file is null || file.Version != CurrentVersion;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// 读台账。读不出来（文件损坏 / 无权限）时按**空台账**处理。
    ///
    /// 宁可多试几次：台账坏了就把用户的路径判成"需人工处理"，
    /// 比"台账坏了就再也不重试"更糟。
    /// </summary>
    private static Dictionary<string, PermanentFailureEntry> Load(string path)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, PermanentFailureEntry>(StringComparer.Ordinal);
        }

        try
        {
            var json = File.ReadAllText(path);
            var file = JsonSerializer.Deserialize(json, EngineIndentedJsonContext.Default.PermanentFailureLedgerFile);

            if (file is null || file.Version != CurrentVersion)
            {
                return new Dictionary<string, PermanentFailureEntry>(StringComparer.Ordinal);
            }

            return new Dictionary<string, PermanentFailureEntry>(file.Entries, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, PermanentFailureEntry>(StringComparer.Ordinal);
        }
    }
}
