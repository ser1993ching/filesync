using System.Diagnostics;
using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Availability;
using FileSync.Engine.Sync;

namespace FileSync.Host.Commands;

/// <summary>
/// 同步命令：<c>sync --preview</c>（只算计划）与 <c>sync --run</c>（执行）。
///
/// 两条路走的是同一个 <see cref="SyncEngine"/>，区别只有 <c>PreviewOnly</c>：
/// 预览绝不产生任何写操作（引擎侧保证）。
/// </summary>
public static class SyncCommand
{
    private static readonly CommandSpec Spec = new(
        "sync",
        ["task-id", "audit-interval", "audit-max-runs"],
        ["preview", "run", "confirm-empty-side"]);

    /// <summary>执行 <c>sync</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "sync", ExitCodes.UsageError, parsed.Error!);
        }

        var preview = parsed.Has("preview");
        var run = parsed.Has("run");

        if (preview == run)
        {
            return CommandOutput.Fail(
                context,
                "sync",
                ExitCodes.UsageError,
                "必须且只能给出 '--preview' 或 '--run' 之一（预览不写任何东西，--run 才执行）。");
        }

        var load = TaskLoader.TryLoad(context, "sync", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var build = TaskLoader.TryBuild(context, "sync", definition, out var task);
        if (build != ExitCodes.Success || task is null)
        {
            return build;
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);

        TaskWorkspace workspace;
        try
        {
            workspace = TaskWorkspace.Create(stateRoot, task);
        }
        catch (InvalidOperationException ex)
        {
            // F15：数据目录与同步 root 重叠 —— 配置校验失败，绝不运行。
            return CommandOutput.Fail(context, "sync", ExitCodes.ConfigurationInvalid, ex.Message);
        }

        using (workspace)
        {
            await workspace.InitializeAsync(ct).ConfigureAwait(false);

            // 周期对账（T2.6）：只有显式给 --audit-interval 才启用，默认关闭
            // （引擎默认也是关 —— 判定做完了但「多久跑一轮」是使用者的决定）。
            if (!TryParseAudit(parsed, out var audit, out var auditError))
            {
                return CommandOutput.Fail(context, "sync", ExitCodes.UsageError, auditError!);
            }

            var options = workspace.BuildEngineOptions(
                previewOnly: preview,
                confirmEmptySide: parsed.Has("confirm-empty-side"),
                audit: audit);
            var engine = new SyncEngine(options);

            var stopwatch = Stopwatch.StartNew();
            SyncRunResult result;
            try
            {
                result = await engine.RunAsync(task, workspace.Journal, workspace.BaseStore, ct)
                    .ConfigureAwait(false);
            }
            catch (EmptySideGuardException ex)
            {
                // 端点「可用但为空」不是可重试的故障：必须人工确认这是不是真实意图。
                return CommandOutput.Fail(
                    context,
                    "sync",
                    ExitCodes.ManualInterventionRequired,
                    ex.Message);
            }

            catch (RecoveryBlockedException ex)
            {
                return CommandOutput.Fail(
                    context,
                    "sync",
                    ExitCodes.ManualInterventionRequired,
                    ex.Message,
                    new JsonObject { ["recoveryReport"] = JsonEnvelope.ToObject(ex.Report) });
            }
            catch (FileSync.Abstractions.Endpoints.EndpointException ex)
            {
                return CommandOutput.Fail(context, "sync", ExitCodes.EndpointUnavailable, ex.Message);
            }
            catch (OperationCanceledException)
            {
                return CommandOutput.Fail(context, "sync", ExitCodes.SyncFailed, "同步被取消。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return CommandOutput.Fail(context, "sync", ExitCodes.EndpointUnavailable, ex.Message);
            }

            stopwatch.Stop();

            var payload = new JsonObject
            {
                ["taskId"] = definition.TaskId,
                ["mode"] = preview ? "preview" : "run",
                ["destructiveAllowed"] = result.DestructiveAllowed,
                ["baseAdvanced"] = result.BaseAdvanced,
                // T2.3：可用性快照（断线/超时恢复后能看出这一轮经历了什么）。
                ["availability"] = new JsonObject
                {
                    ["a"] = AvailabilityJson(result.AvailabilityA),
                    ["b"] = AvailabilityJson(result.AvailabilityB),
                },
                ["retryAttempts"] = result.RetryAttempts,
                ["audit"] = new JsonObject
                {
                    ["due"] = result.AuditDue,
                    ["forced"] = result.AuditForced,
                },
                ["plan"] = new JsonObject
                {
                    ["itemCount"] = result.Plan.ItemCount,
                    ["skippedCount"] = result.Plan.SkippedCount,
                    ["deleteCount"] = result.Plan.DeleteCount,
                    ["permanentDeleteCount"] = result.Plan.PermanentDeleteCount,
                    ["copyCount"] = result.Plan.CopyCount,
                    ["attentionPaths"] = JsonEnvelope.ToArray(result.Plan.AttentionPaths),
                },
                ["execution"] = result.Execution is null
                    ? null
                    : new JsonObject
                    {
                        ["totalCount"] = result.Execution.TotalCount,
                        ["succeededCount"] = result.Execution.SucceededCount,
                        ["failedCount"] = result.Execution.FailedCount,
                        ["skippedCount"] = result.Execution.SkippedCount,
                        ["baseAdvanced"] = result.Execution.BaseAdvanced,
                        ["requiresConfirmation"] = result.Execution.RequiresConfirmation,
                        ["failedPaths"] = JsonEnvelope.ToArray(result.Execution.FailedPaths),
                    },
            };

            var diagnostics = new JsonObject
            {
                ["planPath"] = result.PlanPath,
                ["dataRoot"] = stateRoot,
                ["startedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["elapsedSeconds"] = Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
            };

            var exitCode = DecideExitCode(result);

            if (exitCode != ExitCodes.Success)
            {
                return CommandOutput.Fail(
                    context,
                    "sync",
                    exitCode,
                    Describe(result),
                    diagnostics,
                    payload);
            }

            return CommandOutput.Succeed(
                context,
                "sync",
                payload,
                diagnostics,
                lines: DescribeLines(result));
        }
    }

    /// <summary>
    /// 可用性快照转 JSON（T2.3）。
    ///
    /// 放进 result 而不是 diagnostics：它是**判定依据**（这一轮的删除判定有没有被放行），
    /// 不是耗时之类的诊断噪声。只有「距首次失败多久」随轮次变化，刻意不导出。
    /// </summary>
    private static JsonObject AvailabilityJson(EndpointAvailabilityReport report) => new()
    {
        ["state"] = report.State.ToString(),
        ["destructiveAllowed"] = report.DestructiveAllowed,
        ["requiresExplicitProbe"] = report.RequiresExplicitProbe,
        ["consecutiveFailures"] = report.ConsecutiveFailures,
        ["lastFailure"] = report.LastFailure?.ToString(),
        ["rejectedProbes"] = report.RejectedProbes,
    };

    /// <summary>按执行结果决定退出码。</summary>
    private static int DecideExitCode(SyncRunResult result) => SyncExitPolicy.Decide(
        result.DestructiveAllowed,
        result.Execution?.RequiresConfirmation == true,
        result.Execution?.FailedCount ?? 0);

    private static string Describe(SyncRunResult result)
    {
        if (result.Execution?.RequiresConfirmation == true)
        {
            return $"删除熔断触发，整份计划未执行：{result.Execution.RefusalReason ?? "（未给出原因）"}";
        }

        if (result.Execution?.FailedCount > 0)
        {
            return $"同步有 {result.Execution.FailedCount} 项失败（见 result.execution.failedPaths）。";
        }

        if (!result.DestructiveAllowed)
        {
            return "扫描不完整：本轮不允许删除，也没有推进基线（见 result.destructiveAllowed=false）。";
        }

        return "同步失败。";
    }

    /// <summary>
    /// 解析周期对账的两个选项。
    ///
    /// 只给 <c>--audit-max-runs</c> 而不给间隔是**用法错误**：没有周期就没有「审计」这件事，
    /// 静默忽略一个选项比报错更容易骗人。
    /// </summary>
    private static bool TryParseAudit(
        CliParseResult parsed,
        out FileSync.Engine.Audit.AuditScheduleOptions? audit,
        out string? error)
    {
        audit = null;
        error = null;

        var intervalText = parsed.Value("audit-interval");
        var maxRunsText = parsed.Value("audit-max-runs");

        if (string.IsNullOrWhiteSpace(intervalText))
        {
            if (!string.IsNullOrWhiteSpace(maxRunsText))
            {
                error = "--audit-max-runs 必须与 --audit-interval 一起用（没有周期就没有审计）。";
                return false;
            }

            return true;
        }

        if (!TryParseDuration(intervalText, out var interval) || interval <= TimeSpan.Zero)
        {
            error = $"--audit-interval 取值非法：「{intervalText}」（可用 24h / 90m / 7d，必须大于 0）。";
            return false;
        }

        var maxRuns = AuditScheduleDefaultMaxRuns;
        if (!string.IsNullOrWhiteSpace(maxRunsText))
        {
            if (!int.TryParse(
                    maxRunsText,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out maxRuns)
                || maxRuns < 1)
            {
                error = $"--audit-max-runs 必须是 ≥ 1 的整数：「{maxRunsText}」。";
                return false;
            }
        }

        audit = new FileSync.Engine.Audit.AuditScheduleOptions
        {
            Interval = interval,
            MaxRunsBetweenAudits = maxRuns,
        };

        return true;
    }

    /// <summary>默认轮数兜底（与 <see cref="FileSync.Engine.Audit.AuditScheduleOptions"/> 一致）。</summary>
    private const int AuditScheduleDefaultMaxRuns = 24;

    /// <summary>解析 <c>24h</c> / <c>90m</c> / <c>7d</c>（也接受 <c>30s</c>，主要给测试用）。</summary>
    internal static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = default;

        if (text.Length < 2)
        {
            return false;
        }

        var unit = char.ToLowerInvariant(text[^1]);
        var number = text[..^1];

        if (!double.TryParse(
                number,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var value)
            || value <= 0)
        {
            return false;
        }

        duration = unit switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            'd' => TimeSpan.FromDays(value),
            _ => TimeSpan.Zero,
        };

        return duration > TimeSpan.Zero;
    }

    private static List<string> DescribeLines(SyncRunResult result)
    {
        var lines = new List<string>
        {
            $"计划：{result.Plan.ItemCount} 项（复制 {result.Plan.CopyCount}、删除 {result.Plan.DeleteCount}、无需处理或跳过 {result.Plan.SkippedCount}）",
        };

        // 周期对账到期强制全量时必须说出来：用户看到「这轮慢了很多」要有解释。
        if (result.AuditForced)
        {
            lines.Add("本轮为周期对账强制全量扫描（距上次审计已到期；用 status 可看上次审计时间）。");
        }

        // 不可恢复的删除必须在文本输出里单独点名：数字混在 deleteCount 里等于没告知。
        if (result.Plan.PermanentDeleteCount > 0)
        {
            lines.Add(
                $"⚠ 其中 {result.Plan.PermanentDeleteCount} 项为**永久删除**（该侧策略为 permanent，不可恢复）。");
        }

        if (result.Execution is null)
        {
            lines.Add("预览模式：未执行任何写操作。");
        }
        else
        {
            lines.Add(
                $"执行：成功 {result.Execution.SucceededCount} / 失败 {result.Execution.FailedCount} / 跳过 {result.Execution.SkippedCount}");
            lines.Add(result.Execution.BaseAdvanced ? "基线已推进。" : "基线未推进。");
        }

        if (result.Plan.AttentionPaths.Count > 0)
        {
            lines.Add($"需人工关注 {result.Plan.AttentionPaths.Count} 条（跳过项）：");
            foreach (var path in result.Plan.AttentionPaths.Take(10))
            {
                lines.Add($"  {path}");
            }
        }

        return lines;
    }
}
