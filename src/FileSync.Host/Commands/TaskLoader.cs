using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Engine.Model;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Host.Commands;

/// <summary>任务加载与端点装配的公共部分（sync / status / recover 共用）。</summary>
internal static class TaskLoader
{
    /// <summary>
    /// 读出任务定义。
    /// </summary>
    /// <param name="context">CLI 上下文。</param>
    /// <param name="command">命令名（写进 JSON 信封）。</param>
    /// <param name="taskId">任务 id。</param>
    /// <param name="definition">读到的定义。</param>
    /// <returns>成功返回 0；失败返回要用的退出码（并已写过错误输出）。</returns>
    public static int TryLoad(
        CliContext context,
        string command,
        string? taskId,
        out TaskDefinition? definition)
    {
        definition = null;

        if (string.IsNullOrWhiteSpace(taskId))
        {
            return CommandOutput.Fail(context, command, ExitCodes.UsageError, "必填选项缺失：--task-id。");
        }

        TaskDefinition? found;
        try
        {
            found = context.Store.Find(taskId);
        }
        catch (TaskStoreException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (IOException ex)
        {
            // 数据目录不可读 / 不可写：环境问题。
            return CommandOutput.Fail(context, command, ExitCodes.EndpointUnavailable, ex.Message);
        }

        if (found is null)
        {
            return CommandOutput.Fail(
                context,
                command,
                ExitCodes.ConfigurationInvalid,
                $"任务不存在：{taskId}");
        }

        definition = found;
        return ExitCodes.Success;
    }

    /// <summary>
    /// 解析某侧的端点数据目录并确保它存在。
    ///
    /// 只在真正要跑任务时创建（<c>task add</c> 不写用户目录，与能力探测同一原则）。
    /// </summary>
    /// <summary>
    /// 解析某一侧的**端点级状态目录**（回收区 / 隔离区落点）。
    ///
    /// 默认 = <c>&lt;root&gt;\.filesync-trash</c>（同步 root 内的保留目录）：
    /// 与被删文件**同卷** → 「移入回收区」是一次原子改名而不是复制 + 删除；
    /// 用户也看得见旧版本在哪儿（像 git 的 <c>.git</c>）。
    ///
    /// 显式配置了 <c>--state-root-a|b</c> 时用配置值（同卷要求由 <c>TaskValidation</c> 把关）。
    /// </summary>
    private static string ResolveEndpointStateRoot(string? configured, string syncRoot, string side)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            // 默认落点：root 内的保留目录。不在这里建目录 ——
            // 回收区目录等到真要回收时才建（那时才需要它存在，也不该在只读任务上写东西）。
            return Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot)), ReservedPaths.TrashDirectoryName);
        }

        var full = Path.GetFullPath(configured);

        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 共享掉线（Win32 53/59/64）→ 端点不可达；权限/其它 → 仍然是「环境不可用」。
            // 必须变成**干净的退出码 6**，而不是未处理异常把进程带崩：
            // 「NAS 掉线」是运行中最常见的状态之一，CLI 在这个状态下必须还能给出可读的回答。
            var kind = WindowsErrorClassifier.Classify(ex);

            throw new EndpointException(
                kind is EndpointErrorKind.Unknown ? EndpointErrorKind.EndpointUnavailable : kind,
                $"{side} 侧数据目录无法创建：「{full}」（{ex.Message}）。该侧共享可能已掉线或不可写。",
                innerException: ex);
        }

        return full;
    }

    /// <summary>
    /// 装配运行时任务：校验配置 → 探测端点 → 组装 <see cref="SyncTask"/>。
    /// </summary>
    /// <returns>成功返回 0；失败返回要用的退出码（并已写过错误输出）。</returns>
    public static int TryBuild(
        CliContext context,
        string command,
        TaskDefinition definition,
        out SyncTask? task)
    {
        task = null;

        var stateRoot = context.TaskStateRoot(definition.TaskId);

        try
        {
            task = BuildOrThrow(definition, stateRoot);
        }
        catch (TaskConfigurationException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (EndpointException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.EndpointUnavailable, ex.Message);
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// 读出任务定义（抛异常版）。
    ///
    /// CLI 用 <see cref="TryLoad"/>（把失败翻译成退出码 + 输出），
    /// IPC/服务侧用本方法（把失败翻译成应答里的可读错误）——
    /// **同一套装配逻辑只写一遍**，否则两边迟早会漂移。
    /// </summary>
    /// <param name="store">任务清单仓库。</param>
    /// <param name="taskId">任务 id。</param>
    /// <exception cref="TaskConfigurationException">任务不存在。</exception>
    /// <exception cref="TaskStoreException">任务清单读不出来。</exception>
    public static TaskDefinition LoadOrThrow(TaskStore store, string taskId)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        TaskDefinition? found;

        try
        {
            found = store.Find(taskId);
        }
        catch (TaskStoreException ex)
        {
            throw new TaskStoreException(ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new TaskStoreException($"数据目录不可读 / 不可写：{ex.Message}", ex);
        }

        return found ?? throw new TaskConfigurationException($"任务不存在：{taskId}");
    }

    /// <summary>
    /// 装配运行时任务（抛异常版）。
    ///
    /// 与 <see cref="TryBuild"/> 共用同一份实现；差别只在失败怎么表达。
    /// </summary>
    /// <param name="definition">任务定义。</param>
    /// <param name="stateRoot">任务状态目录。</param>
    /// <exception cref="TaskConfigurationException">配置不合法（F15 重叠等）。</exception>
    /// <exception cref="EndpointException">端点不可用。</exception>
    public static SyncTask BuildOrThrow(TaskDefinition definition, string stateRoot)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);

        TaskValidation.Validate(definition, stateRoot);

        // 端点数据目录（回收区/隔离区落点）逐侧解析：
        // 未配置时回落到任务数据目录（本地），配置了就用该侧自己的 ——
        // NAS 侧回收区必须落在同一个共享里，否则「移入回收区」是跨卷复制 + 删除（WORKLOG §34）。
        var endpointStateRootA = ResolveEndpointStateRoot(definition.StateRootA, definition.RootA, "A");
        var endpointStateRootB = ResolveEndpointStateRoot(definition.StateRootB, definition.RootB, "B");

        // 侧别要传下去：建端点这一步就可能失败（NAS 掉线时最先卡在这里），
        // 而界面要能说清「是 A 还是 B 掉了」。
        var endpointA = EndpointFactory.Create(
            definition.RootA, endpointStateRootA, definition.CredentialTargetA, side: "a");
        var endpointB = EndpointFactory.Create(
            definition.RootB, endpointStateRootB, definition.CredentialTargetB, side: "b");

        return new SyncTask
        {
            TaskId = definition.TaskId,
            Name = definition.Name,
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = definition.Direction,
            ConflictPolicy = definition.ConflictPolicy,
            DeleteModeA = definition.DeleteModeA,
            DeleteModeB = definition.DeleteModeB,

            // 回收区保留策略逐侧传递：未配置时用默认（2 GB / 120 天 / 1000 条）。
            RecycleCleanupA = definition.RecycleCleanupA ?? new RecycleCleanupPolicy(),
            RecycleCleanupB = definition.RecycleCleanupB ?? new RecycleCleanupPolicy(),
            StateDirectory = definition.StateDirectory ?? new StateDirectoryPolicy(),
            JournalCompactThresholdMb = definition.JournalCompactThresholdMb,
            // 审计报告保留策略（待办 #24 ④）：未配置时用默认（30 份 / 90 天）。
            AuditReportRetention = AuditReportRetentionPolicy.Effective(definition.AuditReportRetention),
            MaxTransferConcurrency = definition.MaxTransferConcurrency,

            // 排除规则（T4.5）：走**任务自己的**路径比较规则
            //（任一端区分大小写 → 区分；否则不区分），与扫描、判定、基线同一条规则。
            Excludes = new ExcludeRuleSet(
                definition.Exclude,
                ComparisonOf(endpointA, endpointB)),
        };
    }

    /// <summary>任务级路径比较规则：任一端区分大小写 → 区分。</summary>
    private static StringComparison ComparisonOf(
        IFileSystemEndpoint endpointA,
        IFileSystemEndpoint endpointB)
    {
        var sensitive = endpointA.Descriptor.Comparison.IsCaseSensitive
            || endpointB.Descriptor.Comparison.IsCaseSensitive;

        return sensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }
}
