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

            // 周期对账（T2.6）：优先级 = 命令行显式给 > 任务定义 > 不启用。
            // 两边都给了且不同不报错（命令行就是覆盖），但文本输出会说明「本轮按命令行覆盖」。
            if (!AuditOptions.TryParseCli(
                    parsed.Value("audit-interval"),
                    parsed.Value("audit-max-runs"),
                    out var cliAuditInterval,
                    out var cliAuditMaxRuns,
                    out var auditError))
            {
                return CommandOutput.Fail(context, "sync", ExitCodes.UsageError, auditError!);
            }

            AuditOptions.Resolve(
                definition,
                cliAuditInterval,
                cliAuditMaxRuns,
                out var audit,
                out var auditSource,
                out var auditOverridden);

            var options = workspace.BuildEngineOptions(
                previewOnly: preview,
                confirmEmptySide: parsed.Has("confirm-empty-side"),
                audit: audit);
            var engine = new SyncEngine(options);

            var startedUtc = DateTimeOffset.UtcNow;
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

            var finishedUtc = DateTimeOffset.UtcNow;
            var exitCode = DecideExitCode(result);

            // 内容审计报告（T2.6）：只有**到期强制全量**的那一轮、且确实执行了，才落一份人可复核的报告。
            // 预览不写：预览的契约是「不产生任何写操作」，报告也是写。
            // 未到期的一轮也不写：每天几十轮都落一份报告只会把真正要复核的那份埋掉。
            var auditReportPath = TryWriteAuditReport(
                context,
                stateRoot,
                definition,
                result,
                preview,
                startedUtc,
                finishedUtc,
                exitCode,
                audit,
                auditSource);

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
                    ["source"] = auditSource,
                    ["overridden"] = auditOverridden,
                },
                // 未产生报告时为 null（脚本据此判断「这一轮有没有报告要看」）。
                ["auditReportPath"] = auditReportPath,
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
                lines: DescribeLines(result, auditSource, auditOverridden, auditReportPath));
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

    /// <summary>
    /// 到期强制全量的那一轮写一份人可复核的审计报告；不满足条件时返回 null。
    ///
    /// 三个条件同时成立才写：
    /// <list type="number">
    /// <item>启用了周期对账且**本轮确实因审计到期而强制全量**（未到期不写 —— 否则日报会把要复核的那份埋掉）；</item>
    /// <item>不是预览（预览的契约是「不产生任何写操作」，报告也是写）；</item>
    /// <item>确实跑到了计划与执行阶段（有结果）。</item>
    /// </list>
    ///
    /// 报告写失败**不改退出码**：它是附加品，不能让「报告写不出去」把一次已经成功的同步
    /// 变成失败。但也不能静默 —— 走 stderr 告警（JSON 模式下 stdout 仍是合法信封）。
    /// </summary>
    private static string? TryWriteAuditReport(
        CliContext context,
        string stateRoot,
        TaskDefinition definition,
        SyncRunResult result,
        bool preview,
        DateTimeOffset startedUtc,
        DateTimeOffset finishedUtc,
        int exitCode,
        FileSync.Engine.Audit.AuditScheduleOptions? audit,
        string auditSource)
    {
        if (preview || audit is null || !result.AuditForced)
        {
            return null;
        }

        try
        {
            return AuditReportWriter.Write(
                stateRoot,
                definition,
                result,
                startedUtc,
                finishedUtc,
                exitCode,
                auditSource,
                AuditOptions.FormatDuration(audit.Interval),
                audit.MaxRunsBetweenAudits);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Error.WriteLine($"警告：审计报告写入失败（不影响本轮同步结果）：{ex.Message}");
            return null;
        }
    }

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

    private static List<string> DescribeLines(
        SyncRunResult result,
        string auditSource,
        bool auditOverridden,
        string? auditReportPath)
    {
        var lines = new List<string>
        {
            $"计划：{result.Plan.ItemCount} 项（复制 {result.Plan.CopyCount}、删除 {result.Plan.DeleteCount}、无需处理或跳过 {result.Plan.SkippedCount}）",
        };

        // 命令行覆盖了任务定义里的审计配置：必须说出来，否则用户会以为改的是任务配置。
        if (auditOverridden)
        {
            lines.Add("本轮周期对账按命令行参数覆盖任务定义（任务定义本身未改变）。");
        }
        else if (auditSource == "task" && result.AuditDue)
        {
            lines.Add("本轮按任务定义的周期对账到期，强制全量扫描。");
        }

        // 周期对账到期强制全量时必须说出来：用户看到「这轮慢了很多」要有解释。
        if (result.AuditForced)
        {
            lines.Add("本轮为周期对账强制全量扫描（距上次审计已到期；用 status 可看上次审计时间）。");
        }

        // 报告路径必须打出来：报告的价值在于「事后有人能找到它」，藏在 stateRoot 里等于没有。
        if (auditReportPath is not null)
        {
            lines.Add($"审计报告：{auditReportPath}");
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
