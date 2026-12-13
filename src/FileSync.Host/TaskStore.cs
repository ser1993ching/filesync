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
            document = JsonSerializer.Deserialize<TaskStoreDocument>(File.ReadAllText(_path), JsonOptions);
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

    /// <summary>按任务 id 查找（大小写不敏感）。</summary>
    public TaskDefinition? Find(string taskId)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        return Load().FirstOrDefault(task =>
            string.Equals(task.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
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
