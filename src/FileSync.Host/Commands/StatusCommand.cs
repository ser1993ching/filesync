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

        // 周期对账配置（T2.6）：与 sync 同一套判定。status 不能跑整体配置校验
        // （那会去碰端点相关的 root 存在性与卷身份），但审计配置是纯数字，必须在这也挡住。
        if (!AuditOptions.TryValidateDefinition(definition, out var auditConfigError))
        {
            return CommandOutput.Fail(
                context,
                "status",
                ExitCodes.ConfigurationInvalid,
                auditConfigError!);
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);
        var basePath = Path.Combine(stateRoot, "snapshots", "base.idx");
        var plansPath = Path.Combine(stateRoot, "plans");
        var ledgerPath = Path.Combine(stateRoot, "failures.json");

        var baseExists = File.Exists(basePath);
        var baseEntryCount = baseExists ? await CountBaseEntriesAsync(basePath, ct).ConfigureAwait(false) : 0;
        var planFileCount = CountFiles(plansPath, "*.plan");
        var failureCount = CountLedgerEntries(ledgerPath);

        var journalPath = Path.Combine(stateRoot, "journal", "state.log");
        var journalBytes = File.Exists(journalPath) ? new FileInfo(journalPath).Length : 0;

        // 周期对账状态（T2.6）：只读 journal，不碰端点 —— status 的契约是「端点挂了也能用」。
        var audit = await ReadAuditStateAsync(stateRoot, ct).ConfigureAwait(false);

        // 周期对账的**配置**（来自任务定义）与**判定**（来自引擎的 AuditSchedule）。
        // 判定一律走 AuditSchedule：Host 里绝不自写时间比较，否则两边语义分叉时
        // 会出现「status 说没到期、sync 却强制全量」这种没法解释的情况。
        AuditOptions.Resolve(definition, null, null, out var schedule, out var auditSource, out _);

        var auditDecision = schedule is null
            ? null
            : new FileSync.Engine.Audit.AuditSchedule(schedule)
                .Decide(audit ?? FileSync.Engine.Audit.AuditState.Never, DateTimeOffset.UtcNow);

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
            ["journalBytes"] = journalBytes,
            ["auditInterval"] = definition.AuditIntervalText,
            ["auditMaxRuns"] = definition.AuditIntervalTicks is null
                ? null
                : definition.AuditMaxRuns ?? AuditOptions.DefaultMaxRuns,
            // T2.6：启用了周期对账就必须给出「何时到期」——即使还没跑过（journal 不存在）。
            // 只因为「没 journal」就把整个 audit 置 null，用户恰好就看不到最该知道的一句：
            // 「下次运行会强制全量」。没配周期时仍然是 null（不凭空造到期时间）。
            ["audit"] = auditDecision is null
                ? null
                : new JsonObject
                {
                    ["lastAuditUtc"] = audit?.LastAuditUtc?.ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["runsSinceLastAudit"] = audit?.RunsSinceLastAudit ?? 0,
                    ["nextDueUtc"] = auditDecision.NextDueUtc?.ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["due"] = auditDecision.Due,
                    ["reason"] = auditDecision.Reason.ToString(),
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
                $"  journal：{journalBytes / 1024d:0.0} KB（只增不减；可用 journal --compact 压缩）",
                .. DescribeAuditLines(definition, audit, auditDecision, auditSource),
            ]);
    }

    /// <summary>
    /// 周期对账的文本展示（T2.6）。
    ///
    /// 三种情形必须分开说，不能糊成一句：
    /// <list type="bullet">
    /// <item>没配周期 → 说「未启用」并给出开启方法（否则用户以为审计已经在跑）；</item>
    /// <item>配了但从未跑过 → 说「首轮即会全量审计」；</item>
    /// <item>配了且跑过 → 间隔 / 轮数 / 上次审计 / 预计下次（或「已到期」）。</item>
    /// </list>
    /// </summary>
    private static List<string> DescribeAuditLines(
        TaskDefinition definition,
        FileSync.Engine.Audit.AuditState? audit,
        FileSync.Engine.Audit.AuditDecision? decision,
        string auditSource)
    {
        if (decision is null || definition.AuditIntervalText is not { } intervalText)
        {
            return ["  周期对账：未启用（任务定义里没有 --audit-interval）"];
        }

        var maxRuns = definition.AuditMaxRuns ?? AuditOptions.DefaultMaxRuns;
        var header = $"  周期对账：每 {intervalText} 一次 / 最多 {maxRuns} 轮一次";

        if (audit?.LastAuditUtc is not { } lastAudit)
        {
            return
            [
                header,
                "    尚未审计过：下次运行即会强制全量对账。",
            ];
        }

        var lastLine = $"    上次审计 {lastAudit:yyyy-MM-dd HH:mm:ss}Z，之后已跑 {audit.RunsSinceLastAudit} 轮";

        var nextLine = decision.Due
            ? $"    已到期（{DescribeReason(decision.Reason)}）：下次运行会强制全量对账。"
            : $"    预计下次 {decision.NextDueUtc:yyyy-MM-dd HH:mm:ss}Z（最早，也可能因轮数上限提前）。";

        return [header, lastLine, nextLine];
    }

    /// <summary>判定原因的短中文说法（完整长句在引擎的 <c>Explanation</c> 里，这里只要标签）。</summary>
    private static string DescribeReason(FileSync.Engine.Audit.AuditReason reason) => reason switch
    {
        FileSync.Engine.Audit.AuditReason.NeverAudited => "从未审计过",
        FileSync.Engine.Audit.AuditReason.IntervalElapsed => "已满间隔",
        FileSync.Engine.Audit.AuditReason.MaxRunsExceeded => "已跑满轮数上限",
        FileSync.Engine.Audit.AuditReason.ClockRollback => "时钟回拨",
        _ => reason.ToString(),
    };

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
