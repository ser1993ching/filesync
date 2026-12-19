using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Host.Commands;
using FileSync.Engine.Model;
using FileSync.Storage.Recycle;

namespace FileSync.Host.Ipc;

/// <summary>
/// 回收区的 Host 侧实现（阶段 4 界面债：查看 / 定位 / 还原）。
///
/// ### 三条纪律
///
/// <list type="number">
/// <item><b>查看是只读的</b>：<see cref="ListAsync"/> 与 <see cref="InspectAsync"/> 只读回收区目录，
/// **不移动、不删除、不推进基线**。用户打开界面看一眼不会产生任何写。</item>
/// <item><b>还原是显式动作</b>：<see cref="RestoreAsync"/> 是这里唯一的写操作，
/// 走的是 <see cref="RecycleArea.MoveOutAsync"/>（与引擎恢复器同一段端点原语，
/// 不另写一套搬运逻辑）。</item>
/// <item><b>绝不覆盖</b>：目标已存在时一律拒绝 —— 端点的 <c>MoveFromRecycleAsync</c> 已经
/// 硬拒绝（<c>File.Exists(target)</c> → <c>PermanentIo</c>），这里**不重写**那段判断，
/// 只把它翻译成可读原因。档位与 KeepBoth「落点被占就递增、绝不覆盖」一致。</item>
/// </list>
///
/// ### 回收区是逐侧的
///
/// 回收根是 <c>&lt;该侧数据目录&gt;/recycle</c>（<see cref="IFileSystemEndpoint.RecycleRootPath"/>），
/// A/B 各一个（NAS 侧必须落在同一共享里，否则搬进回收区就变成跨卷复制，WORKLOG §34）。
/// 所以列表要么只看一侧，要么两侧按 A→B 顺序合并 —— **每条都带 Side**，绝不混成一条无名清单。
///
/// ### 分页是真分页
///
/// 枚举是流式的，只把「offset..offset+limit」这一段留在内存里，
/// 总数只在流里累加计数。内存与回收区条目数无关（除了当前这一页）。
///
/// ### 已知限制：还原目标是「推定目标」
///
/// 见 <see cref="RestoreRecycleEntryRequest"/> 的说明：回收区布局只存 basename，
/// 原相对路径已经丢了，所以默认目标只能是「该侧 root 下的 basename」，
/// 界面必须明说这是推定、并允许用户改。这里不替用户猜。
/// </summary>
public sealed class RecycleCenterService
{
    /// <summary>一次列表最多覆盖多少条（翻页深度上限，防止一次请求把整库扫穿）。</summary>
    public const int MaxScanEntries = 200_000;

    private readonly string _dataRoot;
    private readonly TaskStore _store;

    /// <summary>构造服务。</summary>
    /// <param name="dataRoot">全局数据根目录。</param>
    public RecycleCenterService(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        _dataRoot = Path.GetFullPath(dataRoot);
        _store = new TaskStore(_dataRoot);
    }

    // ---------------------------------------------------------------- 列举（只读）

    /// <summary>
    /// 取回收区的一页（**只读**）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="side">只看某一侧（<c>a</c>/<c>b</c>）；null = 两侧合并。</param>
    /// <param name="offset">起始下标。</param>
    /// <param name="limit">本页最多多少条。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="TaskConfigurationException">任务不存在。</exception>
    public async Task<(PagedResult<RecycleEntryInfo> Page, RecycleSummary Summary)> ListAsync(
        string taskId,
        string? side,
        int offset,
        int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        // 任务必须存在：不存在就别给「0 个条目」—— 那会被读成「回收区是空的」。
        var definition = TaskLoader.LoadOrThrow(_store, taskId);
        var task = TaskLoader.BuildOrThrow(definition, TaskStateRoot(taskId));

        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Max(1, limit);

        var endpoints = SelectEndpoints(task, side);

        var sides = new List<string>();
        var items = new List<RecycleEntryInfo>(Math.Min(safeLimit, 256));
        var total = 0;
        long totalBytes = 0;
        var anyAvailable = false;
        var scanned = 0;

        foreach (var (label, endpoint) in endpoints)
        {
            var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = StateRootOf(endpoint) });

            if (!area.IsAvailable)
            {
                // 没有回收根 = 该侧不具备回收语义（没配数据目录）。
                // 这一条要如实出现在摘要里，而不是假装「这里没有条目」。
                continue;
            }

            anyAvailable = true;
            sides.Add(label);

            if (!Directory.Exists(area.RootPath))
            {
                // 回收区还没建起来：正常状态（一次删除都没发生过），不是错误。
                continue;
            }

            await foreach (var entry in area.EnumerateAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                scanned++;

                var index = total++;

                totalBytes += entry.Length;

                // ★ 真分页：只把这一页装进内存，其余只在流里过一遍计数。
                if (index >= safeOffset && items.Count < safeLimit)
                {
                    items.Add(ToInfo(label, entry));
                }

                if (scanned >= MaxScanEntries)
                {
                    // 翻页深度上限：与其把整个回收区扫穿，不如如实告知。
                    break;
                }
            }
        }

        var page = new PagedResult<RecycleEntryInfo>
        {
            Items = items,
            TotalCount = total,
            Offset = safeOffset,
            Limit = safeLimit,
        };

        return (page, new RecycleSummary
        {
            AvailableSides = sides,
            TotalCount = total,
            TotalBytes = totalBytes,
            Note = BuildNote(sides, anyAvailable, total, totalBytes, scanned) + LegacyNote(taskId),
        });
    }

    // ---------------------------------------------------------------- 单条目（只读）

    /// <summary>
    /// 查一个回收区条目（**只读**，会真的 <c>InspectAsync</c> 一次）。
    ///
    /// 与列表里的 <see cref="RecycleEntryInfo.Kind"/> 分开说：列表里的 Kind 来自枚举，
    /// 这里来自实地探查；两者不一致时以实地为准并如实告知（条目可能刚被清理策略删掉）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="side">所属侧。</param>
    /// <param name="recyclePath">回收区路径（相对回收根）。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<GetRecycleEntryResponse> InspectAsync(
        string taskId,
        string side,
        string recyclePath,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        if (!RecyclePath.TryParse(recyclePath, out var path))
        {
            return new GetRecycleEntryResponse
            {
                Ok = false,
                Error = $"回收区路径不合法：{recyclePath}（应形如 20260102/op-1/x.txt）。",
                ActualKind = "Missing",
                Note = "回收区路径不合法，无法定位条目。",
            };
        }

        var (label, endpoint, error) = ResolveSide(taskId, side);

        if (endpoint is null)
        {
            return new GetRecycleEntryResponse
            {
                Ok = false,
                Error = error,
                ActualKind = "Missing",
                Note = error!,
            };
        }

        var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = StateRootOf(endpoint) });

        var metadata = await area.InspectAsync(path, ct).ConfigureAwait(false);

        if (metadata is null)
        {
            return new GetRecycleEntryResponse
            {
                Entry = null,
                ActualKind = "Missing",
                Restorable = false,
                Note = "这条记录已经不在回收区里了（可能已被保留策略清理）。界面上看到的是列表快照，"
                    + "以本结果为准。",
            };
        }

        var kind = metadata.Kind == EntryKind.Directory ? "Directory" : "File";

        var entry = new RecycleEntryInfo
        {
            Side = label,
            RecyclePath = path.Value,
            OriginalName = path.OriginalName,
            OperationId = path.OperationId,
            CreatedAtUtc = metadata.LastWriteTimeUtc,
            Length = metadata.Length,
            Kind = kind,
            SuggestedTarget = path.OriginalName,
        };

        var isPlaceholder = metadata.Kind == EntryKind.Directory;

        return new GetRecycleEntryResponse
        {
            Entry = entry,
            ActualKind = kind,

            // 占位目录同样可还原（它代表一个被删掉的空目录）；
            // 它**不是**只读项 —— 别把 Length=0 当成「没东西」。
            Restorable = true,
            Note = isPlaceholder
                ? "这是空目录回收留下的占位目录：还原会在目标位置重建这个空目录。"
                : "实体文件，还原会把文件搬回正式路径。",
        };
    }

    // ---------------------------------------------------------------- 还原（写）

    /// <summary>
    /// 把一条回收区条目还原到正式路径（**唯一的写操作**，用户已二次确认）。
    ///
    /// 三道闸：
    /// <list type="number">
    /// <item>回收区路径必须合法（<see cref="RecyclePath.TryParse"/>，挡多级/非法字符）；</item>
    /// <item>目标必须是合法**相对**路径（挡 <c>..</c>、绝对路径、盘符、通配符），
    /// 且不得是状态目录或同步 root 本身 —— 还原到数据目录等于把垃圾塞进状态区；</item>
    /// <item>目标已存在由端点硬拒绝（<c>File.Exists</c> → <c>PermanentIo</c>），
    /// 这里只翻译，不重写那段判断。</item>
    /// </list>
    ///
    /// 失败语义：**要么全成、要么全不动**。端点的搬运是一次 <c>File.Move</c>
    /// （同卷改名，原子）；任何拒绝都发生在移动**之前**，源文件仍在回收区原处。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="side">所属侧。</param>
    /// <param name="recyclePath">回收区路径（相对回收根）。</param>
    /// <param name="targetPath">目标路径（相对该侧同步 root，推定值由用户确认或修改）。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<RestoreRecycleEntryResponse> RestoreAsync(
        string taskId,
        string side,
        string recyclePath,
        string targetPath,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        if (!RecyclePath.TryParse(recyclePath, out var path))
        {
            return Refuse("TargetInvalid", $"回收区路径不合法：{recyclePath}（应形如 20260102/op-1/x.txt）。");
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            // ★ 不允许「空目标 = 恢复到根目录」这种悄悄兜底。
            return Refuse(
                "TargetInvalid",
                "必须显式给出还原目标。回收区未记录原始相对路径，默认值是推定目标，请确认或修改后再还原。");
        }

        // ★ 同步 root 与数据目录的**绝对路径**要单独认出来，并给准确的原因：
        // 它们是「看起来合法、实际越界」的一类错误。只说「不合法」会让用户去猜。
        if (IsAbsolute(targetPath))
        {
            return Refuse(
                "TargetInvalid",
                $"还原目标必须是相对路径（相对该侧同步 root），收到绝对路径：{targetPath}。");
        }

        if (!RelativePath.TryCreate(targetPath, out var target))
        {
            var validation = PathValidator.ValidateRelative(targetPath);

            return Refuse(
                "TargetInvalid",
                $"还原目标不合法：{targetPath}（{validation.Error} {validation.Detail}）。"
                    + "目标必须是该侧同步 root 下的相对路径，不能有 .. 或盘符。");
        }

        if (target.IsRoot)
        {
            return Refuse("TargetInvalid", "还原目标不能是同步 root 本身。");
        }

        var (label, endpoint, error) = ResolveSide(taskId, side);

        if (endpoint is null)
        {
            return Refuse("Failed", error!);
        }

        // ★ 不得落进状态目录：还原到数据目录里等于把用户数据塞进状态区，
        // 那里会被扫描器/清理器当成自己的东西，用户也永远找不到它。
        var overlap = CheckTargetAgainstState(endpoint, target);
        if (overlap is not null)
        {
            return Refuse("TargetInvalid", overlap);
        }

        var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = StateRootOf(endpoint) });

        // 搬之前先确认「确实在回收区里」：不在就别让端点去猜。
        var metadata = await area.InspectAsync(path, ct).ConfigureAwait(false);

        if (metadata is null)
        {
            return Refuse("NotInRecycle", $"回收区里找不到这条记录：{path.Value}（可能已被保留策略清理）。");
        }

        var moved = await area.MoveOutAsync(path, target, ct).ConfigureAwait(false);

        if (moved.Succeeded)
        {
            var what = metadata.Kind == EntryKind.Directory ? "空目录" : "文件";

            return new RestoreRecycleEntryResponse
            {
                Succeeded = true,
                Message = $"已从回收区还原{what}「{path.OriginalName}」到 {label.ToUpperInvariant()} 侧「{target.Value}」。",
            };
        }

        // 端点拒绝：**不重写**它的判断，只翻译成用户能看懂的原因。
        var refusal = moved.ErrorKind switch
        {
            EndpointErrorKind.NotFound => "NotInRecycle",
            EndpointErrorKind.PermanentIo => "TargetExists",
            _ => "Failed",
        };

        var message = refusal switch
        {
            "TargetExists" => $"目标「{target.Value}」已存在，拒绝覆盖（本工具从不覆盖已有文件）。"
                + "源文件仍在回收区原处，没有被移动。可以改一个目标路径再试。",
            "NotInRecycle" => $"回收区里找不到这条记录：{path.Value}。源文件没有被移动。",
            _ => $"还原失败：{moved.ErrorMessage ?? moved.ErrorKind?.ToString() ?? "未知原因"}。"
                + "源文件仍在回收区原处，没有被移动。",
        };

        return Refuse(refusal, message);
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>判断一个目标文本是不是绝对路径（含盘符或 UNC）。</summary>
    private static bool IsAbsolute(string path)
    {
        var normalized = path.Replace('\\', '/');

        return normalized.StartsWith('/')
            || (normalized.Length >= 2 && normalized[1] == ':');
    }

    /// <summary>构造一个「被拒绝」的应答（成功标志恒为 false）。</summary>
    private static RestoreRecycleEntryResponse Refuse(string kind, string message) => new()
    {
        Succeeded = false,
        RefusalKind = kind,
        Message = message,
    };

    /// <summary>按请求选端点：指定了侧就只取那一侧，否则 A→B。</summary>
    private static List<(string Label, IFileSystemEndpoint Endpoint)> SelectEndpoints(SyncTask task, string? side)
    {
        var all = new List<(string, IFileSystemEndpoint)>
        {
            ("a", task.EndpointA),
            ("b", task.EndpointB),
        };

        if (string.IsNullOrWhiteSpace(side))
        {
            return all;
        }

        var wanted = side.Trim().ToLowerInvariant();

        return all.Where(pair => pair.Item1 == wanted).ToList();
    }

    /// <summary>把侧名解析成端点；侧名不合法或端点不可用时返回可读错误。</summary>
    private (string Label, IFileSystemEndpoint? Endpoint, string? Error) ResolveSide(string taskId, string side)
    {
        if (!string.Equals(side, "a", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(side, "b", StringComparison.OrdinalIgnoreCase))
        {
            return (side, null, $"side 只能是 a 或 b（收到 '{side}'）。");
        }

        var label = side.ToLowerInvariant();

        var definition = TaskLoader.LoadOrThrow(_store, taskId);
        var task = TaskLoader.BuildOrThrow(definition, TaskStateRoot(taskId));

        var endpoint = label == "a" ? task.EndpointA : task.EndpointB;

        var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = StateRootOf(endpoint) });

        return area.IsAvailable
            ? (label, endpoint, null)
            : (label, null, $"{label.ToUpperInvariant()} 侧没有配置数据目录，不具备回收语义。");
    }

    /// <summary>
    /// 检查还原目标有没有落进「状态区」。
    ///
    /// 两件事都要挡：
    /// <list type="number">
    /// <item>目标是该侧状态目录内的路径 —— 还原进去等于把用户数据塞进状态区；</item>
    /// <item>目标是同步 root 的**上层**（<c>..</c> 已被 <see cref="RelativePath"/> 挡掉，
    /// 这里是兜底：<c>RelativePath</c> 是相对 root 的，天然出不去）。
    /// 真正要挡的是「目标是 root 本身」（已在调用前判过 <c>IsRoot</c>）。</item>
    /// </list>
    ///
    /// 返回 null 表示可以还原，否则返回可读原因。
    /// </summary>
    private static string? CheckTargetAgainstState(IFileSystemEndpoint endpoint, RelativePath target)
    {
        var stateRoot = StateRootOf(endpoint);

        if (string.IsNullOrEmpty(stateRoot))
        {
            return null;
        }

        var root = endpoint.Descriptor.CanonicalRootPath;

        if (string.IsNullOrEmpty(root))
        {
            return null;
        }

        var absolute = Path.GetFullPath(
            Path.Combine(root, target.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar)));

        var state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateRoot));

        if (string.Equals(absolute, state, StringComparison.OrdinalIgnoreCase)
            || absolute.StartsWith(state + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return $"还原目标「{target.Value}」落在数据目录内（{state}），拒绝还原。"
                + "数据目录是工具自己的状态区，用户数据放进去既会被误清理，也找不到。";
        }

        // 回收区目录本身也不许当还原目标（那是「把回收区搬进回收区」）。
        var recycleRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(state, ReservedPaths.RecycleDirectoryName)));

        if (string.Equals(absolute, recycleRoot, StringComparison.OrdinalIgnoreCase)
            || absolute.StartsWith(recycleRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return $"还原目标「{target.Value}」落在回收区内（{recycleRoot}），拒绝还原。";
        }

        return null;
    }

    /// <summary>端点的数据目录（回收根是它的子目录）。</summary>
    private static string StateRootOf(IFileSystemEndpoint endpoint) => endpoint.Descriptor.StateRootPath;

    /// <summary>回收条目 → 展示行。</summary>
    private static RecycleEntryInfo ToInfo(string label, RecycleEntry entry) => new()
    {
        Side = label,
        RecyclePath = entry.Path.Value,
        OriginalName = entry.Path.OriginalName,
        OperationId = entry.Path.OperationId,
        CreatedAtUtc = entry.CreatedAtUtc,
        Length = entry.Length,
        Kind = entry.Kind == EntryKind.Directory ? "Directory" : "File",

        // ★ 推定目标：回收区没记原相对路径，这里只给 basename。
        SuggestedTarget = entry.Path.OriginalName,
    };

    /// <summary>摘要里的一行说明：把「推定目标」这条限制说在明面上。</summary>
    private static string BuildNote(
        IReadOnlyList<string> sides,
        bool anyAvailable,
        int total,
        long totalBytes,
        int scanned)
    {
        if (!anyAvailable)
        {
            return "这个任务的 A/B 两侧都没有配置数据目录，因此不具备回收语义（删除不下回收区）。";
        }

        var scope = sides.Count == 2 ? "A+B 两侧" : sides[0].ToUpperInvariant() + " 侧";

        if (total == 0)
        {
            return $"{scope}回收区是空的。";
        }

        var note = $"{scope}共 {total} 个条目、{FormatBytes(totalBytes)}。按「由旧到新」排列。"
            + "回收区只记录了原名（不含原目录层级），还原时给出的目标是推定值，请在确认前核对。";

        if (scanned >= MaxScanEntries)
        {
            note += $"（已扫描到上限 {MaxScanEntries} 条，更早的条目未纳入统计。）";
        }

        return note;
    }

    /// <summary>
    /// 旧回收区位置的提示（2026-12-19 落点改造之后）。
    ///
    /// 改造前回收区在「任务状态目录」里（<c>&lt;data-root&gt;\tasks\&lt;id&gt;\recycle</c>），
    /// 改造后落在**同步 root 内**的 <c>.filesync-trash</c>。旧位置里的旧版本**不会被自动搬**
    /// （跨卷搬 = 复制 + 删除，正是要避免的事），也不会再被清理策略管到；
    /// 但必须告诉用户它在哪 —— 否则会以为「文件凭空消失了」。
    /// </summary>
    private string LegacyNote(string taskId)
    {
        var legacyRoot = Path.Combine(TaskStateRoot(taskId), ReservedPaths.RecycleDirectoryName);

        if (!Directory.Exists(legacyRoot))
        {
            return string.Empty;
        }

        var count = 0;

        foreach (var _ in Directory.EnumerateFiles(legacyRoot, "*", SearchOption.AllDirectories))
        {
            if (++count >= 10_000)
            {
                break;
            }
        }

        if (count == 0)
        {
            return string.Empty;
        }

        return $"（旧位置 {legacyRoot} 里还有 {count} 个旧版本：回收区已改到同步 root 内的 .filesync-trash，"
            + "旧位置不再清理也不再生效，请自行取回或删除。）";
    }

    /// <summary>字节数的人话表示。</summary>
    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024L * 1024)
        {
            return $"{bytes / 1024.0:0.#} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):0.#} MB";
        }

        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    /// <summary>任务状态目录（与 <c>TaskWorkspace</c> 用的是同一个）。</summary>
    private string TaskStateRoot(string taskId) => Path.Combine(_dataRoot, "tasks", taskId);
}
