using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Availability;

namespace FileSync.Engine.Monitoring;

/// <summary>一轮监控被触发的原因。</summary>
public enum MonitorTrigger
{
    /// <summary>启动对齐轮：监控启动时先跑一轮（给监控一个明确的起点）。</summary>
    Startup = 0,

    /// <summary>有变化：置脏标记为脏（变化提示或溢出标记）。</summary>
    Change = 1,

    /// <summary>周期到了：最终一致性的兜底（哪怕一个事件都没收到）。</summary>
    Periodic = 2,
}

/// <summary>一轮的结局。</summary>
public enum MonitorRoundOutcome
{
    /// <summary>成功。</summary>
    Success = 0,

    /// <summary>端点不可达（NAS 掉线）：进入等待，按退避重试。</summary>
    EndpointUnavailable = 1,

    /// <summary>其它失败（权限、空间、计划过期……）：算失败轮，但不当作「NAS 掉线」。</summary>
    Failed = 2,

    /// <summary>
    /// 需要人工处理才能继续（远端看起来被清空、恢复未收敛）。
    ///
    /// 这类情况**不是**「再试一次就会好」：它要的是人拍板（确认远端确实被清空、
    /// 处理残留操作）。监控必须把它单独报出来，而不是混进「失败轮」里。
    /// </summary>
    RequiresManualIntervention = 3,

    /// <summary>
    /// 另一个客户端持有任务租约（T2.4）：本轮未获得租约，**整轮不启动**（不读写任何文件）。
    ///
    /// 不算「失败轮」也不是「端点不可达」：多客户端共存时这是正常现象，
    /// 下一轮（或对方释放/租约过期后）再试。
    /// </summary>
    HeldElsewhere = 4,
}

/// <summary>一轮同步的结果（由调用方填充，循环只关心结局与错误）。</summary>
/// <param name="Outcome">结局。</param>
/// <param name="Error">错误信息（失败时给用户看）。</param>
/// <param name="ErrorKind">错误类别（不可达时用于退避与诊断）。</param>
/// <param name="ItemCount">计划项数（展示用）。</param>
/// <param name="ReconcileForced">本轮是否因监控标记而强制全量（展示用）。</param>
/// <param name="Side">
/// 出问题的是哪一侧（<c>"a"</c> / <c>"b"</c>）；归不到具体侧时为 <c>null</c>。
///
/// ★ 这个字段存在的唯一理由是**让界面能说清是哪一边掉了**：
/// 「B 侧 NAS 断网」和「A 侧本地盘掉了」对用户是完全不同的事，
/// 而在此之前这条链路上没有任何地方记得住侧别（引擎内部有，出了引擎就丢）。
/// <c>null</c> 只能显示成「端点」，不得猜一个侧。
/// </param>
public sealed record MonitorRoundResult(
    MonitorRoundOutcome Outcome,
    string? Error = null,
    EndpointErrorKind? ErrorKind = null,
    int ItemCount = 0,
    bool ReconcileForced = false,
    string? Side = null);

/// <summary>一轮监控的请求（告诉执行方「为什么跑」和「要不要先恢复」）。</summary>
/// <param name="Trigger">触发原因。</param>
/// <param name="RequiresRecovery">是否必须先做恢复（上一轮可能留下了半个操作）。</param>
public sealed record MonitorRoundRequest(MonitorTrigger Trigger, bool RequiresRecovery);

/// <summary>一轮完成后的通知（Host 用它打印人话）。</summary>
/// <param name="RoundNumber">第几轮（从 1 开始）。</param>
/// <param name="Request">请求。</param>
/// <param name="Result">结果。</param>
/// <param name="WaitSeconds">因不可达而进入等待时，本次等待的秒数。</param>
public sealed record MonitorRoundEvent(
    int RoundNumber,
    MonitorRoundRequest Request,
    MonitorRoundResult Result,
    TimeSpan WaitSeconds);

/// <summary>监控循环的配置。</summary>
public sealed record MonitorLoopOptions
{
    /// <summary>周期轮次间隔；<see cref="TimeSpan.Zero"/> = 关闭周期轮次（只在有变化时跑）。</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>轮询间隔：检查置脏标记与等待到期的节奏。</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>最多跑多少轮（null = 不限，直到被取消）。</summary>
    public int? MaxRounds { get; init; }

    /// <summary>端点不可达时的跨轮退避配置。</summary>
    public EndpointWaitOptions WaitOptions { get; init; } = EndpointWaitOptions.Default;

    /// <summary>其它失败（权限、空间……）第一次的退避时长。</summary>
    public TimeSpan FailureInitialDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>其它失败退避的封顶时长。</summary>
    public TimeSpan FailureMaxDelay { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>监控循环跑完之后的总结。</summary>
public sealed record MonitorLoopReport
{
    /// <summary>总轮数。</summary>
    public int Rounds { get; init; }

    /// <summary>变化触发的轮数。</summary>
    public int ChangeRounds { get; init; }

    /// <summary>周期触发的轮数。</summary>
    public int PeriodicRounds { get; init; }

    /// <summary>失败轮数（不含「端点不可达」——那是另一类，见 <see cref="UnavailableWaits"/>）。</summary>
    public int FailedRounds { get; init; }

    /// <summary>端点不可达导致的等待次数。</summary>
    public int UnavailableWaits { get; init; }

    /// <summary>需要人工处理的轮数（远端看起来被清空 / 恢复未收敛）。</summary>
    public int ManualRounds { get; init; }

    /// <summary>
    /// 因**另一个客户端持有任务租约**而跳过的轮数（T2.4 Host 侧开关）。
    ///
    /// 那几轮**一个字节都没读写**（引擎在抢不到租约时整轮不启动）。
    /// 这不算「失败轮」也不是「端点不可达」：多客户端共存时这是正常现象。
    /// </summary>
    public int LeaseHeldRounds { get; init; }

    /// <summary>结束时端点是否可用（false = 一直在等，从没连上过）。</summary>
    public bool EndpointAvailable { get; init; } = true;

    /// <summary>是否曾经不可达。</summary>
    public bool EverUnavailable { get; init; }

    /// <summary>是否在不可达之后恢复过。</summary>
    public bool RecoveredAfterOutage { get; init; }

    /// <summary>第一次不可达的时刻。</summary>
    public DateTimeOffset? WaitingSinceUtc { get; init; }

    /// <summary>最后一次失败或不可达的错误信息。</summary>
    public string? LastError { get; init; }
}

/// <summary>
/// 持续监控的调度循环（T3.4 的调度面）。
///
/// 它只管**什么时候跑一轮**，不管跑什么：
/// <list type="bullet">
/// <item><b>触发</b>：置脏标记为脏 → 变化触发；否则周期到了 → 周期触发。</item>
/// <item><b>不可达时的跨轮退避</b>：NAS 掉线后不是「立刻下一轮」，
/// 而是进入等待态（<see cref="EndpointWaitPolicy"/>），等到期才再试 ——
/// 引擎内部的退避是**轮内**的，轮与轮之间原本没有任何节流，
/// 于是 NAS 断一天就会被打一天。</item>
/// <item><b>恢复要真的做成 IO</b>：一轮成功后等待态才结束。</item>
/// </list>
///
/// 循环是**纯调度**：轮次做什么由调用方给（<see cref="RoundRunner"/>），
/// 所以它可以在没有 NAS 的机器上被完整测试（假执行器 + 注入时钟）。
/// </summary>
public sealed class MonitorLoop
{
    private readonly Func<DateTimeOffset> _clock;

    private readonly EndpointWaitPolicy _waitPolicy;

    private int _failureStreak;

    public MonitorLoop(
        MonitorLoopOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        Func<double>? jitter = null)
    {
        Options = options ?? new MonitorLoopOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _waitPolicy = new EndpointWaitPolicy(Options.WaitOptions, _clock, jitter);
    }

    /// <summary>生效的配置。</summary>
    public MonitorLoopOptions Options { get; }

    /// <summary>是否有变化（通常读置脏标记）。返回 false 时只看周期。</summary>
    public Func<CancellationToken, Task<bool>> HasChangeAsync { get; set; } =
        _ => Task.FromResult(false);

    /// <summary>跑一轮。</summary>
    public Func<MonitorRoundRequest, CancellationToken, Task<MonitorRoundResult>> RoundRunner { get; set; } =
        (_, _) => Task.FromResult(new MonitorRoundResult(MonitorRoundOutcome.Success));

    /// <summary>每轮结束后的通知。</summary>
    public Action<MonitorRoundEvent>? RoundCompleted { get; set; }

    /// <summary>进入等待态时的通知（只通知一次，不刷屏）。</summary>
    public Action<TimeSpan>? EnteredWait { get; set; }

    /// <summary>从等待态恢复时的通知。</summary>
    public Action? Recovered { get; set; }

    /// <summary>跑监控循环。</summary>
    public async Task<MonitorLoopReport> RunAsync(CancellationToken ct)
    {
        var rounds = 0;
        var changeRounds = 0;
        var periodicRounds = 0;
        var failedRounds = 0;
        var unavailableWaits = 0;
        var manualRounds = 0;
        var leaseHeldRounds = 0;
        var needsRecovery = false;
        var announcedWait = false;
        string? lastError = null;
        var recoveredAfterOutage = false;

        var nextPeriodicAt = Options.Interval <= TimeSpan.Zero
            ? DateTimeOffset.MaxValue
            : _clock() + Options.Interval;

        // 最早允许再跑一轮的时刻（不可达/失败后的节流）。
        var nextRoundAllowedAt = DateTimeOffset.MinValue;

        // 启动对齐轮：先跑一轮，给监控一个明确的起点。
        var startupRequest = new MonitorRoundRequest(MonitorTrigger.Startup, RequiresRecovery: false);
        var startupResult = await RoundRunner(startupRequest, ct).ConfigureAwait(false);
        var startupWait = TimeSpan.Zero;

        rounds++;

        if (startupResult.Outcome == MonitorRoundOutcome.Success)
        {
            _failureStreak = 0;
        }
        else if (startupResult.Outcome == MonitorRoundOutcome.EndpointUnavailable)
        {
            unavailableWaits++;
            needsRecovery = true;
            lastError = startupResult.Error;

            startupWait = _waitPolicy.OnAvailabilityLoss(
                startupResult.ErrorKind ?? EndpointErrorKind.EndpointUnavailable);

            nextRoundAllowedAt = _clock() + startupWait;
            announcedWait = true;
            EnteredWait?.Invoke(startupWait);
        }
        else if (startupResult.Outcome == MonitorRoundOutcome.HeldElsewhere)
        {
            // 另一个客户端拿着租约：本轮本来也没读写，不算失败，等下一轮再看。
            leaseHeldRounds++;
            lastError = startupResult.Error;
            nextRoundAllowedAt = _clock() + FailureDelay(1);
        }
        else if (startupResult.Outcome == MonitorRoundOutcome.RequiresManualIntervention)
        {
            manualRounds++;
            needsRecovery = true;
            lastError = startupResult.Error;
            _failureStreak++;
            nextRoundAllowedAt = _clock() + FailureDelay(_failureStreak);
        }
        else
        {
            failedRounds++;
            needsRecovery = true;
            lastError = startupResult.Error;
            _failureStreak++;
            nextRoundAllowedAt = _clock() + FailureDelay(_failureStreak);
        }

        RoundCompleted?.Invoke(new MonitorRoundEvent(1, startupRequest, startupResult, startupWait));

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (Options.MaxRounds is { } limit && rounds >= limit)
                {
                    break;
                }

                var now = _clock();

                // 节流：不可达/失败之后的等待没到期就不跑这一轮。
                // 这是「NAS 断了以后不被一直打」的关键。
                if (now < nextRoundAllowedAt)
                {
                    await SleepAsync(nextRoundAllowedAt - now, ct).ConfigureAwait(false);
                    continue;
                }

                var hasChange = await HasChangeAsync(ct).ConfigureAwait(false);

                MonitorTrigger? trigger = null;

                if (hasChange)
                {
                    trigger = MonitorTrigger.Change;
                }
                else if (now >= nextPeriodicAt)
                {
                    trigger = MonitorTrigger.Periodic;
                }

                if (trigger is null)
                {
                    await Task.Delay(Options.PollInterval, ct).ConfigureAwait(false);
                    continue;
                }

                var request = new MonitorRoundRequest(trigger.Value, needsRecovery);
                var result = await RoundRunner(request, ct).ConfigureAwait(false);
                var wait = TimeSpan.Zero;

                rounds++;
                needsRecovery = false;

                switch (result.Outcome)
                {
                    case MonitorRoundOutcome.Success:
                        _failureStreak = 0;
                        nextRoundAllowedAt = DateTimeOffset.MinValue;

                        if (trigger == MonitorTrigger.Change)
                        {
                            changeRounds++;
                        }
                        else if (trigger == MonitorTrigger.Periodic)
                        {
                            periodicRounds++;
                        }

                        if (_waitPolicy.IsWaiting)
                        {
                            // 一轮真的做成了 IO → 等待结束。
                            _waitPolicy.OnSuccess();
                            recoveredAfterOutage = true;
                            announcedWait = false;
                            Recovered?.Invoke();
                        }

                        break;

                    case MonitorRoundOutcome.EndpointUnavailable:
                        unavailableWaits++;
                        needsRecovery = true;
                        lastError = result.Error;

                        wait = _waitPolicy.OnAvailabilityLoss(
                            result.ErrorKind ?? EndpointErrorKind.EndpointUnavailable);

                        nextRoundAllowedAt = _clock() + wait;

                        if (!announcedWait)
                        {
                            announcedWait = true;
                            EnteredWait?.Invoke(wait);
                        }

                        break;

                    case MonitorRoundOutcome.HeldElsewhere:
                        // 另一个客户端持有租约：本轮没读写，不算失败也不算掉线；
                        // 节流一下（短退避）避免每秒都去抢一次，下一轮再看。
                        leaseHeldRounds++;
                        lastError = result.Error;
                        nextRoundAllowedAt = _clock() + FailureDelay(1);
                        break;

                    case MonitorRoundOutcome.RequiresManualIntervention:
                        // 需要人拍板的事：单独计数（不混进失败轮），但**不结束监控** ——
                        // 本地侧仍在变化，仍然需要有人看着。监控结束时由 Host 报成退出码 5。
                        manualRounds++;
                        needsRecovery = true;
                        lastError = result.Error;
                        _failureStreak++;
                        nextRoundAllowedAt = _clock() + FailureDelay(_failureStreak);
                        break;

                    default:
                        failedRounds++;
                        needsRecovery = true;
                        lastError = result.Error;
                        _failureStreak++;
                        nextRoundAllowedAt = _clock() + FailureDelay(_failureStreak);
                        break;
                }

                RoundCompleted?.Invoke(new MonitorRoundEvent(rounds, request, result, wait));

                if (trigger == MonitorTrigger.Periodic)
                {
                    nextPeriodicAt = _clock() + Options.Interval;
                }

                await Task.Delay(Options.PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 被取消：正常收尾。
        }

        return new MonitorLoopReport
        {
            Rounds = rounds,
            ChangeRounds = changeRounds,
            PeriodicRounds = periodicRounds,
            FailedRounds = failedRounds,
            UnavailableWaits = unavailableWaits,
            ManualRounds = manualRounds,
            LeaseHeldRounds = leaseHeldRounds,
            EndpointAvailable = !_waitPolicy.IsWaiting,
            EverUnavailable = _waitPolicy.EverUnavailable,
            RecoveredAfterOutage = recoveredAfterOutage,
            WaitingSinceUtc = _waitPolicy.WaitingSince,
            LastError = lastError,
        };
    }

    /// <summary>
    /// 等待到指定时刻（不超过一个轮询间隔，避免睡过头）。
    /// </summary>
    private async Task SleepAsync(TimeSpan remaining, CancellationToken ct)
    {
        var slice = remaining > Options.PollInterval ? Options.PollInterval : remaining;

        if (slice > TimeSpan.Zero)
        {
            await Task.Delay(slice, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 其它失败（不是「NAS 掉线」）的节流时长。
    ///
    /// 也要退避：权限被拒、空间不足这类错误**不会自己好**，
    /// 每秒重试一次只会刷屏并耗电。但它不算「端点不可达」——
    /// 那是给人的问题，不该被报成「NAS 掉线」。
    /// </summary>
    private TimeSpan FailureDelay(int streak)
    {
        var exponent = Math.Min(Math.Max(streak - 1, 0), 30);
        var millis = Math.Min(
            Options.FailureInitialDelay.TotalMilliseconds * Math.Pow(2, exponent),
            Options.FailureMaxDelay.TotalMilliseconds);

        return TimeSpan.FromMilliseconds(millis);
    }
}
