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
        ["preview", "run", "confirm-empty-side", "i-confirm-delete-fuse"]);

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

        // 删除熔断放行（待办 #24 ①）：**必须先预览再看清单**，才能放行。
        // 预览不执行任何写，所以「预览 + 放行」组合没有意义 —— 直接拒，
        // 宁可让用户多敲一次命令，也不让「我放行了但只是预览」这种模糊语义存在。
        var fuseConfirmed = parsed.Has("i-confirm-delete-fuse");
        if (fuseConfirmed && preview)
        {
            return CommandOutput.Fail(
                context,
                "sync",
                ExitCodes.UsageError,
                "'--i-confirm-delete-fuse' 只在 '--run' 下有意义：预览不执行任何删除，没有熔断可放行。"
                    + "请先 'sync --preview' 核对删除清单，再 'sync --run --i-confirm-delete-fuse'。");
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

        // 多客户端租约（T2.4 Host 侧开关）：任务定义里 --lease 才启用。
        // 能力不成立就在这里明确拒绝 —— 不得假装互斥。
        var lease = LeaseOptions.Resolve(context, definition, task, out var leaseError);
        if (leaseError is not null)
        {
            return CommandOutput.Fail(context, "sync", ExitCodes.ConfigurationInvalid, leaseError);
        }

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
                executor: new FileSync.Engine.Plan.ExecutionOptions { DeleteFuseConfirmed = fuseConfirmed },
                audit: audit,
                lease: lease);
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
                    new JsonObject { ["recoveryReport"] = JsonEnvelope.ToObject(ex.Report, HostEnvelopeJsonContext.Default.RecoveryReport) });
            }
            catch (FileSync.Abstractions.Endpoints.EndpointException ex)
            {
                return CommandOutput.Fail(context, "sync", ExitCodes.EndpointUnavailable, ex.Message);
            }
            catch (LeaseNotHeldException ex)
            {
                // 另一个客户端拿着租约：本轮**一个字节都没读写**。
                // 退出码 6（环境问题，等对方结束/租约过期后重试），不是配置错。
                return CommandOutput.Fail(context, "sync", ExitCodes.EndpointUnavailable, ex.Message);
            }
            catch (LeaseLostException ex)
            {
                // 中途丢了租约（已被接管/续租被拒）：已立即停手，没做破坏性动作；可以重试。
                return CommandOutput.Fail(context, "sync", ExitCodes.SyncFailed, ex.Message);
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

            // 审计报告保留策略（Card K）：只在一份报告刚落地的那一轮清 ——
            // 不等定时器，因为「目录变大」这件事本身就是写报告带来的。
            var purge = await PurgeAuditReportsAsync(context, workspace, definition, auditReportPath, ct)
                .ConfigureAwait(false);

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

                // 多客户端租约（T2.4）：未启用时 leaseId / verified 恒为 null / false；
                // 预览不拿租约（预览不写任何东西，不该把真正在同步的客户端挡在外面）。
                ["lease"] = new JsonObject
                {
                    ["enabled"] = definition.Lease,
                    ["leaseId"] = result.LeaseId,
                    ["verifiedBeforeExecution"] = result.LeaseVerifiedBeforeExecution,
                },

                // 保留策略（Card K）：null = 本轮没清理（没写报告 / 未超阈值）；
                // 非 null 时 deleted 是真正删掉的份数，warning 是降级原因（不影响退出码）。
                ["auditReportRetention"] = purge is null
                    ? null
                    : new JsonObject
                    {
                        ["deleted"] = purge.Deleted,
                        ["count"] = purge.Candidates.Count(item => item.Reason == AuditReportWriter.ReasonCount),
                        ["age"] = purge.Candidates.Count(item => item.Reason == AuditReportWriter.ReasonAge),
                        ["deleteFailed"] = purge.DeleteFailed,
                        ["skippedWithoutAudit"] = purge.SkippedWithoutAudit,
                        ["unrecognized"] = purge.Unrecognized,
                        ["maxReports"] = FileSync.Abstractions.State.AuditReportRetentionPolicy
                            .Effective(definition.AuditReportRetention).MaxReports,
                        ["maxAgeDays"] = FileSync.Abstractions.State.AuditReportRetentionPolicy
                            .Effective(definition.AuditReportRetention).MaxAgeDays,
                        ["warning"] = purge.Failure,
                    },
                ["plan"] = new JsonObject
                {
                    ["itemCount"] = result.Plan.ItemCount,
                    ["skippedCount"] = result.Plan.SkippedCount,
                    ["deleteCount"] = result.Plan.DeleteCount,
                    ["permanentDeleteCount"] = result.Plan.PermanentDeleteCount,
                    ["copyCount"] = result.Plan.CopyCount,
                    ["moveCount"] = result.Plan.MoveCount,
                    ["directoryMoveCount"] = result.Plan.DirectoryMoveCount,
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

                        // 熔断放行（待办 #24 ①）：这一轮是否由用户命令行显式放行了删除熔断。
                        // 放在 execution 里而不是 plan 里：它描述的是「怎么执行的」，不是「计划是什么」。
                        // 审计报告里也会留一行（见 AuditReportWriter）。
                        ["deleteFuseConfirmed"] = result.Execution.DeleteFuseConfirmed,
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
                lines: DescribeLines(result, auditSource, auditOverridden, auditReportPath, purge, definition.AuditReportRetention, fuseConfirmed));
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
    /// 写审计报告（三条件同时成立才写）；不满足条件时返回 null。
    ///
    /// 三个条件：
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

    /// <summary>
    /// 审计报告保留策略（Card K）：本轮写了报告就顺手清一次超阈值的老报告。
    ///
    /// 三条纪律：
    /// <list type="number">
    /// <item>**只在本轮真写了报告时清**：没写报告的一轮没有新证据，也就没有「目录在长」的问题；
    /// 同时避免把一次纯读取的往返变成写操作（预览连报告目录都不碰）。</item>
    /// <item>**先落审计记录再删**（在 <see cref="AuditReportWriter.PurgeAsync"/> 里）：删完就没证据了。</item>
    /// <item>**失败不许让同步失败**：所有异常在这里收敛成告警 + 输出里的一条降级说明，
    /// 退出码由同步结果决定，与清理无关。</item>
    /// </list>
    /// </summary>
    private static async Task<AuditReportWriter.PurgeResult?> PurgeAuditReportsAsync(
        CliContext context,
        TaskWorkspace workspace,
        TaskDefinition definition,
        string? auditReportPath,
        CancellationToken ct)
    {
        if (auditReportPath is null)
        {
            return null;
        }

        try
        {
            var result = await AuditReportWriter.PurgeAsync(
                    Path.GetDirectoryName(auditReportPath)!,
                    workspace.Journal,
                    definition.TaskId,
                    AuditReportWriter.RetentionOptions.FromPolicy(definition.AuditReportRetention),
                    ct)
                .ConfigureAwait(false);

            // 只有「真出了状况」才告警：未超阈值是常态，不该每轮都刷一行。
            if (result.Degraded)
            {
                context.Error.WriteLine($"警告：审计报告保留策略降级（不影响本轮同步结果）：{result.Failure}");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            // 取消是调用方的事：原样抛出（别把一次取消说成「清洁降级」）。
            throw;
        }
        catch (Exception ex)
        {
            // 包括 journal 已损坏这类意外：旁路证据的维护绝不影响同步结论。
            context.Error.WriteLine($"警告：审计报告保留策略失败（不影响本轮同步结果）：{ex.Message}");
            return new AuditReportWriter.PurgeResult { Failure = ex.Message };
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
        string? auditReportPath,
        AuditReportWriter.PurgeResult? purge,
        FileSync.Abstractions.State.AuditReportRetentionPolicy? retentionPolicy,
        bool fuseConfirmed)
    {
        var lines = new List<string>
        {
            $"计划：{result.Plan.ItemCount} 项（复制 {result.Plan.CopyCount}、删除 {result.Plan.DeleteCount}、无需处理或跳过 {result.Plan.SkippedCount}）",
        };

        // 熔断放行（待办 #24 ①）：**必须大声说出来**。用户手动跳过了一道安全闸，
        // 结果里不能悄无声息 —— 过几天回头查「那批文件到底是谁删的」时，这是唯一线索。
        // 读的是**执行结果里的实际值**，不是命令行开关：预览轮没有执行结果，不该报放行。
        if (result.Execution?.DeleteFuseConfirmed == true)
        {
            lines.Add("⚠ 本轮带 --i-confirm-delete-fuse 运行：删除熔断（比例/绝对数）已被显式放行。"
                + "两侧可用性保护、扫描完整性保护、canonical 保护仍然生效。");
        }

        // 改名就地搬移：搬了多少项（这些项**没有**重传内容）。
        if (result.Plan.MoveCount > 0)
        {
            lines.Add(result.Plan.DirectoryMoveCount > 0
                ? $"其中 {result.Plan.MoveCount} 项为改名就地搬移（对端原地改名，未重传内容），{result.Plan.DirectoryMoveCount} 项是整棵目录搬。"
                : $"其中 {result.Plan.MoveCount} 项为改名就地搬移（对端原地改名，未重传内容）。");
        }

        // 改名搬移的计划改写失败：必须说出来（不许静默降级）。
        if (result.Plan.MoveRewriteDiagnostic is { } moveDiagnostic)
        {
            lines.Add($"⚠ {moveDiagnostic}");
        }

        // 命令行覆盖了任务定义里的审计配置：必须说出来，否则用户会以为改的是任务配置。
        if (result.LeaseId is { } leaseId)
        {
            lines.Add($"多客户端租约：本进程持有 {leaseId}" + (result.LeaseVerifiedBeforeExecution ? "（破坏性动作前已复核持有者仍是自己）。" : "。"));
        }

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

        // 保留策略（Card K）：删了几份必须说出来 —— 「悄悄删审计证据」是这个项目里最不能接受的
        // 动作，即使删的是自己产出的旧报告。降级也要明说（失败不许静默，但也不许改退出码）。
        if (purge is not null && (purge.Deleted > 0 || purge.Degraded))
        {
            if (purge.Deleted > 0)
            {
                var byCount = purge.Candidates.Count(item => item.Reason == AuditReportWriter.ReasonCount);
                var byAge = purge.Candidates.Count(item => item.Reason == AuditReportWriter.ReasonAge);
                var retention = FileSync.Abstractions.State.AuditReportRetentionPolicy.Effective(retentionPolicy);
                lines.Add(
                    $"已按保留策略（{retention.MaxReports} 份 / {retention.MaxAgeDays} 天）清理 {purge.Deleted} 份旧审计报告"
                    + $"（超出份数上限 {byCount} 份 / 超出保留天数 {byAge} 份）；"
                    + "删除前已写入 journal（AuditReportPurged）。");
            }

            if (purge.Degraded)
            {
                lines.Add($"⚠ 审计报告保留策略降级（本轮同步结论不受影响）：{purge.Failure}");
            }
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

        // journal 收敛（内存优化 L1）：做了要说，失败也要说（但不把本轮改成失败）。
        //
        // 为什么失败不改成失败：收敛只影响「journal 多大」，不影响「这轮同步对不对」
        // （用户 2026-12-25 拍板：只记诊断跳过）。
        if (result.JournalMaintenance is { } maintenance)
        {
            if (maintenance.Performed)
            {
                lines.Add(
                    $"journal 已收敛：{SizeOptions.Format(maintenance.BytesBefore)} → {SizeOptions.Format(maintenance.BytesAfter)}"
                    + $"（记录 {maintenance.RecordsBefore} → {maintenance.RecordsAfter}，保留未收敛操作 {maintenance.UnresolvedOperations} 个）。");
            }

            foreach (var diagnostic in maintenance.Diagnostics)
            {
                lines.Add($"⚠ {diagnostic}");
            }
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
