using System.Text.Json.Nodes;
using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Audit;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Model;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Sync;
using FileSync.Host.Commands;
using FileSync.Host.Ipc;
using FileSync.Platform.Windows.Monitoring;

namespace FileSync.Host.Monitoring;

/// <summary>
/// **单任务**的自动同步循环：一条 <see cref="ChangeMonitor"/> + 一条 <see cref="MonitorLoop"/>。
///
/// ### 为什么要有这个类（#40 方案 A 第 3 步）
///
/// 原先「单任务监控循环」的组装代码直接写在 <see cref="MonitorCommand"/> 里，
/// 带着一堆单任务假设（单一 <c>task</c>、单一 <c>workspace</c>、单一 <c>lease</c>）。
/// 要让 <c>ipc serve</c> 每隔 C 个任务各起一条循环，就必须把这段抽出来复用 ——
/// **不是把 MonitorCommand 复制 N 份**（那样进程数解决了，互斥、能力探测、
/// 异常隔离还都是散的）。
///
/// ### 与 <c>monitor</c> 命令的关系
///
/// 前台 <c>monitor --task-id X</c> 用它的**一个**实例；
/// 合并后的常驻形态用它的 N 个实例（每个 AutoSync 任务一个）。
/// 两条路走的是同一份循环代码 —— 这一点很要紧：
/// 排障形态看到的轮次与常驻形态不一致，才是最坑的。
///
/// ### 任务级串行（#39 的解法）
///
/// 传了 <see cref="TaskSerialGate"/> 时，**每一轮先抢门闩**：
/// 抢不到就整轮跳过（<see cref="MonitorRoundOutcome.HeldElsewhere"/>），不排队。
/// 不排队是因为自动轮次的语义是「有变化就对齐」，排队只会堆出一堆过时轮次；
/// 下一轮周期轮会兜底，**不丢正确性**。
///
/// ### 生命周期
///
/// <b>不拥有</b> <see cref="TaskWorkspace"/>（调用方负责 dispose）——
/// 因为调用方还要用它做别的事（例如 StatusCommand 之外的诊断）。
/// 自己拥有 <see cref="ChangeMonitor"/>（在 <see cref="DisposeAsync"/> 里停掉）。
/// </summary>
public sealed class TaskSyncLoop : IAsyncDisposable
{
    private readonly SyncTask _task;
    private readonly TaskWorkspace _workspace;
    private readonly AuditScheduleOptions? _audit;
    private readonly LeaseWiring? _lease;
    private readonly TaskSerialGate? _gate;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _pollInterval;
    private readonly int? _maxRounds;
    private readonly Action<string>? _log;
    private readonly Action<MonitorRoundEvent>? _roundCompleted;

    private ChangeMonitor? _monitor;
    private Task? _monitorTask;
    private int _disposed;

    /// <summary>构造自动同步循环。</summary>
    /// <param name="task">运行时任务（含两个端点实例）。</param>
    /// <param name="workspace">任务工作区（调用方拥有生命周期）。</param>
    /// <param name="audit">周期对账配置（null = 不启用）。</param>
    /// <param name="lease">多客户端租约（null = 不启用）。</param>
    /// <param name="gate">进程内任务级串行门闩（null = 不串行，等效旧行为）。</param>
    /// <param name="interval">无变化时的周期对账间隔。</param>
    /// <param name="pollInterval">轮询脏标记的间隔。</param>
    /// <param name="maxRounds">最多跑几轮（null = 无限）。</param>
    /// <param name="log">日志回调（null = 不打日志）。</param>
    /// <param name="roundCompleted">
    /// 每轮结束回调（null = 不通知）。
    /// 常驻管理器靠它数「连续非端点类失败」，到上限就停这条循环 ——
    /// 端点不可达不算失败，不走它。
    /// </param>
    public TaskSyncLoop(
        SyncTask task,
        TaskWorkspace workspace,
        AuditScheduleOptions? audit = null,
        LeaseWiring? lease = null,
        TaskSerialGate? gate = null,
        TimeSpan? interval = null,
        TimeSpan? pollInterval = null,
        int? maxRounds = null,
        Action<string>? log = null,
        Action<MonitorRoundEvent>? roundCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(workspace);

        _task = task;
        _workspace = workspace;
        _audit = audit;
        _lease = lease;
        _gate = gate;
        _interval = interval ?? TimeSpan.FromMinutes(15);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _maxRounds = maxRounds;
        _log = log;
        _roundCompleted = roundCompleted;
    }

    /// <summary>启动序列报告（<see cref="RunAsync"/> 之后才有值）。</summary>
    public StartupSequenceReport? Startup { get; private set; }

    /// <summary>事件源清单（给 JSON 输出用）。</summary>
    public JsonArray SourceRows { get; } = [];

    /// <summary>事件源相关提示（给 JSON 与日志用）。</summary>
    public List<string> SourceNotes { get; } = [];

    /// <summary>变化提示器（<see cref="RunAsync"/> 之后才有值）。</summary>
    public ChangeMonitor? Monitor => _monitor;

    /// <summary>
    /// 跑起来，直到被取消 / 跑满 <c>maxRounds</c>。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>
    /// 循环报告；<b>启动恢复未收敛时返回 <c>null</c></b>
    /// （此时 <see cref="Startup"/> 非空且 <c>CanStartMonitoring == false</c>）。
    /// </returns>
    public async Task<MonitorLoopReport?> RunAsync(CancellationToken ct)
    {
        // 1. 启动序列（恢复 → 清理）。**恢复没收敛就不许开监视** —— 硬约束。
        var startup = await new StartupSequence(cleanupMarkerPath: _workspace.Layout.TempCleanupMarkerPath)
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, ct)
            .ConfigureAwait(false);

        Startup = startup;

        if (!startup.CanStartMonitoring)
        {
            return null;
        }

        // 2. 事件源：本地卷用 FSW；远端（SMB）侧按能力探测装 Change Notification。
        //    **没有事件源也要能跑** —— 那一侧靠周期对账覆盖。
        var sources = new List<IChangeSource>();

        AddSource(_task.EndpointA, "a", sources, SourceRows, SourceNotes);
        AddSource(_task.EndpointB, "b", sources, SourceRows, SourceNotes);

        // 3. 监控编排层：提示 → 置脏。
        var monitor = new ChangeMonitor(sources, _workspace.Layout.MonitorStatePath);

        _monitor = monitor;

        await monitor.StartAsync(startup, ct).ConfigureAwait(false);

        _monitorTask = monitor.RunAsync(ct);

        // 4. 调度循环：什么时候跑一轮、端点掉了怎么办。
        var loop = new MonitorLoop(new MonitorLoopOptions
        {
            Interval = _interval,
            PollInterval = _pollInterval,
            MaxRounds = _maxRounds,
        });

        loop.HasChangeAsync = async token =>
        {
            var dirty = await DirtyFlag
                .ReadAsync(_workspace.Layout.MonitorStatePath, token)
                .ConfigureAwait(false);

            return dirty is { Dirty: true };
        };

        loop.RoundRunner = async (request, token) =>
        {
            // ★ 任务级串行：抢不到就整轮跳过（不排队、不阻塞）。
            //
            // 这一个判断就是待办 #39 的解法：手动「立即同步」在跑时，
            // 自动轮次绝不能拿着过期计划上 —— 那会报一堆假失败
            // （实测：100 个文件并发两个 sync --run，第二个 100 项全失败，
            //  而磁盘结果完全正确）。
            IDisposable? serial = null;

            if (_gate is not null)
            {
                serial = _gate.TryAcquire(_task.TaskId);

                if (serial is null)
                {
                    return new MonitorRoundResult(
                        MonitorRoundOutcome.HeldElsewhere,
                        "这个任务正在其它同步轮次中，本轮跳过（下一轮会补上）。");
                }
            }

            try
            {
                // 启动轮与「上一轮失败过」的轮次都要先做恢复：
                // 上一轮可能留下了半个操作（提交中途失败）。
                var runStartup = request.Trigger == MonitorTrigger.Startup || request.RequiresRecovery;

                return await RunRoundAsync(runStartup, token).ConfigureAwait(false);
            }
            finally
            {
                serial?.Dispose();
            }
        };

        loop.RoundCompleted = evt =>
        {
            // 先通知外部（管理器的连续失败计数 / 停止判定），再打日志。
            // 顺序有讲究：管理器可能这一轮就要取消循环。
            _roundCompleted?.Invoke(evt);

            var reason = TriggerText(evt.Request.Trigger);

            if (evt.Result.Outcome == MonitorRoundOutcome.Success)
            {
                _log?.Invoke(
                    $"第 {evt.RoundNumber} 轮：{evt.Result.ItemCount} 项计划（{reason}"
                    + (evt.Result.ReconcileForced ? "，本轮因监控标记强制全量" : string.Empty)
                    + "）。");

                return;
            }

            if (evt.Result.Outcome == MonitorRoundOutcome.HeldElsewhere)
            {
                // 不是失败：要么另一个客户端持有任务租约，要么本进程正在手动同步。
                _log?.Invoke(
                    $"第 {evt.RoundNumber} 轮跳过（{reason}）：本轮未读写。（{evt.Result.Error}）");

                return;
            }

            _log?.Invoke($"⚠ 第 {evt.RoundNumber} 轮失败（{reason}）：{evt.Result.Error}");
        };

        loop.EnteredWait = delay =>
            _log?.Invoke(
                $"⚠ 端点不可达：进入等待，{delay.TotalSeconds:0.#} 秒后再试。"
                + "此期间本地变化仍会记录，端点恢复后自动做一次全量对账。");

        loop.Recovered = () => _log?.Invoke("✓ 端点已恢复，继续同步。");

        return await loop.RunAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 停掉事件源（幂等）。
    ///
    /// <b>不把 <see cref="Monitor"/> 置空</b>：调用方要读 <c>Monitor.Report</c>
    /// （事件提示条数），那是在停掉之后才拿得全的。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_monitor is not null)
        {
            try
            {
                await _monitor.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 停的时候被取消：正常。
            }

            await _monitor.DisposeAsync().ConfigureAwait(false);
        }

        if (_monitorTask is not null)
        {
            try
            {
                await _monitorTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常结束。
            }

            _monitorTask = null;
        }
    }

    private async Task<MonitorRoundResult> RunRoundAsync(bool runStartupSequence, CancellationToken ct)
    {
        var options = _workspace.BuildEngineOptions(
            previewOnly: false,
            runStartupSequence: runStartupSequence,
            audit: _audit,
            lease: _lease);

        try
        {
            var result = await new SyncEngine(options)
                .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, ct)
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

            // 侧别来自引擎（EndpointException.Side）：界面要靠它说清是哪一边掉的。
            // 拿不到就是 null —— 调用方必须显示成「端点」，不许猜。
            return new MonitorRoundResult(outcome, ex.Message, ex.Kind, Side: ex.Side);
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

    /// <summary>把触发原因翻成中文（日志用）。</summary>
    private static string TriggerText(MonitorTrigger trigger) => trigger switch
    {
        MonitorTrigger.Startup => "启动对齐",
        MonitorTrigger.Change => "变化触发",
        MonitorTrigger.Periodic => "周期触发",
        _ => trigger.ToString(),
    };

    /// <summary>
    /// 给一侧装事件源。
    ///
    /// 本地卷装 FSW；远端（SMB）装 SMB Change Notification，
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
}
