using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.State;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Sync;
using FileSync.Storage.Journal;

namespace FileSync.Host.Commands;

/// <summary>
/// 周期对账的<b>后台定时触发</b>：<c>audit daemon --task-id &lt;id&gt;</c>（T2.6 剩余项）。
///
/// ## 它补的是哪一段
///
/// T2.6 已经把「该不该审计」判定（<see cref="Engine.Audit.AuditSchedule"/>）、
/// 配置持久化（<c>task add --audit-interval</c>）、可复核报告（<c>reports/audit-*.md</c>）
/// 和 <c>status</c> 的下次到期都做完了 —— 但**到期判定只在有人敲 <c>sync</c> 时发生**。
/// 没人敲命令就永远不到期，周期对账等于摆设。
/// 这个命令把「到点了」变成「真的去跑一轮」。
///
/// ## 两条纪律
///
/// <list type="number">
/// <item><b>判定只有一份实现</b>：闹钟调 <see cref="AuditDaemon.CheckAsync"/>，
/// 后者调 <see cref="Engine.Audit.AuditSchedule.Decide"/>。这里没有一行时间比较，
/// 因此不会出现「status 说没到期、闹钟说该跑」。</item>
/// <item><b>审计完成的事实由引擎写</b>：闹钟**不写** journal。
/// 如果闹钟自己写一条「审计已发生」，就会出现「闹钟说审过了、引擎其实没跑」的假账；
/// <c>FullAuditPerformed</c> 只能是引擎跑完那一轮时写下的记录。</item>
/// </list>
///
/// ## 与 <c>monitor</c> 的关系
///
/// <c>monitor</c> 已经是「长期进程 + 周期轮次」，它每一轮都会按任务定义的审计配置判定到期。
/// 所以：**正在跑 monitor 的任务不需要再起 daemon**（两套长期进程会各自跑一轮对账，
/// 语义上不冲突但会白跑）。本命令面向的是「不跑 monitor、但要定期对账」的任务，
/// 以及没有任何常驻宿主时的最小可用形态。
///
/// 退出码：0 正常结束（跑满 <c>--max-cycles</c> 或被 Ctrl+C）；
/// 2 用法错误；3 配置非法（任务不存在 / 审计配置非法）；6 端点或环境不可用。
/// </summary>
public static class AuditDaemonCommand
{
    /// <summary>默认醒来间隔（1 分钟）。</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);

    private static readonly CommandSpec Spec = new(
        "audit",
        ["task-id", "interval", "max-cycles"],
        ["dry-run"]);

    /// <summary>执行 <c>audit</c>（子命令：<c>daemon</c>）。</summary>
    /// <param name="context">CLI 上下文。</param>
    /// <param name="tokens"><c>audit</c> 之后的参数（第一个是子命令）。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0)
        {
            return CommandOutput.Fail(
                context,
                "audit",
                ExitCodes.UsageError,
                "缺少子命令：audit daemon --task-id <id>（目前只有 daemon）。");
        }

        if (!string.Equals(tokens[0], "daemon", StringComparison.Ordinal))
        {
            return CommandOutput.Fail(
                context,
                "audit",
                ExitCodes.UsageError,
                $"未知子命令 '{tokens[0]}'（目前只有 daemon）。");
        }

        return await RunDaemonAsync(context, tokens[1..], ct).ConfigureAwait(false);
    }

    private static async Task<int> RunDaemonAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "audit", ExitCodes.UsageError, parsed.Error!);
        }

        if (!TryParseInterval(parsed.Value("interval"), out var interval, out var intervalError))
        {
            return CommandOutput.Fail(context, "audit", ExitCodes.UsageError, intervalError!);
        }

        if (!TryParseMaxCycles(parsed.Value("max-cycles"), out var maxCycles, out var cyclesError))
        {
            return CommandOutput.Fail(context, "audit", ExitCodes.UsageError, cyclesError!);
        }

        var dryRun = parsed.Has("dry-run");
        var taskId = parsed.Value("task-id");

        var load = TaskLoader.TryLoad(context, "audit", taskId, out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        // 审计配置是纯数字，与端点无关：先挡住非法配置（与 status 同一道闸）。
        if (!AuditOptions.TryValidateDefinition(definition, out var validationError))
        {
            return CommandOutput.Fail(context, "audit", ExitCodes.ConfigurationInvalid, validationError!);
        }

        var audit = AuditDaemon.ResolveSchedule(definition);
        if (audit is null)
        {
            return CommandOutput.Fail(
                context,
                "audit",
                ExitCodes.ConfigurationInvalid,
                $"任务 {definition.TaskId} 没有配置周期对账（audit-interval），后台定时无事可做。"
                + "先用 task add --audit-interval <时长> 给任务配上周期。");
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);
        var journalPath = Path.Combine(stateRoot, "journal", "state.log");
        var tickRows = new JsonArray();
        var lines = new List<string>();
        var startedUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var executedRounds = 0;

        // 闹钟：判定 → 到期就跑一轮。dry-run 只判定不执行（给自动化探路用）。
        // journal 是只读重放的：不存在时重放为空 = NeverAudited（首轮必到期）。
        var daemon = new AuditDaemon();
        using var journal = new JournalStateStore(journalPath);

        var report = await daemon.RunAsync(
            _ => AuditDaemon.ResolveSchedule(CurrentDefinition(context, definition) ?? definition),
            _ => Task.FromResult<IStateStore?>(journal),
            async (check, token) =>
            {
                if (dryRun)
                {
                    return "dry-run：只判定未执行。";
                }

                executedRounds++;

                var code = await RunOneSyncAsync(context, definition, token).ConfigureAwait(false);

                return code == ExitCodes.Success
                    ? "已跑一轮对账。"
                    : $"对账轮次返回退出码 {code}。";
            },
            new AuditDaemonOptions
            {
                Interval = interval,
                MaxTicks = maxCycles,
                OnTick = evt =>
                {
                    tickRows.AddNode(new JsonObject
                    {
                        ["tick"] = evt.Tick,
                        ["due"] = evt.Due,
                        ["reason"] = evt.Reason?.ToString(),
                        ["note"] = evt.Note,
                    });

                    if (evt.Due)
                    {
                        lines.Add($"第 {evt.Tick} 拍：到期（{evt.Reason}）—— {evt.Note}");
                    }
                },
            },
            ct)
            .ConfigureAwait(false);

        stopwatch.Stop();

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["ticks"] = report.Ticks,
            ["dueTicks"] = report.DueCount,
            ["executedRounds"] = executedRounds,
            ["dryRun"] = dryRun,
            ["interval"] = AuditOptions.FormatDuration(interval),
            ["maxCycles"] = maxCycles,
            ["auditIntervalSeconds"] = Math.Round(audit.Interval.TotalSeconds, 3),
            ["auditMaxRuns"] = audit.MaxRunsBetweenAudits,
            ["ticksDetail"] = tickRows,
        };

        var diagnostics = new JsonObject
        {
            ["dataRoot"] = stateRoot,
            ["journal"] = journalPath,
            ["startedAtUtc"] = startedUtc.ToString("O", CultureInfo.InvariantCulture),
            ["finishedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["elapsedSeconds"] = Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
            ["errorCount"] = report.Errors.Count,
            ["errors"] = JsonEnvelope.ToArray(report.Errors),
        };

        lines.Insert(0, report.Summary);

        if (report.Errors.Count > 0)
        {
            foreach (var error in report.Errors)
            {
                lines.Add($"⚠ {error}");
            }

            return CommandOutput.Fail(
                context,
                "audit",
                ExitCodes.EndpointUnavailable,
                $"后台对账期间出现 {report.Errors.Count} 次错误：{report.Errors[0]}",
                diagnostics,
                result);
        }

        return CommandOutput.Succeed(context, "audit", result, diagnostics, lines);
    }

    /// <summary>
    /// 跑一轮对账（与 <c>sync --run</c> 同一条通路）。
    ///
    /// 为什么复用 <c>SyncCommand</c> 而不在这里自己拼引擎：
    /// 一轮对账牵涉恢复、清理、租约、删除熔断、报告、退出码 ——
    /// 复制一遍必然分叉成「手动跑的 sync」与「后台跑的对账」两套行为，
    /// 而用户要的是「同一件事，只是有人替我按时跑」。
    ///
    /// **它必须用自己的一份输出上下文**：后台对账的轮次报告应该写到 stderr（日志），
    /// 不能把一整份 <c>sync</c> 的 JSON 信封接在 <c>audit daemon</c> 自己的信封后面
    /// —— 那样 stdout 就不是一个合法 JSON 了，脚本解析必碎。
    /// </summary>
    private static async Task<int> RunOneSyncAsync(CliContext context, TaskDefinition definition, CancellationToken ct)
    {
        var tokens = new[] { "--task-id", definition.TaskId, "--run" };
        var roundContext = new CliContext(context.Error, context.Error, json: false, context.DataRoot);

        return await SyncCommand.RunAsync(roundContext, tokens, ct).ConfigureAwait(false);
    }

    /// <summary>重新读一次任务定义（配置可能在两拍之间被改）。读不到就用启动时那份。</summary>
    private static TaskDefinition? CurrentDefinition(CliContext context, TaskDefinition fallback)
    {
        try
        {
            return context.Store.Find(fallback.TaskId) ?? fallback;
        }
        catch (Exception ex) when (ex is TaskStoreException or IOException)
        {
            return fallback;
        }
    }

    /// <summary>解析 <c>--interval</c>（<c>1m</c> / <c>30s</c> / <c>1h</c>）。</summary>
    private static bool TryParseInterval(string? text, out TimeSpan interval, out string? error)
    {
        interval = DefaultInterval;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        // 醒来间隔要毫秒精度：测试要靠「500ms 一拍」把好几拍挤进 1 秒里；
        // 但太密就是空转，下限 100ms。
        if (!MonitorCommand.TryParseDuration(text, out var parsed) || parsed < TimeSpan.FromMilliseconds(100))
        {
            error = $"--interval 取值非法：「{text}」（可用 500ms / 2s / 1m / 1h；最小 100ms）。";
            return false;
        }

        interval = parsed;
        return true;
    }

    /// <summary>解析 <c>--max-cycles</c>（最多醒来多少次；不给 = 不限，直到 Ctrl+C）。</summary>
    private static bool TryParseMaxCycles(string? text, out int? maxCycles, out string? error)
    {
        maxCycles = null;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
        {
            error = $"--max-cycles 必须是 ≥ 1 的整数：「{text}」。";
            return false;
        }

        maxCycles = parsed;
        return true;
    }
}
