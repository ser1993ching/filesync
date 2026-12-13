using System.Text.Json.Nodes;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;
using FileSync.Engine.Sync;

namespace FileSync.Host.Commands;

/// <summary>
/// 恢复命令：<c>recover --task-id</c>。
///
/// 做的是**启动恢复**（journal 健康检查 → 重放 → 取证判定 → 幂等推进基线），
/// 与 <c>sync</c> 启动时自动跑的那一步是同一段代码。
/// 孤儿临时文件清理不在这里做（它在 <c>sync</c> 的启动序列里，恢复收敛之后才做）。
/// </summary>
public static class RecoverCommand
{
    private static readonly CommandSpec Spec = new("recover", ["task-id"], []);

    /// <summary>执行 <c>recover</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "recover", ExitCodes.UsageError, parsed.Error!);
        }

        var load = TaskLoader.TryLoad(context, "recover", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var build = TaskLoader.TryBuild(context, "recover", definition, out var task);
        if (build != ExitCodes.Success || task is null)
        {
            return build;
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);

        using var workspace = TaskWorkspace.Create(stateRoot, task);
        await workspace.InitializeAsync(ct).ConfigureAwait(false);

        var recovery = new StartupRecovery();
        RecoveryReport report;
        try
        {
            report = await recovery.RecoverAsync(task, workspace.Journal, workspace.BaseStore, ct)
                .ConfigureAwait(false);
        }
        catch (FileSync.Abstractions.Endpoints.EndpointException ex)
        {
            return CommandOutput.Fail(context, "recover", ExitCodes.EndpointUnavailable, ex.Message);
        }

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["journalHealthy"] = report.JournalHealthy,
            ["pendingOperationCount"] = report.PendingOperationCount,
            ["resolvedCount"] = report.ResolvedCount,
            ["retryableCount"] = report.RetryableCount,
            ["manualRecoveryCount"] = report.ManualRecoveryCount,
            ["baseAdvanced"] = report.BaseAdvanced,
            ["canStartMonitoring"] = report.CanStartMonitoring,
            ["requiresRescan"] = report.RequiresRescan,
        };

        var diagnostics = new JsonObject
        {
            ["dataRoot"] = context.DataRoot,
            ["stateRoot"] = stateRoot,
            ["truncatedBytes"] = report.TruncatedBytes,
            ["corruptAtOffset"] = report.CorruptAtOffset,
            ["diagnostics"] = JsonEnvelope.ToArray(report.Diagnostics),
        };

        // 需人工恢复：系统刻意不动，等人处理 —— 重试没有意义（退出码 5）。
        if (report.ManualRecoveryCount > 0 || !report.JournalHealthy)
        {
            return CommandOutput.Fail(
                context,
                "recover",
                ExitCodes.ManualInterventionRequired,
                $"恢复未收敛：{report.ManualRecoveryCount} 个操作需人工恢复"
                + (report.JournalHealthy ? string.Empty : "，且 journal 不健康"),
                diagnostics,
                result);
        }

        return CommandOutput.Succeed(
            context,
            "recover",
            result,
            diagnostics,
            lines:
            [
                $"任务 {definition.TaskId} 恢复完成",
                $"  journal 健康：{report.JournalHealthy}",
                $"  未完成操作 {report.PendingOperationCount} 个（已收敛 {report.ResolvedCount}，需重扫 {report.RetryableCount}）",
                $"  需人工处理：{report.ManualRecoveryCount}",
            ]);
    }
}
