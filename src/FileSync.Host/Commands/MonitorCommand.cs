using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Monitoring;

namespace FileSync.Host.Commands;

/// <summary>
/// 持续监控命令：<c>monitor --task-id &lt;id&gt;</c>。
///
/// 它把阶段 3 的两块拼图接起来：
/// <list type="number">
/// <item>**变化提示**（FSW 等事件源）→ 置脏标记（<see cref="DirtyFlag"/>）；</item>
/// <item>**置脏标记** → 下一轮强制全量扫描（引擎侧 <c>MonitorStatePath</c>）。</item>
/// </list>
///
/// 四条纪律（都是规范里的硬要求，不是偏好）：
/// <list type="bullet">
/// <item><b>监控启动永不早于恢复完成</b>：启动序列（恢复 → 清理）没收敛就不许开监视
/// （退出码 5，需人工处理）。</item>
/// <item><b>监控层不产生删除结论</b>：它只置脏；「某文件没了」只能由完整扫描得出。</item>
/// <item><b>事件不可信</b>：FSW 会丢事件，所以每一轮都靠完整扫描收敛，
/// 周期对账是最后一道兜底。</item>
/// <item><b>没有事件源也要能跑</b>：远端（SMB）侧事件提示尚未实现（T3.3），
/// 那一侧靠周期对账覆盖，命令照常工作并把这件事说清楚。</item>
/// </list>
///
/// 退出码：0 正常结束（跑满轮数或被取消）；2 用法错误；3 配置非法；
/// 5 需人工处理（恢复未收敛 / 删除熔断）；6 端点或环境不可用。
/// </summary>
public static class MonitorCommand
{
    /// <summary>默认周期轮次间隔（15 分钟）。</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);

    /// <summary>默认轮询间隔（1 秒）：检查置脏标记的节奏。</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    private static readonly CommandSpec Spec = new(
        "monitor",
        ["task-id", "interval", "poll-interval", "max-rounds"],
        []);

    /// <summary>执行 <c>monitor</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, parsed.Error!);
        }

        if (!TryParseInterval(parsed.Value("interval"), out var interval, out var intervalError))
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, intervalError!);
        }

        if (!TryParsePollInterval(parsed.Value("poll-interval"), out var pollInterval, out var pollError))
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, pollError!);
        }

        if (!TryParseMaxRounds(parsed.Value("max-rounds"), out var maxRounds, out var roundsError))
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, roundsError!);
        }

        var load = TaskLoader.TryLoad(context, "monitor", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var build = TaskLoader.TryBuild(context, "monitor", definition, out var task);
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
            return CommandOutput.Fail(context, "monitor", ExitCodes.ConfigurationInvalid, ex.Message);
        }

        using (workspace)
        {
            await workspace.InitializeAsync(ct).ConfigureAwait(false);

            // 周期对账配置沿用任务定义（命令行不覆盖：monitor 是长期进程，
            // 让它按任务里的周期走更符合直觉）。
            AuditOptions.Resolve(
                definition,
                null,
                null,
                out var audit,
                out var auditSource,
                out _);

            var startedUtc = DateTimeOffset.UtcNow;
            var stopwatch = Stopwatch.StartNew();

            // 1. 启动序列（恢复 → 清理）。恢复没收敛就不许开监视 —— 硬约束。
            StartupSequenceReport startup;
            try
            {
                startup = await new StartupSequence()
                    .RunAsync(task, workspace.Journal, workspace.BaseStore, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CommandOutput.Fail(context, "monitor", ExitCodes.Success, "监控已被取消。");
            }

            if (!startup.CanStartMonitoring)
            {
                return CommandOutput.Fail(
                    context,
                    "monitor",
                    ExitCodes.ManualInterventionRequired,
                    "启动恢复未收敛（journal 损坏或存在需人工恢复的操作），持续监控已拒绝启动。",
                    new JsonObject { ["recoveryReport"] = JsonEnvelope.ToObject(startup.Recovery) });
            }

            // 2. 事件源：本地卷用 FSW；远端（SMB）侧暂时没有事件源（T3.3）。
            var sources = new List<IChangeSource>();
            var sourceRows = new JsonArray();
            var notes = new List<string>();

            AddSource(task.EndpointA, "a", sources, sourceRows, notes);
            AddSource(task.EndpointB, "b", sources, sourceRows, notes);

            // 3. 监控编排层：提示 → 置脏。
            await using var monitor = new ChangeMonitor(sources, workspace.Layout.MonitorStatePath);
            await monitor.StartAsync(startup, ct).ConfigureAwait(false);

            var monitorLoop = monitor.RunAsync(ct);

            var rounds = 0;
            var changeRounds = 0;
            var periodicRounds = 0;
            var failedRounds = 0;
            string? lastError = null;
            var needsRecovery = false;

            // 启动对齐：先跑一轮。
            // 用户启动监控的动机多半是「让它开始同步」，而不是「等我改了文件你再说」——
            // 启动时先对齐一次，状态就有了明确的起点（也让 --max-rounds 立刻有意义）。
            var startupRound = await RunRoundAsync(
                    context,
                    workspace,
                    task,
                    audit,
                    Trigger.Startup,
                    runStartupSequence: true,
                    ct)
                .ConfigureAwait(false);

            rounds++;

            if (startupRound.Failed)
            {
                failedRounds++;
                lastError = startupRound.Error;

                // 下一轮先做恢复：上一轮可能留下了半个操作（提交中途失败）。
                needsRecovery = true;
            }

            // --interval 0 = 只在有变化时跑（周期轮次彻底关闭）。
            var nextPeriodicAt = interval <= TimeSpan.Zero
                ? DateTimeOffset.MaxValue
                : DateTimeOffset.UtcNow + interval;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (maxRounds is { } limit && rounds >= limit)
                    {
                        break;
                    }

                    var trigger = await EvaluateTriggerAsync(workspace, nextPeriodicAt, ct).ConfigureAwait(false);

                    if (trigger is not { } roundTrigger)
                    {
                        await Task.Delay(pollInterval, ct).ConfigureAwait(false);
                        continue;
                    }

                    var round = await RunRoundAsync(
                            context,
                            workspace,
                            task,
                            audit,
                            roundTrigger,
                            needsRecovery,
                            ct)
                        .ConfigureAwait(false);

                    rounds++;
                    needsRecovery = false;

                    if (round.Failed)
                    {
                        failedRounds++;
                        lastError = round.Error;

                        // 下一轮先做恢复：上一轮可能留下了半个操作（提交中途失败）。
                        needsRecovery = true;
                    }
                    else if (roundTrigger == Trigger.Change)
                    {
                        changeRounds++;
                    }
                    else
                    {
                        periodicRounds++;
                        nextPeriodicAt = DateTimeOffset.UtcNow + interval;
                    }

                    await Task.Delay(pollInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Ctrl+C：先让命令自己收尾（Host 已经把取消接好了）。
            }

            await monitor.StopAsync(CancellationToken.None).ConfigureAwait(false);

            try
            {
                await monitorLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消导致的结束，正常。
            }

            stopwatch.Stop();

            var result = new JsonObject
            {
                ["taskId"] = definition.TaskId,
                ["rounds"] = rounds,
                ["changeRounds"] = changeRounds,
                ["periodicRounds"] = periodicRounds,
                ["failedRounds"] = failedRounds,
                ["interval"] = AuditOptions.FormatDuration(interval),
                ["pollInterval"] = AuditOptions.FormatDuration(pollInterval),
                ["maxRounds"] = maxRounds,
                ["sources"] = sourceRows,
                ["notes"] = JsonEnvelope.ToArray(notes),
                ["audit"] = new JsonObject
                {
                    ["enabled"] = audit is not null,
                    ["source"] = auditSource,
                },
            };

            var diagnostics = new JsonObject
            {
                ["dataRoot"] = stateRoot,
                ["startedAtUtc"] = startedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["finishedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["elapsedSeconds"] = Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
                ["hintCount"] = monitor.Report.HintCount,
                ["reconcileHintCount"] = monitor.Report.ReconcileHintCount,
                ["dirtyTransitionCount"] = monitor.Report.DirtyTransitionCount,
                ["lastError"] = lastError,
            };

            var lines = new List<string>
            {
                $"监控结束：共 {rounds} 轮（启动对齐 1、变化触发 {changeRounds}、周期触发 {periodicRounds}、失败 {failedRounds}）。",
                $"事件提示：{monitor.Report.HintCount} 条（其中必须对账 {monitor.Report.ReconcileHintCount} 条）。",
            };

            foreach (var note in notes)
            {
                lines.Add(note);
            }

            if (failedRounds > 0)
            {
                lines.Add($"⚠ 有 {failedRounds} 轮失败：{lastError}");
            }

            return CommandOutput.Succeed(context, "monitor", result, diagnostics, lines);
        }
    }

    /// <summary>轮次触发原因。</summary>
    private enum Trigger
    {
        /// <summary>启动对齐轮（监控启动时先同步一次）。</summary>
        Startup,

        /// <summary>有变化（置脏标记为脏）。</summary>
        Change,

        /// <summary>周期到了（最终一致性的兜底）。</summary>
        Periodic,
    }

    /// <summary>
    /// 判断这一轮该不该跑：脏 → 变化触发；否则看周期是否到了。
    ///
    /// 「脏」的判断只读那一个小标记文件（不重放 journal），所以轮询很便宜。
    /// </summary>
    private static async Task<Trigger?> EvaluateTriggerAsync(
        TaskWorkspace workspace,
        DateTimeOffset nextPeriodicAt,
        CancellationToken ct)
    {
        var dirty = await DirtyFlag.ReadAsync(workspace.Layout.MonitorStatePath, ct).ConfigureAwait(false);

        if (dirty is { Dirty: true })
        {
            return Trigger.Change;
        }

        return DateTimeOffset.UtcNow >= nextPeriodicAt ? Trigger.Periodic : null;
    }

    /// <summary>跑一轮同步。</summary>
    private static async Task<(bool Failed, string? Error)> RunRoundAsync(
        CliContext context,
        TaskWorkspace workspace,
        SyncTask task,
        FileSync.Engine.Audit.AuditScheduleOptions? audit,
        Trigger trigger,
        bool runStartupSequence,
        CancellationToken ct)
    {
        var options = workspace.BuildEngineOptions(
            previewOnly: false,
            runStartupSequence: runStartupSequence,
            audit: audit);

        try
        {
            var result = await new SyncEngine(options)
                .RunAsync(task, workspace.Journal, workspace.BaseStore, ct)
                .ConfigureAwait(false);

            var reason = trigger switch
            {
                Trigger.Startup => "启动对齐",
                Trigger.Change => "变化触发",
                _ => "周期触发",
            };

            context.Error.WriteLine(
                $"第 {result.Plan.ItemCount} 项计划（{reason}"
                + (result.ReconcileForced ? "，本轮因监控标记强制全量" : string.Empty)
                + "）。");

            return (false, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EmptySideGuardException ex)
        {
            return (true, ex.Message);
        }
        catch (RecoveryBlockedException ex)
        {
            return (true, ex.Message);
        }
        catch (EndpointException ex)
        {
            return (true, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (true, ex.Message);
        }
    }

    /// <summary>
    /// 给一侧装事件源。
    ///
    /// 只有本地卷装 FSW：UNC/SMB 的变化通知是另一条实现（T3.3），
    /// 这里**明确说不装**，而不是装一个大概率不工作的监视器。
    /// </summary>
    private static void AddSource(
        IFileSystemEndpoint endpoint,
        string side,
        List<IChangeSource> sources,
        JsonArray rows,
        List<string> notes)
    {
        var descriptor = endpoint.Descriptor;

        if (descriptor.Kind is not (EndpointKind.LocalNtfs or EndpointKind.LocalFileSystem))
        {
            notes.Add(
                $"{side.ToUpperInvariant()} 侧（{descriptor.Kind}）没有事件源："
                + "SMB 变化提示尚未实现（T3.3），该侧靠周期对账覆盖。");
            return;
        }

        try
        {
            var source = new FileSystemWatcherChangeSource(new FileSystemWatcherChangeSourceOptions
            {
                RootPath = descriptor.CanonicalRootPath,
            });

            sources.Add(source);

            rows.Add(new JsonObject
            {
                ["side"] = side,
                ["kind"] = "fsw",
                ["root"] = descriptor.CanonicalRootPath,
                ["reliable"] = false,
            });
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            notes.Add($"{side.ToUpperInvariant()} 侧事件源不可用：{ex.Message}（该侧靠周期对账覆盖）。");
        }
    }

    /// <summary>
    /// 解析时长（<c>500ms</c> / <c>1s</c> / <c>15m</c> / <c>1h</c> / <c>7d</c>）。
    ///
    /// 单独写一份而不复用 <see cref="AuditOptions.TryParseDuration"/>：审计间隔的语法是
    /// 「小时/天/分钟」那一档（用户照着 <c>--audit-interval 24h</c> 学的），
    /// 而监控的轮询间隔需要毫秒精度（<c>200ms</c>）。
    /// 两处语法不同是**故意的**，不是遗漏。
    /// </summary>
    private static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = default;

        if (string.IsNullOrWhiteSpace(text) || text.Length < 2)
        {
            return false;
        }

        // 毫秒后缀要先处理：「200ms」的尾字符是 's'，直接按秒解析会把 "200m" 当数 → 失败。
        if (text.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            if (!double.TryParse(
                    text[..^2],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var milliseconds)
                || milliseconds <= 0)
            {
                return false;
            }

            duration = TimeSpan.FromMilliseconds(milliseconds);
            return true;
        }

        var unit = char.ToLowerInvariant(text[^1]);
        var number = text[..^1];

        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0)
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

    /// <summary>解析 <c>--interval</c>（<c>15m</c> / <c>1h</c> / <c>0</c> = 关闭周期轮次）。</summary>
    private static bool TryParseInterval(string? text, out TimeSpan interval, out string? error)
    {
        interval = DefaultInterval;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        // "0" = 只在有变化时跑（用户明确不要周期轮次）。
        if (text.Trim() is "0" or "0s" or "0m" or "0h")
        {
            interval = TimeSpan.Zero;
            return true;
        }

        if (!TryParseDuration(text, out var parsed) || parsed <= TimeSpan.Zero)
        {
            error = $"--interval 取值非法：「{text}」（可用 15m / 1h / 7d；0 = 关闭周期轮次）。";
            return false;
        }

        interval = parsed;
        return true;
    }

    /// <summary>解析 <c>--poll-interval</c>（检查置脏标记的节奏）。</summary>
    private static bool TryParsePollInterval(string? text, out TimeSpan poll, out string? error)
    {
        poll = DefaultPollInterval;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!TryParseDuration(text, out var parsed) || parsed <= TimeSpan.Zero)
        {
            error = $"--poll-interval 取值非法：「{text}」（可用 200ms / 1s / 5s / 1m）。";
            return false;
        }

        poll = parsed;
        return true;
    }

    /// <summary>解析 <c>--max-rounds</c>（跑满多少轮就停；不给 = 不限）。</summary>
    private static bool TryParseMaxRounds(string? text, out int? maxRounds, out string? error)
    {
        maxRounds = null;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!int.TryParse(text, out var parsed) || parsed < 1)
        {
            error = $"--max-rounds 必须是 ≥ 1 的整数：「{text}」。";
            return false;
        }

        maxRounds = parsed;
        return true;
    }
}
