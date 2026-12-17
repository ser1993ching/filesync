using System.Text.Json;
using System.Text.Json.Serialization;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>任务仓库的落盘格式。</summary>
public sealed class TaskStoreDocument
{
    /// <summary>格式版本；与 <see cref="TaskStore.SchemaVersion"/> 不一致时拒绝加载。</summary>
    public int SchemaVersion { get; set; } = TaskStore.SchemaVersion;

    /// <summary>任务清单。</summary>
    public List<TaskDefinition> Tasks { get; set; } = [];
}

/// <summary>任务仓库出问题（文件损坏、schema 版本不认识、任务 id 重复）。</summary>
public sealed class TaskStoreException : Exception
{
    public TaskStoreException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// 任务仓库：把任务定义持久化到 <c>&lt;data-root&gt;/tasks.json</c>。
///
/// 写文件必须**原子**：写一半断电会留下半个 JSON，下次启动整个任务列表都读不出来。
/// 做法是先写同目录的临时文件再 <see cref="File.Move(string, string, bool)"/> 覆盖替换
/// （同一卷内的替换是原子的）。
///
/// 落盘格式带 <c>schemaVersion</c>：以后改字段时，老文件要么能读、要么明确报错，
/// 不能出现「读出来是默认值、用户以为配置生效了」的情况。
/// </summary>
public sealed class TaskStore
{
    /// <summary>当前落盘格式版本。</summary>
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    /// <summary>构造任务仓库。</summary>
    /// <param name="dataRoot">全局数据根目录（任务清单落在这里）。</param>
    public TaskStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        _path = Path.Combine(Path.GetFullPath(dataRoot), "tasks.json");
    }

    /// <summary>任务清单文件路径。</summary>
    public string FilePath => _path;

    /// <summary>读取全部任务定义。</summary>
    /// <remarks>
    /// **全量物化**：一次调用把整个 <c>tasks.json</c> 反序列化成一份定义列表（10 万任务 ~35 MB 分配，
    /// 且是单个 JSON 数组，没有增量读这条路）。
    /// 调用方要么只调一次要么就不调（见 <see cref="Find"/> 的警告）。
    /// </remarks>
    /// <exception cref="TaskStoreException">文件损坏或 schema 版本不认识。</exception>
    public IReadOnlyList<TaskDefinition> Load()
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        TaskStoreDocument? document;
        try
        {
            // 流式读：不要 File.ReadAllText —— 那会先把整份文件读成一个 UTF-16 字符串
            // （10 万任务 ≈ 17 MB 文件 → ~34 MB 字符串 + 一次拷贝），再交给反序列化。
            // 直接喂 FileStream 让 JsonSerializer 边读边解析，省掉这份中间物。
            // 注意：仍然要**全量物化**（格式是单个 JSON 数组），这里省的是拷贝不是解析。
            using var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);

            document = JsonSerializer.Deserialize<TaskStoreDocument>(stream, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new TaskStoreException($"任务清单文件损坏，无法解析：{_path}（{ex.Message}）", ex);
        }

        if (document is null)
        {
            throw new TaskStoreException($"任务清单文件内容为空：{_path}");
        }

        if (document.SchemaVersion != SchemaVersion)
        {
            throw new TaskStoreException(
                $"任务清单的格式版本不受支持（文件里是 {document.SchemaVersion}，当前程序支持 {SchemaVersion}）：{_path}");
        }

        return document.Tasks;
    }

    /// <summary>
    /// 按任务 id 查找（大小写不敏感）。
    ///
    /// ★ <b>每次调用都会把整个任务清单文件全量反序列化一遍</b>（<see cref="Load"/> 没有增量读，
    /// 这是已知设计债）。所以<b>在循环里调它就是 O(N²)</b>：10 万任务时一次就是一次全量 Load，
    /// 补全 50 条摘要就把成本放大成 50 倍（实测 5 GB 级分配）。要批量查请用 <see cref="FindAll"/>（一次 Load），
    /// 要逐条处理请先把 <see cref="Load"/> 的结果拿在手上用（参 <c>PagedTaskQuery</c>）。
    /// 保留这个单参重载是因为 CLI（<c>TaskLoader.TryLoad</c>）每个进程只查一次，留着比再加一层缓存好维护；
    /// 但**它不适合任何循环**。
    /// </summary>
    public TaskDefinition? Find(string taskId)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        return Load().FirstOrDefault(task =>
            string.Equals(task.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 按一批任务 id 查找，**只反序列化一次**。
    ///
    /// 与「在循环里调 <see cref="Find"/>」的取舍：本方法把整份清单读一次、键先建索引再匹配，
    /// 时间/分配都是 O(清单大小) 一次，而循环调 <see cref="Find"/> 是 O(清单大小 × id 数)。
    /// 代价是要 id 全部先知道（拿不到「边找到边处理」）；需要那样的调用方请自己拿 <see cref="Load"/>
    /// 的结果枚举。结果按**传入顺序**返回，没找到的位置为 null，长度与 <paramref name="taskIds"/> 一致。
    /// </summary>
    /// <exception cref="TaskStoreException">文件损坏或 schema 版本不认识。</exception>
    public IReadOnlyList<TaskDefinition?> FindAll(IEnumerable<string> taskIds)
    {
        ArgumentNullException.ThrowIfNull(taskIds);

        var wanted = taskIds.ToArray();
        if (wanted.Length == 0)
        {
            return [];
        }

        // 任务仓库按大小写不敏感去重，所以索引也用大小写不敏感的比较器。
        var index = new Dictionary<string, TaskDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in Load())
        {
            index.TryAdd(task.TaskId, task);
        }

        var found = new TaskDefinition?[wanted.Length];
        for (var i = 0; i < wanted.Length; i++)
        {
            ArgumentException.ThrowIfNullOrEmpty(wanted[i]);
            found[i] = index.GetValueOrDefault(wanted[i]);
        }

        return found;
    }

    /// <summary>新增一个任务。</summary>
    /// <exception cref="TaskStoreException">任务 id 已存在。</exception>
    public void Add(TaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var tasks = Load().ToList();

        if (tasks.Any(task => string.Equals(task.TaskId, definition.TaskId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new TaskStoreException($"任务 id 已存在：{definition.TaskId}");
        }

        tasks.Add(definition);
        Save(tasks);
    }

    /// <summary>
    /// 更新一个已存在的任务（替换定义）。
    ///
    /// 与 <see cref="Add"/> 的区别：<see cref="Add"/> 拒绝重名（防误覆盖），
    /// 本方法**只**在 id 已存在时替换 —— 「更新」与「新增」必须是两个动作，
    /// 否则一次手滑就会把别的任务覆盖掉。
    /// </summary>
    /// <exception cref="TaskStoreException">任务 id 不存在。</exception>
    public void Update(TaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var tasks = Load().ToList();
        var index = tasks.FindIndex(task =>
            string.Equals(task.TaskId, definition.TaskId, StringComparison.OrdinalIgnoreCase));

        if (index < 0)
        {
            throw new TaskStoreException($"任务 id 不存在：{definition.TaskId}");
        }

        tasks[index] = definition;
        Save(tasks);
    }

    /// <summary>删除一个任务；返回是否真的删掉了。</summary>
    public bool Remove(string taskId)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        var tasks = Load().ToList();
        var removed = tasks.RemoveAll(task =>
            string.Equals(task.TaskId, taskId, StringComparison.OrdinalIgnoreCase));

        if (removed > 0)
        {
            Save(tasks);
        }

        return removed > 0;
    }

    /// <summary>原子写入任务清单。</summary>
    private void Save(IReadOnlyList<TaskDefinition> tasks)
    {
        var document = new TaskStoreDocument
        {
            SchemaVersion = SchemaVersion,
            Tasks = [.. tasks],
        };

        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);

        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(document, JsonOptions));

        // 同卷内的覆盖替换是原子的：不会出现「写了一半的 JSON」。
        AtomicFileReplace.Move(temporary, _path, overwrite: true);
    }
}
