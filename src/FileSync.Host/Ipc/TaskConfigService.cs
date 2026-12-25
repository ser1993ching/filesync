using System.Globalization;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Host.Commands;
using FileSync.Platform.Windows.Credentials;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Host.Ipc;

/// <summary>
/// 任务配置的 Host 侧实现（精简 UI 的配置读写）。
///
/// ### 纪律
///
/// <list type="number">
/// <item><b>写入前校验</b>：走与 CLI <c>task add</c> 同一套 <see cref="TaskValidation"/>，
/// 以及同一套审计 / 排除规则 / 凭据校验；不合法就拒绝，什么都不写；</item>
/// <item><b>写盘走仓库</b>：<see cref="TaskStore"/> 的原子写，不自己拼 JSON；</item>
/// <item><b>回读确认</b>：写完把清单读回来逐字段比对，一致才算成功；</item>
/// <item><b>只碰配置</b>：删除只从任务清单里移除定义，**不删同步目录、不删任务状态目录**。</item>
/// </list>
/// </summary>
public sealed class TaskConfigService
{
    private readonly string _dataRoot;
    private readonly TaskStore _store;

    /// <summary>构造服务。</summary>
    /// <param name="dataRoot">全局数据根目录。</param>
    public TaskConfigService(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        _dataRoot = Path.GetFullPath(dataRoot);
        _store = new TaskStore(_dataRoot);
    }

    /// <summary>读一条任务的完整配置。</summary>
    /// <param name="taskId">任务 id。</param>
    public TaskConfig Get(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new TaskConfigurationException("任务 id 不能为空。");
        }

        var definition = _store.Find(taskId)
            ?? throw new TaskConfigurationException($"任务不存在：{taskId}");

        return ToConfig(definition);
    }

    /// <summary>
    /// 新增或更新一条任务配置。
    /// </summary>
    /// <param name="config">配置（<see cref="TaskConfig.TaskId"/> 为空 = 新建）。</param>
    /// <param name="created">true = 新建，false = 更新。</param>
    /// <returns>落盘并回读确认后的完整配置。</returns>
    /// <exception cref="TaskConfigurationException">配置不合法或任务不存在。</exception>
    public TaskConfig Save(TaskConfig config, out bool created)
    {
        ArgumentNullException.ThrowIfNull(config);

        var name = (config.Name ?? string.Empty).Trim();

        if (name.Length == 0)
        {
            throw new TaskConfigurationException("任务名不能为空。");
        }

        var rootA = (config.RootA ?? string.Empty).Trim();
        var rootB = (config.RootB ?? string.Empty).Trim();

        if (rootA.Length == 0 || rootB.Length == 0)
        {
            throw new TaskConfigurationException("A / B 两侧同步 root 都不能为空。");
        }

        if (config.MaxTransferConcurrency < 1)
        {
            throw new TaskConfigurationException(
                $"传输并发上限必须 ≥ 1（当前是 {config.MaxTransferConcurrency}）。");
        }

        if (!AuditOptions.TryParseCli(
                config.AuditIntervalText,
                config.AuditMaxRuns?.ToString(CultureInfo.InvariantCulture),
                out var auditInterval,
                out var auditMaxRuns,
                out var auditError))
        {
            throw new TaskConfigurationException(auditError!);
        }

        var excludes = config.Exclude ?? [];
        if (excludes.Count > 0 && !ExcludeRuleSet.TryValidateAll(excludes, out var excludeError))
        {
            throw new TaskConfigurationException(excludeError!);
        }

        var credentialA = NormalizeCredentialTarget(config.CredentialTargetA);
        var credentialB = NormalizeCredentialTarget(config.CredentialTargetB);

        if (credentialA is not null && !WindowsPathIdentity.IsRemote(rootA))
        {
            throw new TaskConfigurationException(
                $"A 侧凭据只能用于远端共享，A 侧「{rootA}」是本地路径（本地卷没有 SMB 会话）。");
        }

        if (credentialB is not null && !WindowsPathIdentity.IsRemote(rootB))
        {
            throw new TaskConfigurationException(
                $"B 侧凭据只能用于远端共享，B 侧「{rootB}」是本地路径（本地卷没有 SMB 会话）。");
        }

        var requestedId = (config.TaskId ?? string.Empty).Trim();
        var isNew = requestedId.Length == 0;

        if (isNew)
        {
            requestedId = TaskCommands.GenerateTaskId(name);
        }
        else
        {
            ValidateTaskId(requestedId);
            var existing = _store.Find(requestedId);
            if (existing is null)
            {
                isNew = true;
            }
            else
            {
                // 更新时沿用清单里已有的 id 写法（大小写不敏感比较下保持原样）。
                requestedId = existing.TaskId;
            }
        }

        var definition = new TaskDefinition
        {
            TaskId = requestedId,
            Name = name,
            RootA = Path.GetFullPath(rootA),
            RootB = Path.GetFullPath(rootB),
            Direction = config.Direction,
            ConflictPolicy = config.ConflictPolicy,
            DeleteModeA = config.DeleteModeA,
            DeleteModeB = config.DeleteModeB,
            AcknowledgeUnrecoverableDeletes = config.AcknowledgeUnrecoverableDeletes,
            StateRootA = NormalizeOptionalPath(config.StateRootA),
            StateRootB = NormalizeOptionalPath(config.StateRootB),
            RecycleCleanupA = config.RecycleCleanupA,
            RecycleCleanupB = config.RecycleCleanupB,
            StateDirectory = config.StateDirectory,
            JournalCompactThresholdMb = config.JournalCompactThresholdMb,
            AuditReportRetention = config.AuditReportRetention,
            MaxTransferConcurrency = config.MaxTransferConcurrency,
            AuditIntervalTicks = auditInterval?.Ticks,
            AuditIntervalText = auditInterval is { } parsedInterval
                ? AuditOptions.FormatDuration(parsedInterval)
                : null,
            AuditMaxRuns = auditMaxRuns,
            CredentialTargetA = credentialA,
            CredentialTargetB = credentialB,
            Lease = config.Lease,
            AutoSync = config.AutoSync,
            Exclude = [.. excludes],
        };

        var stateRoot = Path.Combine(_dataRoot, "tasks", definition.TaskId);

        TaskValidation.Validate(definition, stateRoot);

        if (isNew)
        {
            _store.Add(definition);
        }
        else
        {
            _store.Update(definition);
        }

        var reloaded = _store.Find(definition.TaskId);

        if (reloaded is null)
        {
            throw new TaskConfigurationException("写入后读不回来：任务清单可能已被别的进程改掉。");
        }

        var saved = ToConfig(reloaded);

        if (!SameConfig(saved, ToConfig(definition)))
        {
            throw new TaskConfigurationException("写入后读回来的配置与预期不一致，请重试。");
        }

        created = isNew;
        return saved;
    }

    /// <summary>
    /// 删除一条任务配置。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <returns>人话说明（写清只删了配置）。</returns>
    public string Delete(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new TaskConfigurationException("任务 id 不能为空。");
        }

        if (!_store.Remove(taskId))
        {
            throw new TaskConfigurationException($"任务不存在：{taskId}");
        }

        return $"已删除任务配置「{taskId}」。同步目录与任务状态数据没有被删除。";
    }

    /// <summary>任务定义 → 配置视图。</summary>
    public static TaskConfig ToConfig(TaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return new TaskConfig
        {
            TaskId = definition.TaskId,
            Name = definition.Name,
            RootA = definition.RootA,
            RootB = definition.RootB,
            Direction = definition.Direction,
            ConflictPolicy = definition.ConflictPolicy,
            DeleteModeA = definition.DeleteModeA,
            DeleteModeB = definition.DeleteModeB,
            AcknowledgeUnrecoverableDeletes = definition.AcknowledgeUnrecoverableDeletes,
            StateRootA = definition.StateRootA,
            StateRootB = definition.StateRootB,
            RecycleCleanupA = definition.RecycleCleanupA,
            RecycleCleanupB = definition.RecycleCleanupB,
            StateDirectory = definition.StateDirectory,
            JournalCompactThresholdMb = definition.JournalCompactThresholdMb,
            MaxTransferConcurrency = definition.MaxTransferConcurrency,
            AuditIntervalText = definition.AuditIntervalText,
            AuditMaxRuns = definition.AuditMaxRuns,
            CredentialTargetA = definition.CredentialTargetA,
            CredentialTargetB = definition.CredentialTargetB,
            Lease = definition.Lease,
            AutoSync = definition.AutoSync,
            Exclude = definition.Exclude,
        };
    }

    private static void ValidateTaskId(string taskId)
    {
        if (taskId.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || taskId is "." or ".."
            || taskId.Contains("..", StringComparison.Ordinal))
        {
            throw new TaskConfigurationException($"任务 id 含有非法字符：{taskId}");
        }
    }

    private static string? NormalizeCredentialTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();

        return trimmed.StartsWith(WindowsCredentialStore.TargetPrefix, StringComparison.Ordinal)
            ? trimmed
            : WindowsCredentialStore.TargetForEndpoint(trimmed);
    }

    private static string? NormalizeOptionalPath(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());

    /// <summary>回收区策略比较：两个都空 = 相同；一个空一个不空 = 不同（null = 用默认值）。</summary>
    private static bool SameRecyclePolicy(RecycleCleanupPolicy? left, RecycleCleanupPolicy? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Enabled == right.Enabled
            && left.MaxBytes == right.MaxBytes
            && left.RetentionDays == right.RetentionDays
            && left.MaxEntriesPerRun == right.MaxEntriesPerRun;
    }

    /// <summary>状态目录策略比较：两个都空 = 相同；一个空一个不空 = 不同（null = 用默认值）。</summary>
    private static bool SameStateDirectoryPolicy(StateDirectoryPolicy? left, StateDirectoryPolicy? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.MaxTotalBytes == right.MaxTotalBytes
            && left.MinimumAgeMinutes == right.MinimumAgeMinutes
            && left.MaxFilesPerPass == right.MaxFilesPerPass;
    }

    /// <summary>审计报告保留策略比较：两个都空 = 相同；一空一不空 = 不同（null = 用默认值）。</summary>
    private static bool SameAuditReportRetention(AuditReportRetentionPolicy? left, AuditReportRetentionPolicy? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.MaxReports == right.MaxReports
            && left.MaxAgeDays == right.MaxAgeDays;
    }

    private static bool SameConfig(TaskConfig left, TaskConfig right) =>
        string.Equals(left.TaskId, right.TaskId, StringComparison.Ordinal)
        && string.Equals(left.Name, right.Name, StringComparison.Ordinal)
        && string.Equals(left.RootA, right.RootA, StringComparison.Ordinal)
        && string.Equals(left.RootB, right.RootB, StringComparison.Ordinal)
        && left.Direction == right.Direction
        && left.ConflictPolicy == right.ConflictPolicy
        && left.DeleteModeA == right.DeleteModeA
        && left.DeleteModeB == right.DeleteModeB
        && left.AcknowledgeUnrecoverableDeletes == right.AcknowledgeUnrecoverableDeletes
        && string.Equals(left.StateRootA, right.StateRootA, StringComparison.Ordinal)
        && string.Equals(left.StateRootB, right.StateRootB, StringComparison.Ordinal)
        && SameRecyclePolicy(left.RecycleCleanupA, right.RecycleCleanupA)
        && SameRecyclePolicy(left.RecycleCleanupB, right.RecycleCleanupB)
        && SameStateDirectoryPolicy(left.StateDirectory, right.StateDirectory)
        && SameAuditReportRetention(left.AuditReportRetention, right.AuditReportRetention)
        && left.MaxTransferConcurrency == right.MaxTransferConcurrency
        && string.Equals(left.AuditIntervalText, right.AuditIntervalText, StringComparison.Ordinal)
        && left.AuditMaxRuns == right.AuditMaxRuns
        && string.Equals(left.CredentialTargetA, right.CredentialTargetA, StringComparison.Ordinal)
        && string.Equals(left.CredentialTargetB, right.CredentialTargetB, StringComparison.Ordinal)
        && left.Lease == right.Lease
        && left.AutoSync == right.AutoSync
        && left.Exclude.SequenceEqual(right.Exclude, StringComparer.Ordinal);
}
