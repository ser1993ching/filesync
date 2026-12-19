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
/// 它把阶段 3 的三块拼图接起来：
/// <list type="number">
/// <item>**变化提示**（FSW 等事件源）→ 置脏标记（<see cref="DirtyFlag"/>）；</item>
/// <item>**置脏标记** → 下一轮强制全量扫描（引擎侧 <c>MonitorStatePath</c>）；</item>
/// <item>**调度**（<see cref="MonitorLoop"/>）：什么时候跑一轮、NAS 掉了怎么办。</item>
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
/// NAS 断开时的行为（这一刀的重点）：
/// <list type="bullet">
/// <item>端点不可达 → **进入等待**并按指数退避重试，不空转、不刷屏；</item>
/// <item>等待期间**本地变化照常记录**（置脏标记），NAS 恢复后一轮强制全量收敛；</item>
/// <item>结束时若端点始终不可达 → **退出码 6**（而不是假装成功返回 0）。</item>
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

        // T3.4 剩余项：`monitor serve` 是同一个监控的**常驻形态**（崩溃重启 + 日志轮转）。
        // 它不重新实现监控，而是把 `monitor ...` 当成子进程拉起来看住。
        if (tokens.Length > 0 && string.Equals(tokens[0], "serve", StringComparison.Ordinal))
        {
            return await RunServeAsync(context, tokens[1..], ct).ConfigureAwait(false);
        }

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

        // 多客户端租约（T2.4 Host 侧开关）：任务定义里 --lease 才启用。
        var lease = LeaseOptions.Resolve(context, definition, task, out var leaseError);
        if (leaseError is not null)
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.ConfigurationInvalid, leaseError);
        }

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
                    new JsonObject { ["recoveryReport"] = JsonEnvelope.ToObject(startup.Recovery, HostEnvelopeJsonContext.Default.RecoveryReport) });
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

            // 4. 调度循环：什么时候跑一轮、端点掉了怎么办。
            var loop = new MonitorLoop(new MonitorLoopOptions
            {
                Interval = interval,
                PollInterval = pollInterval,
                MaxRounds = maxRounds,
            });

            loop.HasChangeAsync = async token =>
            {
                var dirty = await DirtyFlag
                    .ReadAsync(workspace.Layout.MonitorStatePath, token)
                    .ConfigureAwait(false);

                return dirty is { Dirty: true };
            };

            loop.RoundRunner = async (request, token) =>
            {
                // 启动轮与「上一轮失败过」的轮次都要先做恢复：
                // 上一轮可能留下了半个操作（提交中途失败）。
                var runStartup = request.Trigger == MonitorTrigger.Startup || request.RequiresRecovery;

                return await RunRoundAsync(context, workspace, task, audit, request.Trigger, runStartup, lease, token)
                    .ConfigureAwait(false);
            };

            loop.RoundCompleted = evt =>
            {
                var reason = TriggerText(evt.Request.Trigger);

                if (evt.Result.Outcome == MonitorRoundOutcome.Success)
                {
                    context.Error.WriteLine(
                        $"第 {evt.RoundNumber} 轮：{evt.Result.ItemCount} 项计划（{reason}"
                        + (evt.Result.ReconcileForced ? "，本轮因监控标记强制全量" : string.Empty)
                        + "）。");

                    return;
                }

                if (evt.Result.Outcome == MonitorRoundOutcome.HeldElsewhere)
                {
                    // 不是失败：另一个客户端正在同步这个任务，我们本轮什么都没读写。
                    context.Error.WriteLine(
                        $"第 {evt.RoundNumber} 轮跳过（{reason}）：另一个客户端持有任务租约，本轮未读写。（{evt.Result.Error}）");
                    return;
                }

                context.Error.WriteLine(
                    $"⚠ 第 {evt.RoundNumber} 轮失败（{reason}）：{evt.Result.Error}");
            };

            loop.EnteredWait = delay =>
                context.Error.WriteLine(
                    $"⚠ 端点不可达：进入等待，{delay.TotalSeconds:0.#} 秒后再试。"
                    + "此期间本地变化仍会记录，端点恢复后自动做一次全量对账。");

            loop.Recovered = () =>
                context.Error.WriteLine("✓ 端点已恢复，继续同步。");

            var report = await loop.RunAsync(ct).ConfigureAwait(false);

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
                ["rounds"] = report.Rounds,
                ["changeRounds"] = report.ChangeRounds,
                ["periodicRounds"] = report.PeriodicRounds,
                ["failedRounds"] = report.FailedRounds,
                ["unavailableWaits"] = report.UnavailableWaits,
                ["manualRounds"] = report.ManualRounds,
                ["leaseHeldRounds"] = report.LeaseHeldRounds,
                ["lease"] = new JsonObject
                {
                    ["enabled"] = definition.Lease,
                    ["heldRounds"] = report.LeaseHeldRounds,
                },
                ["endpointAvailable"] = report.EndpointAvailable,
                ["recoveredAfterOutage"] = report.RecoveredAfterOutage,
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
                ["startedAtUtc"] = startedUtc.ToString("O", CultureInfo.InvariantCulture),
                ["finishedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["elapsedSeconds"] = Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
                ["hintCount"] = monitor.Report.HintCount,
                ["reconcileHintCount"] = monitor.Report.ReconcileHintCount,
                ["dirtyTransitionCount"] = monitor.Report.DirtyTransitionCount,
                ["waitingSinceUtc"] = report.WaitingSinceUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["lastError"] = report.LastError,
            };

            var lines = new List<string>
            {
                $"监控结束：共 {report.Rounds} 轮（变化触发 {report.ChangeRounds}、周期触发 {report.PeriodicRounds}、失败 {report.FailedRounds}）。",
                $"事件提示：{monitor.Report.HintCount} 条（其中必须对账 {monitor.Report.ReconcileHintCount} 条）。",
            };

            foreach (var note in notes)
            {
                lines.Add(note);
            }

            if (report.UnavailableWaits > 0)
            {
                lines.Add(
                    $"⚠ 端点不可达 {report.UnavailableWaits} 次"
                    + (report.WaitingSinceUtc is { } since ? $"（自 {since.ToString("u", CultureInfo.InvariantCulture)} 起）" : string.Empty)
                    + "。");
            }

            if (report.FailedRounds > 0)
            {
                lines.Add($"⚠ 有 {report.FailedRounds} 轮失败：{report.LastError}");
            }

            if (report.LeaseHeldRounds > 0)
            {
                lines.Add($"租约被其它客户端持有：{report.LeaseHeldRounds} 轮（那些轮次未读写任何文件）。");
            }

            if (report.ManualRounds > 0)
            {
                lines.Add(
                    $"⚠ 有 {report.ManualRounds} 轮需要人工处理：{report.LastError}"
                    + "（监控不会替你做破坏性动作）。");
            }

            // 退出码是对外契约：端点始终不可达 → 6；有轮次要人拍板 → 5；否则 0。
            // 不能让脚本以为「同步正常结束」。
            var exitCode = ResolveExitCode(report);

            if (exitCode != ExitCodes.Success)
            {
                var message = exitCode == ExitCodes.EndpointUnavailable
                    ? "端点始终不可达：监控期间没有完成任何同步。"
                        + $"最后错误：{report.LastError}"
                    : $"监控期间有 {report.ManualRounds} 轮需要人工处理：{report.LastError}";

                if (!context.Json)
                {
                    foreach (var line in lines)
                    {
                        context.Output.WriteLine(line);
                    }
                }

                return CommandOutput.Fail(context, "monitor", exitCode, message, diagnostics, result);
            }

            return CommandOutput.Succeed(context, "monitor", result, diagnostics, lines);
        }
    }

    /// <summary>
    /// 监控跑完之后该返回哪个退出码（纯函数，便于逐个情形断言）。
    ///
    /// 三档语义：
    /// <list type="bullet">
    /// <item><b>6（端点不可用）</b>：端点自始至终不可达 —— 监控什么也没同步成；</item>
    /// <item><b>5（需人工处理）</b>：有轮次要人拍板（远端看起来被清空 / 恢复未收敛）；</item>
    /// <item><b>0</b>：正常结束。</item>
    /// </list>
    /// 「不可达」优先于「需人工处理」：端点从来没通的时候，先解决连通性。
    /// </summary>
    public static int ResolveExitCode(MonitorLoopReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (!report.EndpointAvailable)
        {
            return ExitCodes.EndpointUnavailable;
        }

        return report.ManualRounds > 0 ? ExitCodes.ManualInterventionRequired : ExitCodes.Success;
    }

    /// <summary>触发原因的人话。</summary>
    private static string TriggerText(MonitorTrigger trigger) => trigger switch
    {
        MonitorTrigger.Startup => "启动对齐",
        MonitorTrigger.Change => "变化触发",
        _ => "周期触发",
    };

    /// <summary>跑一轮同步。</summary>
    private static async Task<MonitorRoundResult> RunRoundAsync(
        CliContext context,
        TaskWorkspace workspace,
        SyncTask task,
        FileSync.Engine.Audit.AuditScheduleOptions? audit,
        MonitorTrigger trigger,
        bool runStartupSequence,
        LeaseWiring? lease,
        CancellationToken ct)
    {
        var options = workspace.BuildEngineOptions(
            previewOnly: false,
            runStartupSequence: runStartupSequence,
            audit: audit,
            lease: lease);

        try
        {
            var result = await new SyncEngine(options)
                .RunAsync(task, workspace.Journal, workspace.BaseStore, ct)
                .ConfigureAwait(false);

            return new MonitorRoundResult(
                MonitorRoundOutcome.Success,
                ItemCount: result.Plan.ItemCount,
                ReconcileForced: result.ReconcileForced);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EndpointException ex)
        {
            // 端点不可达（NAS 掉线）与其它失败要分开：
            // 前者是「等一等就会好」，后者是「要人来处理」。
            var outcome = ex.IsAvailabilityLoss
                ? MonitorRoundOutcome.EndpointUnavailable
                : MonitorRoundOutcome.Failed;

            return new MonitorRoundResult(outcome, ex.Message, ex.Kind);
        }
        catch (LeaseNotHeldException ex)
        {
            // 另一个客户端持有租约：本轮整轮未启动（不读写）——正常的多客户端共存。
            return new MonitorRoundResult(MonitorRoundOutcome.HeldElsewhere, ex.Message);
        }
        catch (LeaseLostException ex)
        {
            // 中途丢了租约：已立即停手；下一轮会先做恢复再重试。
            return new MonitorRoundResult(MonitorRoundOutcome.Failed, ex.Message);
        }
        catch (EmptySideGuardException ex)
        {
            // 远端看起来被清空 —— 要人拍板，不是「再试一次就会好」。
            return new MonitorRoundResult(
                MonitorRoundOutcome.RequiresManualIntervention,
                ex.Message);
        }
        catch (RecoveryBlockedException ex)
        {
            return new MonitorRoundResult(
                MonitorRoundOutcome.RequiresManualIntervention,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MonitorRoundResult(MonitorRoundOutcome.Failed, ex.Message);
        }
    }

    /// <summary>
    /// 给一侧装事件源。
    ///
    /// 本地卷装 FSW（T3.1）；远端（SMB）装 SMB Change Notification（T3.3），
    /// 但**只有探测定实了变化通知能力才装** —— 端点不具备该能力时，
    /// 宁可明确说「这一侧靠周期对账覆盖」，也不装一个大概率不工作的监视器。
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
            AddRemoteSource(descriptor, side, sources, rows, notes);
            return;
        }

        try
        {
            var source = new FileSystemWatcherChangeSource(new FileSystemWatcherChangeSourceOptions
            {
                RootPath = descriptor.CanonicalRootPath,
            });

            sources.Add(source);

            rows.AddNode(new JsonObject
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
    /// 给远端（SMB）一侧装 SMB Change Notification 事件源（T3.3）。
    ///
    /// 装之前必须看能力档案：<see cref="EndpointCapabilities.ChangeNotification"/>
    /// 是探测出来的（真的改一个文件看通知能不能到），不是猜的。
    /// 没有这个能力就明说「靠周期对账覆盖」——
    /// 事件只是提示，少一份提示不影响正确性（周期对账兜底），
    /// 但装一个不工作的监视器会让人以为「远端有变化就会立刻同步」。
    /// </summary>
    private static void AddRemoteSource(
        EndpointDescriptor descriptor,
        string side,
        List<IChangeSource> sources,
        JsonArray rows,
        List<string> notes)
    {
        if (!descriptor.Capabilities.HasFlag(EndpointCapabilities.ChangeNotification))
        {
            notes.Add(
                $"{side.ToUpperInvariant()} 侧（{descriptor.Kind}）没有事件源："
                + "能力探测未取得变化通知，该侧靠周期对账覆盖。");
            return;
        }

        try
        {
            var source = new SmbChangeNotificationSource(new SmbChangeNotificationSourceOptions
            {
                RootPath = descriptor.CanonicalRootPath,
            });

            sources.Add(source);

            rows.AddNode(new JsonObject
            {
                ["side"] = side,
                ["kind"] = "smbcn",
                ["root"] = descriptor.CanonicalRootPath,
                ["reliable"] = false,
            });

            notes.Add(
                $"{side.ToUpperInvariant()} 侧使用 SMB 变化通知：仅提示，不可靠"
                + "（服务端可能不投递、可能丢）；一致性仍靠周期对账。");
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
    internal static bool TryParseDuration(string text, out TimeSpan duration)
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

    // ---------------------------------------------------------------- monitor serve

    /// <summary>`monitor serve` 的选项（其余监控参数原样透传给子进程）。</summary>
    /// <remarks>
    /// ℓ 注意第二个参数是 ValueOptions、第三个才是 FlagOptions（`CommandSpec(Name, ValueOptions, FlagOptions)`）。
    /// 把 `interval/poll-interval/max-rounds` 写到第三个位置会把它们当成开关，
    /// 紧跟的值变成位置参数 → “无法识别参数 '0'”。
    /// </remarks>
    private static readonly CommandSpec ServeSpec = new(
        "monitor",
        ["task-id", "log-path", "log-max-bytes", "log-max-files", "max-restarts",
         "interval", "poll-interval", "max-rounds"],
        []);

    /// <summary>日志单个文件的默认上限（8 MB）。</summary>
    public static readonly long DefaultLogMaxBytes = 8L * 1024 * 1024;

    /// <summary>日志默认保留几个历史文件。</summary>
    public const int DefaultLogMaxFiles = 5;

    /// <summary>
    /// 执行 <c>monitor serve</c>：把 <c>monitor</c> 当子进程拉起来看住，
    /// 崩了就按退出码判定要不要重启（见 <see cref="MonitorSupervisor.ShouldRestart"/>），
    /// 并把监管事件与子进程的轮次输出都写进按大小轮转的日志。
    ///
    /// ### 它**不做**什么
    ///
    /// 不重新实现监控。恢复 → 清理、事件源、置脏、周期轮次、跨轮退避全在子进程里跑，
    /// 这里只负责「活着、留痕、别把磁盘写满」。
    ///
    /// ### 日志落在哪
    ///
    /// 默认 `<任务状态目录>/logs/monitor.log`（跟着任务走，多任务互不串）。
    /// </summary>
    private static async Task<int> RunServeAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        var parsed = CliOptions.Parse(tokens, ServeSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, parsed.Error!);
        }

        if (!TryParseMaxRestarts(parsed.Value("max-restarts"), out var maxRestarts, out var restartError))
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, restartError!);
        }

        if (!TryParseLogMaxBytes(parsed.Value("log-max-bytes"), out var maxBytes, out var bytesError))
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, bytesError!);
        }

        if (!TryParseLogMaxFiles(parsed.Value("log-max-files"), out var maxFiles, out var filesError))
        {
            return CommandOutput.Fail(context, "monitor", ExitCodes.UsageError, filesError!);
        }

        var load = TaskLoader.TryLoad(context, "monitor", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var logPath = parsed.Value("log-path");

        if (string.IsNullOrWhiteSpace(logPath))
        {
            logPath = Path.Combine(context.TaskStateRoot(definition.TaskId), "logs", "monitor.log");
        }

        // 子进程要原样收到的监控参数：只挑自己认识的那些，**不把 serve 专属选项传下去**
        // （子进程不认识 --log-path / --max-restarts，传下去会直接退出码 2）。
        //
        // 全局选项 `--data-root` **必须**传：不传的话子进程会用自己的默认数据根，
        // 于是找不到任务、直接退出码 3（或者更糟 —— 认错了一个同 id 的任务）。
        // 实测踩过：子进程一直退出码 2/3，监管者却报「不重启」看起来「正常」。
        var childArguments = new List<string> { "--data-root", context.DataRoot, "monitor" };

        AppendIfPresent(childArguments, "--task-id", definition.TaskId);
        AppendIfPresent(childArguments, "--interval", parsed.Value("interval"));
        AppendIfPresent(childArguments, "--poll-interval", parsed.Value("poll-interval"));
        AppendIfPresent(childArguments, "--max-rounds", parsed.Value("max-rounds"));

        RotatingLog log;

        try
        {
            log = new RotatingLog(logPath, maxBytes, maxFiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandOutput.Fail(
                context,
                "monitor",
                ExitCodes.EndpointUnavailable,
                $"无法打开日志文件「{logPath}」：{ex.Message}",
                new JsonObject { ["logPath"] = logPath });
        }

        using (log)
        {
            log.WriteLine(DateTimeOffset.UtcNow, $"监管启动：任务 {definition.TaskId}。");
            log.WriteLine(DateTimeOffset.UtcNow, $"日志落点：{logPath}（上限 {maxBytes} 字节 × {maxFiles + 1} 个文件）。");

            var supervisor = new MonitorSupervisor();
            var launcher = ResolveHostLauncher();
            var fullArguments = new List<string>(launcher.Prefix);
            fullArguments.AddRange(childArguments);

            var report = await supervisor.RunAsync(
                    MonitorSupervisor.CreateProcessLauncher(launcher.FileName, fullArguments),
                    new MonitorSupervisorOptions
                    {
                        MaxRestarts = maxRestarts,
                        Log = log.WriteLine,
                    },
                    ct)
                .ConfigureAwait(false);

            log.WriteLine(DateTimeOffset.UtcNow, report.Summary);

            CommandOutput.Succeed(
                context,
                "monitor",
                new JsonObject { ["supervisor"] = MonitorSupervisorReport.ToJson(report) },
                lines: [report.Summary]);

            // 监管的退出码：跑满次数或被取消 → 0；最后一次是「需人工处理」就如实上报 5。
            var last = report.History.Count > 0 ? report.History[^1].ExitCode : ExitCodes.Success;

            return last == ExitCodes.ManualInterventionRequired
                ? ExitCodes.ManualInterventionRequired
                : ExitCodes.Success;
        }
    }

    private static void AppendIfPresent(List<string> arguments, string option, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        arguments.Add(option);
        arguments.Add(value);
    }

    /// <summary>
    /// 找要拉起的 Host 入口。返回 <c>(可执行文件, 前置参数)</c>。
    ///
    /// ### 为什么不能直接用 <c>Environment.ProcessPath</c>
    ///
    /// 部署成 `FileSync.Host.exe` 时它是对的 —— 用同一个入口跑子进程，保证了
    /// 「前台跑 monitor」与「serve 跑 monitor」是同一份代码路径。
    ///
    /// 但它 **不是总是 Host**：被别的宿主进程调用时（例如测试宿主、将来的 UI 内嵌），
    /// `ProcessPath` 指向那个宿主，拿它去跑 `monitor` 就是一个不存在的命令。
    /// 实测踩过：子进程一启动就退出码 2，监管者按策略判定「不重启」，
    /// 日志里看起来一切正常，实际从未同步过一次 —— 这是最难查的一类「看起来能跑」。
    ///
    /// 所以依次找：①当前进程目录下的 `FileSync.Host.exe`；
    /// ②当前进程目录下的 `FileSync.Host.dll`（用 `dotnet` 跑）；
    /// ③实在找不到才退回 `ProcessPath`（让子进程自己报用法错误，比静默失败强）。
    /// </summary>
    private static (string FileName, IReadOnlyList<string> Prefix) ResolveHostLauncher()
    {
        var directory = AppContext.BaseDirectory;

        var exePath = Path.Combine(directory, "FileSync.Host.exe");
        if (File.Exists(exePath))
        {
            return (exePath, []);
        }

        var dllPath = Path.Combine(directory, "FileSync.Host.dll");
        if (File.Exists(dllPath))
        {
            return ("dotnet", [dllPath]);
        }

        var current = Environment.ProcessPath;

        return string.IsNullOrEmpty(current) ? ("dotnet", []) : (current, []);
    }

    /// <summary>
    /// 解析 <c>--max-restarts</c>。
    ///
    /// **不复用** <see cref="TryParseMaxRounds"/>：那份的报错文案写的是 <c>--max-rounds</c>，
    /// 用户敲错 <c>--max-restarts</c> 却被告知 <c>--max-rounds</c> 非法，是纯误导。
    /// </summary>
    private static bool TryParseMaxRestarts(string? text, out int? maxRestarts, out string? error)
    {
        maxRestarts = null;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 1)
        {
            error = $"--max-restarts 必须是 ≥ 1 的整数（不给 = 一直重启）：「{text}」。";
            return false;
        }

        maxRestarts = parsed;
        return true;
    }

    /// <summary>解析 <c>--log-max-bytes</c>。</summary>
    private static bool TryParseLogMaxBytes(string? text, out long maxBytes, out string? error)
    {
        maxBytes = DefaultLogMaxBytes;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 1024)
        {
            error = $"--log-max-bytes 必须是 ≥ 1024 的整数（字节）：「{text}」。";
            return false;
        }

        maxBytes = parsed;
        return true;
    }

    /// <summary>解析 <c>--log-max-files</c>。</summary>
    private static bool TryParseLogMaxFiles(string? text, out int maxFiles, out string? error)
    {
        maxFiles = DefaultLogMaxFiles;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0)
        {
            error = $"--log-max-files 必须是 ≥ 0 的整数：「{text}」。";
            return false;
        }

        maxFiles = parsed;
        return true;
    }
}
