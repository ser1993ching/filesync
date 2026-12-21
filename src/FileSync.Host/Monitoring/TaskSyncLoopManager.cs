using System.Collections.Concurrent;
using FileSync.Engine.Audit;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Host.Commands;
using FileSync.Host.Ipc;

namespace FileSync.Host.Monitoring;

/// <summary>一条自动同步循环的运行状态（给 <c>status</c> / UI 看）。</summary>
/// <param name="TaskId">任务 id。</param>
/// <param name="State">状态：running / stopped / over-limit。</param>
/// <param name="Reason">停止原因（没停时为 null）。</param>
/// <param name="ConsecutiveFailures">连续非端点类失败次数。</param>
/// <param name="WaitingSinceUtc">
/// 端点不可达的开始时间（null = 端点正常）。
///
/// ★ 这一项是「等待端点恢复（已等多久）」的数据源：
/// 退避后的模式很安静，安静到用户可能忘了这个任务已经几小时没同步。
/// 没有它就只能说「在跑」——而「在跑」在端点掉了的时候是误导。
/// </param>
/// <param name="WaitingSide">
/// 正在等的**是哪一侧**（<c>"a"</c> / <c>"b"</c>）；不知道时为 null。
///
/// 用户问的是「我的 NAS 断了还是本地盘掉了」——只说「等待端点恢复」等于没说。
/// </param>
/// <param name="WaitingError">
/// 等待期间的错误原文（含 Win32 码）。界面上要能回答「为什么连不上」。
/// </param>
public sealed record AutoSyncLoopStatus(
    string TaskId,
    string State,
    string? Reason,
    int ConsecutiveFailures,
    DateTimeOffset? WaitingSinceUtc = null,
    string? WaitingSide = null,
    string? WaitingError = null);

/// <summary>
/// 常驻形态的**多任务**自动同步循环管理器（#40 方案 A 第 4 步）。
///
/// 为每个启用了自动同步（<c>AutoSyncEffective</c>）的任务各跑一条
/// <see cref="TaskSyncLoop"/>。把 N 条循环放在**一个进程**里，是方案 A 的全部目的：
/// 以前 5 个任务要 1 个 <c>ipc serve</c> + 5 个 <c>monitor</c> = 11 个进程 / 约 290 MB，
/// 合并后是 1 个进程。
///
/// ### 三条硬要求
///
/// <list type="number">
/// <item>
/// <b>异常隔离</b>：一条任务的循环抛异常**不得拖垮整个 Host**。
/// 每条循环自己 <c>try/catch</c>，只记状态与日志，其它任务照常跑。
/// </item>
/// <item>
/// <b>不得静默截断</b>：超过 <see cref="MaxAutoSyncLoops"/> 的任务不启循环，
/// 但必须在状态里显式报「因上限未启用」—— 用户以为全在自动同步、实际一半没跑，
/// 比报错更坑。
/// </item>
/// <item>
/// <b>端点不可达不算失败</b>：它是「等一等就会好」，走循环自带的指数退避；
/// 连续失败计数只在非端点类失败时累加，到 <see cref="MaxConsecutiveFailures"/>
/// 才停该任务，并把原因写进状态。
/// </item>
/// </list>
///
/// ### 与 <see cref="TaskSerialGate"/> 的关系
///
/// 管理器**不自己造门闩**，必须与 <see cref="SyncRunManager"/> 用同一个实例 ——
/// 共享了才能保证「手动立即同步」与「自动轮次」不会同时跑同一任务（待办 #39）。
/// </summary>
public sealed class TaskSyncLoopManager : IAsyncDisposable
{
    /// <summary>同时最多跑多少条自动同步循环（超出的任务显式报「因上限未启用」）。</summary>
    public const int MaxAutoSyncLoops = 32;

    /// <summary>连续多少次非端点类失败后停掉该任务的循环。</summary>
    public const int MaxConsecutiveFailures = 5;

    /// <summary>端点暂时不可达时，重建端点失败的重试退避（初值）。</summary>
    private static readonly TimeSpan RetryInitialDelay = TimeSpan.FromSeconds(5);

    /// <summary>重试退避的上限。</summary>
    private static readonly TimeSpan RetryMaxDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 端点不可达持续多久才提醒一次。
    ///
    /// 退避后的模式很安静 —— 安静到用户可能忘了这个任务已经几小时没同步。
    /// 30 分钟是个折衷：短于它多半是 NAS 重启（等一等就好），长于它用户就该知道了。
    /// </summary>
    public static readonly TimeSpan LongOutageNoticeDelay = TimeSpan.FromMinutes(30);

    /// <summary>检查「长期不可达」的时间粒度。</summary>
    private static readonly TimeSpan OutageCheckInterval = TimeSpan.FromMinutes(1);

    private readonly string _dataRoot;
    private readonly TaskStore _store;
    private readonly TaskSerialGate _gate;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _applyGates =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, LoopHandle> _loops = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _overLimit = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private bool _disposed;
    private Task? _outageWatcher;
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>构造管理器。</summary>
    /// <param name="dataRoot">全局数据根目录。</param>
    /// <param name="gate">任务级串行门闩（**与 SyncRunManager 共用同一个实例**）。</param>
    /// <param name="log">日志回调（null = 不打日志）。</param>
    public TaskSyncLoopManager(string dataRoot, TaskSerialGate gate, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        ArgumentNullException.ThrowIfNull(gate);

        _dataRoot = Path.GetFullPath(dataRoot);
        _store = new TaskStore(_dataRoot);
        _gate = gate;
        _log = log;
    }

    /// <summary>
    /// 为所有启用了自动同步的任务起循环。
    ///
    /// **不等**循环跑起来（端点能力探测可能很慢，不能让 <c>ipc serve</c> 的启动
    /// 被一个掉线的 NAS 拖住）；每个循环在后台线程上自己装配端点。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>实际起了多少条、有多少条因超上限没启。</returns>
    public (int Started, int OverLimit) StartAll(CancellationToken ct)
    {
        if (_disposed)
        {
            return (0, 0);
        }

        EnsureOutageWatcher(ct);
        IReadOnlyList<TaskDefinition> tasks;

        try
        {
            tasks = _store.Load();
        }
        catch (Exception ex) when (ex is TaskStoreException or IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"⚠ 读任务清单失败，自动同步未启动：{ex.Message}");
            return (0, 0);
        }

        var started = 0;
        var overLimit = 0;

        lock (_lock)
        {
            foreach (var definition in tasks)
            {
                if (!definition.AutoSyncEffective)
                {
                    continue;
                }

                if (_loops.Count >= MaxAutoSyncLoops)
                {
                    _overLimit[definition.TaskId] = $"自动同步循环已达上限（{MaxAutoSyncLoops} 条），本任务未启用。";
                    overLimit++;
                    continue;
                }

                StartLocked(definition.TaskId, ct);
                started++;
            }
        }

        return (started, overLimit);
    }

    /// <summary>
    /// 配置已保存：异步生效（不阻塞调用方）。
    ///
    /// 给 IPC 的 <c>SaveTaskConfig</c> 用 —— 那个处理器是同步的，而
    /// <see cref="ApplyAsync"/> 要等旧循环停干凈（可能等到当前轮跑完），
    /// 不能把应答阻塞在那里。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    public void RequestApply(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        if (_disposed)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ApplyAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 生效失败不能把进程弄死：只记日志（任务本来也跑不起来，下一轮 status 能看到）。
                _log?.Invoke($"⚠ 自动同步配置生效失败（{taskId}）：{Describe(ex)}");
            }
        });
    }

    /// <summary>
    /// 实时生效：某个任务的配置变了之后调用（#40 产品决策第 3 条）。
    ///
    /// 规则很简单——**先停旧的，再按新配置决定要不要起**：
    /// 只改了个名字也重启一条循环，代价可忽略；换来的是「不用判断哪些字段会影响循环」
    /// （漏判断一个字段就会让配置改了不生效，那才是真坑）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task ApplyAsync(string taskId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        if (_disposed)
        {
            return;
        }

        // 同一个任务的 Apply 必须串行：连点两次保存不得把循环起成两条。
        var applyGate = _applyGates.GetOrAdd(taskId, static _ => new SemaphoreSlim(1, 1));

        await applyGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            await ApplyCoreAsync(taskId, ct).ConfigureAwait(false);
        }
        finally
        {
            applyGate.Release();
        }
    }

    private async Task ApplyCoreAsync(string taskId, CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }

        await StopLoopAsync(taskId).ConfigureAwait(false);

        TaskDefinition? definition;

        try
        {
            definition = _store.Find(taskId);
        }
        catch (Exception ex) when (ex is TaskStoreException or IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"⚠ 读任务配置失败（{taskId}）：{ex.Message}");
            return;
        }

        if (definition is null || !definition.AutoSyncEffective)
        {
            _overLimit.TryRemove(taskId, out _);
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _overLimit.TryRemove(taskId, out _);

            if (_loops.Count >= MaxAutoSyncLoops && !_loops.ContainsKey(taskId))
            {
                _overLimit[taskId] = $"自动同步循环已达上限（{MaxAutoSyncLoops} 条），本任务未启用。";
                return;
            }

            StartLocked(taskId, ct);
        }
    }

    /// <summary>任务被删除：异步停掉它的循环（不阻塞调用方）。</summary>
    /// <param name="taskId">任务 id。</param>
    public void RequestStop(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        _overLimit.TryRemove(taskId, out _);

        if (_disposed)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await StopLoopAsync(taskId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"⚠ 停止自动同步循环失败（{taskId}）：{Describe(ex)}");
            }
        });
    }

    /// <summary>停掉某个任务的循环（任务被删除 / 自动同步被关时）。</summary>
    /// <param name="taskId">任务 id。</param>
    public async Task StopLoopAsync(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        LoopHandle? handle;

        lock (_lock)
        {
            if (!_loops.TryRemove(taskId, out handle))
            {
                return;
            }
        }

        handle.MarkStopped("已停止");

        await handle.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 状态快照（给 <c>status --json</c> / UI 看）。
    ///
    /// 只读，不改任何状态。
    /// </summary>
    /// <returns>每条循环一条状态。</returns>
    public IReadOnlyList<AutoSyncLoopStatus> Snapshot()
    {
        var list = new List<AutoSyncLoopStatus>();

        foreach (var pair in _loops)
        {
            var handle = pair.Value;

            list.Add(new AutoSyncLoopStatus(
                handle.TaskId,
                handle.State,
                handle.Reason,
                handle.ConsecutiveFailures,
                handle.WaitingSince,
                handle.WaitingSide,
                handle.WaitingError));
        }

        foreach (var pair in _overLimit)
        {
            list.Add(new AutoSyncLoopStatus(pair.Key, "over-limit", pair.Value, 0));
        }

        return list;
    }

    /// <summary>停掉所有循环并等待它们收尾。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // 停掉「长期不可达」监视器。
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放。
        }

        var watcher = _outageWatcher;
        _outageWatcher = null;

        if (watcher is not null)
        {
            try
            {
                await watcher.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常结束。
            }
        }

        List<LoopHandle> handles;

        lock (_lock)
        {
            handles = [.. _loops.Values];
            _loops.Clear();
            _overLimit.Clear();
        }

        foreach (var handle in handles)
        {
            handle.MarkStopped("Host 正在退出");
        }

        await Task.WhenAll(handles.Select(handle => handle.StopAsync())).ConfigureAwait(false);
    }

    // ------------------------------------------------------------ 内部

    private void StartLocked(string taskId, CancellationToken ct)
    {
        var handle = new LoopHandle(taskId);

        _loops[taskId] = handle;

        // Task.Run：**不阻塞调用方**。端点能力探测可能很慢（掉线的 NAS 会卡住），
        // 不能让 ipc serve 的启动被某一个任务拖住。
        handle.Start(handle => Task.Run(() => RunLoopAsync(handle, ct), CancellationToken.None));
    }

    /// <summary>
    /// 启动「长期不可达」监视器。
    ///
    /// 为什么需要单独一个定时器：端点不可达时 <see cref="MonitorLoop"/> 会退避，
    /// **那期间不再跑轮次**，所以 <c>RoundCompleted</c> 不会触发 ——
    /// 靠轮次回调是发现不了「已经等了很久」的。
    /// </summary>
    private void EnsureOutageWatcher(CancellationToken ct)
    {
        if (_outageWatcher is not null)
        {
            return;
        }

        // 自己的关闭令牌 + 调用方的令牌：任一取消都停。
        //
        // ★ 不用 `using` 包这个 linked CTS：它要被后台任务用整个生命周期，
        // 方法返回就释放的话，后台任务下一次读 `Token` 会抛 ObjectDisposedException。
        // 它由后台任务自己在结束时释放。
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = linked.Token;

        _outageWatcher = Task.Run(
            async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(OutageCheckInterval, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        NotifyLongOutages();
                    }
                }
                finally
                {
                    linked.Dispose();
                }
            },
            CancellationToken.None);
    }

    /// <summary>把「已经等了很久」的任务报出来（每个任务每次掉线只报一次）。</summary>
    private void NotifyLongOutages()
    {
        var now = DateTimeOffset.UtcNow;

        foreach (var pair in _loops)
        {
            var handle = pair.Value;

            if (!handle.TryGetWaitingSince(now, LongOutageNoticeDelay, out var waitingSince))
            {
                continue;
            }

            _log?.Invoke(
                $"[{handle.TaskId}] ⚠ 端点已不可达超过 {LongOutageNoticeDelay.TotalMinutes:0} 分钟"
                + $"（自 {waitingSince.ToLocalTime():yyyy-MM-dd HH:mm} 起）。"
                + "本任务在等端点恢复，**恢复后会自动做一次全量对账**。");
        }
    }

    /// <summary>一条循环的完整生命周期（含端点暂时不可达时的重建重试）。</summary>
    private async Task RunLoopAsync(LoopHandle handle, CancellationToken ct)
    {
        var delay = RetryInitialDelay;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var definition = TaskLoader.LoadOrThrow(_store, handle.TaskId);

                if (!definition.AutoSyncEffective)
                {
                    handle.MarkStopped("自动同步已关闭");
                    return;
                }

                var stateRoot = Path.Combine(_dataRoot, "tasks", definition.TaskId);
                var task = TaskLoader.BuildOrThrow(definition, stateRoot);

                var lease = LeaseOptions.Resolve(stateRoot, definition, task, out var leaseError);

                if (leaseError is not null)
                {
                    handle.MarkStopped(leaseError);
                    return;
                }

                using var workspace = TaskWorkspace.Create(stateRoot, task);

                await workspace.InitializeAsync(ct).ConfigureAwait(false);

                AuditOptions.Resolve(definition, null, null, out var audit, out _, out _);

                var interval = definition.AutoSyncIntervalTicks is { } ticks
                    ? TimeSpan.FromTicks(ticks)
                    : TimeSpan.FromMinutes(15);

                await using var loop = new TaskSyncLoop(
                    task,
                    workspace,
                    audit: audit,
                    lease: lease,
                    gate: _gate,
                    interval: interval,
                    log: message => _log?.Invoke($"[{handle.TaskId}] {message}"),
                    roundCompleted: evt => handle.OnRound(evt));

                var report = await loop.RunAsync(ct).ConfigureAwait(false);

                if (report is null)
                {
                    // 启动恢复未收敛 —— 需要人拍板，继续跑没有意义。
                    handle.MarkStopped("启动恢复未收敛（需要人工处理）。");
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsAvailabilityLoss(ex))
            {
                // 端点暂时不可达：**不算失败**，退避后重建端点再试。
                //
                // ★ 这里也要标「在等」：NAS 刚断时，端点连建立都失败，
                // 根本走不到「一轮跑完」那个分支。以前漏了这一句，
                // 界面会一直显示「正在运行」，而实际上一个文件都没动过。
                handle.MarkWaiting(
                    ex is FileSync.Abstractions.Endpoints.EndpointException endpoint ? endpoint.Side : null,
                    Describe(ex));

                _log?.Invoke($"[{handle.TaskId}] 端点暂时不可达，{delay.TotalSeconds:0.#} 秒后重试：{Describe(ex)}");

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RetryMaxDelay.Ticks));
            }
            catch (Exception ex)
            {
                // 其它异常（配置非法 / 端点能力不成立 / 未知）：停这条循环，
                // **不影响其它任务**（每条循环在自己的 Task 里）。
                handle.MarkStopped(Describe(ex));
                _log?.Invoke($"[{handle.TaskId}] 自动同步已停：{Describe(ex)}");

                return;
            }
        }
    }

    private static bool IsAvailabilityLoss(Exception ex) =>
        ex is FileSync.Abstractions.Endpoints.EndpointException { IsAvailabilityLoss: true };

    private static string Describe(Exception ex) =>
        ex is FileSync.Abstractions.Endpoints.EndpointException endpointException
            ? $"{endpointException.Message}（{endpointException.Kind}）"
            : ex.Message;

    /// <summary>一条循环的句柄（状态 + 取消源 + 运行中的任务）。</summary>
    private sealed class LoopHandle
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly object _gate = new();
        private Task? _runner;
        private int _consecutiveFailures;
        private string? _reason;
        private bool _stopped;
        private DateTimeOffset? _waitingSince;
        private string? _waitingSide;
        private string? _waitingError;
        private bool _waitingNotified;

        public LoopHandle(string taskId) => TaskId = taskId;

        public string TaskId { get; }

        public string State => _stopped ? "stopped" : "running";

        public string? Reason
        {
            get
            {
                lock (_gate)
                {
                    return _reason;
                }
            }
        }

        public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

        /// <summary>端点不可达的开始时间（null = 端点正常）。</summary>
        public DateTimeOffset? WaitingSince
        {
            get
            {
                lock (_gate)
                {
                    return _waitingSince;
                }
            }
        }

        /// <summary>
        /// 正在等的**是哪一侧**（<c>"a"</c> / <c>"b"</c>）；不知道时为 null。
        ///
        /// 界面靠它说清「B 侧 NAS 断了」还是「A 侧本地盘掉了」——
        /// 这两个对用户是完全不同的事，而在此之前链路上没有任何地方记得住。
        /// </summary>
        public string? WaitingSide
        {
            get
            {
                lock (_gate)
                {
                    return _waitingSide;
                }
            }
        }

        /// <summary>等待期间的错误原文（含 Win32 码）；端点正常时为 null。</summary>
        public string? WaitingError
        {
            get
            {
                lock (_gate)
                {
                    return _waitingError;
                }
            }
        }

        public void Start(Action<LoopHandle> start)
        {
            _runner = Task.Run(() => start(this), CancellationToken.None);
        }

        /// <summary>
        /// 端点不可达是否已经持续超过阈值，**且本次掉线还没提醒过**。
        ///
        /// 「每次掉线只提醒一次」很重要：否则每分钟一条日志变成新的刷屏。
        /// </summary>
        public bool TryGetWaitingSince(DateTimeOffset now, TimeSpan threshold, out DateTimeOffset waitingSince)
        {
            lock (_gate)
            {
                waitingSince = default;

                if (_waitingSince is not { } since || _waitingNotified)
                {
                    return false;
                }

                if (now - since < threshold)
                {
                    return false;
                }

                _waitingNotified = true;
                waitingSince = since;

                return true;
            }
        }

        /// <summary>
        /// 标记「正在等端点恢复」。
        ///
        /// ★ 两个入口都走这里，不许各写一份：
        /// <list type="bullet">
        /// <item>一轮跑完但端点不可达（<see cref="OnRound"/>）；</item>
        /// <item>**端点连建立都失败**（<see cref="RunLoopAsync"/> 的 catch）——
        /// 这是 NAS 刚断时最先走到的路径。</item>
        /// </list>
        /// 以前只做了第一个，于是「刚断网」那一小段界面会显示「正在运行」而实际一个文件都没动，
        /// 正好违反「绝不得把等待恢复伪装成一切正常」。
        /// </summary>
        /// <param name="side">哪一侧（null = 不知道）。</param>
        /// <param name="error">错误原文（含 Win32 码）。</param>
        public void MarkWaiting(string? side, string? error)
        {
            lock (_gate)
            {
                // 第一次的时间不刷新：用户要看的是「从什么时候开始等的」。
                _waitingSince ??= DateTimeOffset.UtcNow;

                // 侧别与错误每轮都更新：端点换了错误原因，界面该跟着变。
                _waitingSide = side ?? _waitingSide;
                _waitingError = error ?? _waitingError;
            }
        }

        /// <summary>每轮结束：数连续非端点类失败，到上限就取消自己这条循环。</summary>
        public void OnRound(MonitorRoundEvent evt)
        {
            switch (evt.Result.Outcome)
            {
                case MonitorRoundOutcome.EndpointUnavailable:
                    // 端点不可达：不是失败，但要记住「从什么时候开始等的」，
                    // 好在超过阈值时提醒一次、也让界面能显示「已等多久」。
                    MarkWaiting(evt.Result.Side, evt.Result.Error);

                    break;

                case MonitorRoundOutcome.Failed:
                case MonitorRoundOutcome.RequiresManualIntervention:
                    {
                        var streak = Interlocked.Increment(ref _consecutiveFailures);

                        if (streak >= MaxConsecutiveFailures)
                        {
                            MarkStopped($"连续 {streak} 次失败，自动同步已停：{evt.Result.Error}");

                            try
                            {
                                _cts.Cancel();
                            }
                            catch (ObjectDisposedException)
                            {
                                // 已经停掉了，忽略。
                            }
                        }

                        break;
                    }

                case MonitorRoundOutcome.HeldElsewhere:
                    // 别的客户端（或手动同步）占着：不是失败，**也不代表端点恢复了** ——
                    // 不能清掉等待标记，否则会反复重新计时。
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    break;

                default:
                    // 成功：**恢复**了。清掉等待标记，下次再掉线重新计。
                    Interlocked.Exchange(ref _consecutiveFailures, 0);

                    lock (_gate)
                    {
                        _waitingSince = null;
                        _waitingSide = null;
                        _waitingError = null;
                        _waitingNotified = false;
                    }

                    break;
            }
        }

        public void MarkStopped(string reason)
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                _stopped = true;
                _reason = reason;
            }
        }

        /// <summary>取消并等这条循环收尾。</summary>
        public async Task StopAsync()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已经释放。
            }

            var runner = _runner;

            if (runner is not null)
            {
                try
                {
                    await runner.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常结束。
                }
                catch (Exception)
                {
                    // 循环自己已经记了状态，这里不再抛。
                }
            }
        }
    }
}
