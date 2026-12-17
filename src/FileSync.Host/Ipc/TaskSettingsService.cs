using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;

namespace FileSync.Host.Ipc;

/// <summary>
/// 设置页的 Host 侧实现（T4.5）：排除规则的增删。
///
/// ### 写入纪律
///
/// <list type="bullet">
/// <item><b>写入前必须校验</b>：规则写法非法 → 拒绝并给出可读原因，**不写盘**；</item>
/// <item><b>写盘走任务仓库</b>：原子写（<see cref="TaskStore"/> 的既有机制），
/// 不自己拼 JSON；</item>
/// <item><b>回读确认</b>：写完把任务清单读回来，确认新规则真的在里面 ——
/// 「以为写进去了」和「没写进去」同样危险。</item>
/// </list>
///
/// ### ★ 排除规则绝不产生删除结论
///
/// 这里只是**配置**的增删，不碰任何数据。规则一旦生效，
/// 命中的路径在判定表里等价于「不存在」（见 <see cref="ExcludeRuleSet"/>）。
/// 换句话说：**加一条规则最多让某些文件不再同步，绝不会多删任何东西**。
/// </summary>
public sealed class TaskSettingsService
{
    private readonly TaskStore _store;

    /// <summary>构造服务。</summary>
    /// <param name="dataRoot">全局数据根目录。</param>
    public TaskSettingsService(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        _store = new TaskStore(dataRoot);
    }

    /// <summary>读任务设置（只读）。</summary>
    /// <param name="taskId">任务 id。</param>
    public TaskSettings GetSettings(string taskId)
    {
        var definition = Load(taskId);

        return ToSettings(definition);
    }

    /// <summary>
    /// 新增一条排除规则。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="pattern">规则写法。</param>
    /// <returns>写入后的设置；失败时 <c>Error</c> 非空且**什么都没写</c>。</returns>
    public (TaskSettings? Settings, string? Error) AddExcludeRule(string taskId, string pattern)
    {
        var definition = Load(taskId);

        if (!ExcludeRuleSet.TryParse(pattern, out var rule, out var error))
        {
            return (null, $"排除规则写法不合法：{error}");
        }

        var exists = definition.Exclude.Any(item =>
            string.Equals(item, rule.Pattern, StringComparison.Ordinal));

        if (exists)
        {
            // 重复添加是幂等的：直接回当前设置，不报错也不重复写。
            return (ToSettings(definition), null);
        }

        var updated = definition with { Exclude = [.. definition.Exclude, rule.Pattern] };

        return (Write(taskId, updated, out var writeError) ? ToSettings(updated) : null, writeError);
    }

    /// <summary>
    /// 删除一条排除规则。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="pattern">规则写法（与写入时一致）。</param>
    /// <returns>写入后的设置；失败时 <c>Error</c> 非空且**什么都没写</c>。</returns>
    public (TaskSettings? Settings, string? Error) RemoveExcludeRule(string taskId, string pattern)
    {
        var definition = Load(taskId);

        var remaining = definition.Exclude
            .Where(item => !string.Equals(item, pattern.Trim(), StringComparison.Ordinal))
            .ToList();

        if (remaining.Count == definition.Exclude.Count)
        {
            // 失败 = 什么都没做：返回 null（而不是「当前设置 + 错误」，
            // 免得调用方把「没删成」当成「删成了」）。
            return (null, $"没有这条排除规则：{pattern}");
        }

        var updated = definition with { Exclude = remaining };

        return (Write(taskId, updated, out var writeError) ? ToSettings(updated) : null, writeError);
    }

    /// <summary>读出任务定义（不存在 → 可读失败）。</summary>
    private TaskDefinition Load(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new TaskConfigurationException("任务 id 不能为空。");
        }

        var definition = _store.Find(taskId)
            ?? throw new TaskConfigurationException($"任务不存在：{taskId}");

        return definition;
    }

    /// <summary>写回任务定义并回读确认。</summary>
    private bool Write(string taskId, TaskDefinition definition, out string? error)
    {
        try
        {
            _store.Update(definition);
        }
        catch (TaskStoreException ex)
        {
            error = $"写入任务配置失败：{ex.Message}";
            return false;
        }
        catch (IOException ex)
        {
            error = $"写入任务配置失败（数据目录不可写）：{ex.Message}";
            return false;
        }

        // 回读确认：写进去才算数。
        var reloaded = _store.Find(taskId);

        if (reloaded is null)
        {
            error = "写入后读不回来：任务清单可能已被别的进程改掉。";
            return false;
        }

        if (!reloaded.Exclude.SequenceEqual(definition.Exclude, StringComparer.Ordinal))
        {
            error = "写入后读回来的排除规则与预期不一致，已放弃（请重试）。";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>任务定义 → 设置视图。</summary>
    private static TaskSettings ToSettings(TaskDefinition definition) => new()
    {
        TaskId = definition.TaskId,
        Name = definition.Name,
        RootA = definition.RootA,
        RootB = definition.RootB,
        Direction = definition.Direction,
        ConflictPolicy = definition.ConflictPolicy,
        DeleteModeA = definition.DeleteModeA,
        DeleteModeB = definition.DeleteModeB,
        ExcludeRules = definition.Exclude,
    };
}
