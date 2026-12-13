using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Model;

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
            endpointA = EndpointFactory.Create(definition.RootA, stateRoot);
            endpointB = EndpointFactory.Create(definition.RootB, stateRoot);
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
