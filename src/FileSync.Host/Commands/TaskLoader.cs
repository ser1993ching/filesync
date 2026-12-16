using FileSync.Abstractions.Endpoints;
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
    private static string ResolveEndpointStateRoot(string? configured, string taskStateRoot, string side)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return taskStateRoot;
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
            TaskValidation.Validate(definition, stateRoot);
        }
        catch (TaskConfigurationException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.ConfigurationInvalid, ex.Message);
        }

        IFileSystemEndpoint endpointA;
        IFileSystemEndpoint endpointB;
        try
        {
            // 端点数据目录（回收区/隔离区落点）逐侧解析：
            // 未配置时回落到任务数据目录（本地），配置了就用该侧自己的 —— NAS 侧回收区
            // 必须落在同一个共享里，否则「移入回收区」是跨卷复制 + 删除（WORKLOG §34）。
            var endpointStateRootA = ResolveEndpointStateRoot(definition.StateRootA, stateRoot, "A");
            var endpointStateRootB = ResolveEndpointStateRoot(definition.StateRootB, stateRoot, "B");

            endpointA = EndpointFactory.Create(definition.RootA, endpointStateRootA, definition.CredentialTargetA);
            endpointB = EndpointFactory.Create(definition.RootB, endpointStateRootB, definition.CredentialTargetB);
        }
        catch (EndpointException ex)
        {
            return CommandOutput.Fail(context, command, ExitCodes.EndpointUnavailable, ex.Message);
        }

        task = new SyncTask
        {
            TaskId = definition.TaskId,
            Name = definition.Name,
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = definition.Direction,
            ConflictPolicy = definition.ConflictPolicy,
            DeleteModeA = definition.DeleteModeA,
            DeleteModeB = definition.DeleteModeB,
            MaxTransferConcurrency = definition.MaxTransferConcurrency,
        };

        return ExitCodes.Success;
    }
}
