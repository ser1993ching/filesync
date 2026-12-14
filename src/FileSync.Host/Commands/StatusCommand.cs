using System.Text.Json.Nodes;
using FileSync.Engine.State;

namespace FileSync.Host.Commands;

/// <summary>
/// 状态命令：<c>status --task-id</c>。
///
/// 语义：**只读、且不碰端点**。
/// 端点挂了（NAS 掉线、目录被删）时 status 仍然要能用 —— 这正是它的用途。
/// 因此这里不探测端点、不校验 root 是否存在，只读任务自己的状态目录。
/// </summary>
public static class StatusCommand
{
    private static readonly CommandSpec Spec = new("status", ["task-id"], []);

    /// <summary>执行 <c>status</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "status", ExitCodes.UsageError, parsed.Error!);
        }

        var load = TaskLoader.TryLoad(context, "status", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        // 配置里有尚未实现的字段（exclude）时拒绝运行，避免「以为排掉了、实际没排」。
        if (definition.Exclude.Count > 0)
        {
            return CommandOutput.Fail(
                context,
                "status",
                ExitCodes.ConfigurationInvalid,
                "该任务配置了排除规则，但排除规则过滤尚未实现（见任务计划 T4.5）。");
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);
        var basePath = Path.Combine(stateRoot, "snapshots", "base.idx");
        var plansPath = Path.Combine(stateRoot, "plans");
        var ledgerPath = Path.Combine(stateRoot, "failures.json");

        var baseExists = File.Exists(basePath);
        var baseEntryCount = baseExists ? await CountBaseEntriesAsync(basePath, ct).ConfigureAwait(false) : 0;
        var planFileCount = CountFiles(plansPath, "*.plan");
        var failureCount = CountLedgerEntries(ledgerPath);

        // 周期对账状态（T2.6）：只读 journal，不碰端点 —— status 的契约是「端点挂了也能用」。
        var audit = await ReadAuditStateAsync(stateRoot, ct).ConfigureAwait(false);

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["name"] = definition.Name,
            ["rootA"] = definition.RootA,
            ["rootB"] = definition.RootB,
            ["direction"] = definition.Direction.ToString(),
            ["conflictPolicy"] = definition.ConflictPolicy.ToString(),
            ["deleteMode"] = new JsonObject
            {
                ["a"] = definition.DeleteModeA.ToString(),
                ["b"] = definition.DeleteModeB.ToString(),
            },
            ["acknowledgeUnrecoverableDeletes"] = definition.AcknowledgeUnrecoverableDeletes,
            ["stateRoots"] = new JsonObject
            {
                ["a"] = definition.StateRootA,
                ["b"] = definition.StateRootB,
            },
            ["baseExists"] = baseExists,
            ["baseEntryCount"] = baseEntryCount,
            ["planFileCount"] = planFileCount,
            ["failureLedgerEntryCount"] = failureCount,
            ["audit"] = audit is null
                ? null
                : new JsonObject
                {
                    ["lastAuditUtc"] = audit.LastAuditUtc?.ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["runsSinceLastAudit"] = audit.RunsSinceLastAudit,
                },
        };

        var diagnostics = new JsonObject
        {
            ["dataRoot"] = context.DataRoot,
            ["stateRoot"] = stateRoot,
            ["checkedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };

        return CommandOutput.Succeed(
            context,
            "status",
            result,
            diagnostics,
            lines:
            [
                $"任务 {definition.TaskId}（{definition.Name}）",
                $"  方向 {definition.Direction}，冲突策略 {definition.ConflictPolicy}",
                $"  A: {definition.RootA}",
                $"  B: {definition.RootB}",
                $"  基线：{(baseExists ? $"{baseEntryCount} 条" : "尚未建立")}",
                $"  计划文件：{planFileCount} 个",
                $"  连续失败台账：{failureCount} 条",
                audit is null
                    ? "  周期对账：未运行过（还没有 journal）"
                    : audit.LastAuditUtc is null
                        ? "  周期对账：尚未审计过（下次运行若启用即会全量审计）"
                        : $"  周期对账：上次审计 {audit.LastAuditUtc:yyyy-MM-dd HH:mm:ss}Z，"
                          + $"之后已跑 {audit.RunsSinceLastAudit} 轮",
            ]);
    }

    /// <summary>
    /// 读周期对账状态；journal 不存在时返回 null（任务从没跑过）。
    ///
    /// 刻意不创建 journal：status 是只读命令，读一个不存在的文件不该留下任何痕迹。
    /// </summary>
    private static async Task<FileSync.Engine.Audit.AuditState?> ReadAuditStateAsync(
        string stateRoot,
        CancellationToken ct)
    {
        var journalPath = Path.Combine(stateRoot, "journal", "state.log");
        if (!File.Exists(journalPath))
        {
            return null;
        }

        using var journal = new FileSync.Storage.Journal.JournalStateStore(journalPath);
        await journal.InitializeAsync(ct).ConfigureAwait(false);

        return await FileSync.Engine.Audit.AuditMarker.ReadStateAsync(journal, ct).ConfigureAwait(false);
    }

    private static async Task<int> CountBaseEntriesAsync(string basePath, CancellationToken ct)
    {
        try
        {
            var store = new BaseStore(basePath);
            var count = 0;

            await foreach (var _ in store.ReadAsync(ct).ConfigureAwait(false))
            {
                count++;
            }

            return count;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    private static int CountFiles(string directory, string pattern)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        return Directory.GetFiles(directory, pattern).Length;
    }

    private static int CountLedgerEntries(string ledgerPath)
    {
        if (!File.Exists(ledgerPath))
        {
            return 0;
        }

        try
        {
            return new PermanentFailureLedger(ledgerPath).Entries.Count;
        }
        catch (IOException)
        {
            return -1;
        }
    }
}
