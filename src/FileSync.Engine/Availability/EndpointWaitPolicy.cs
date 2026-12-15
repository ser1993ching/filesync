using FileSync.Abstractions.Endpoints;

namespace FileSync.Engine.Availability;

/// <summary>
/// 端点不可达时的**跨轮**等待策略（NAS 断开韧性）。
///
/// 为什么要有这一层（引擎内部已经有退避了）：
/// <list type="number">
/// <item>引擎的退避是**轮内**的：一次运行里重试到预算用尽（默认 20 次 / 60 秒）才把错误抛出来。</item>
/// <item>但**轮与轮之间**没有退避：监控每轮都是一次全新的运行，预算每次都从头开始 ——
/// 于是 NAS 断了以后，监控会以「引擎的最大节奏」一直往死机器上打（每轮约 60 秒一轮，永不停止）。
/// NAS 断一天 = 一天几千次无效 IO，而且每次都写 journal（补偿标记）。</item>
/// </list>
///
/// 所以这里管的是**轮与轮之间**的节奏：不可达时先等一会儿再试，而不是立刻开始下一轮。
///
/// 三条纪律：
/// <list type="bullet">
/// <item><b>没有次数/耗时预算</b>：NAS 可能断几天几夜。
/// 等待策略一旦「用完预算就永远不再试」，监控就变成了「NAS 恢复后也不管了」——
/// 那是比断线本身更糟的故障。<b>封顶的是等待时长（默认 1 分钟），不是尝试次数。</b></item>
/// <item><b>只处理可用性丢失</b>（<see cref="EndpointErrorKind.EndpointUnavailable"/> / <see cref="EndpointErrorKind.Timeout"/>）：
/// 权限拒绝、磁盘满这类错误重试没有意义 —— 那是人要处理的事，不该被退避掩盖。</item>
/// <item><b>恢复只能由「真的做成了 IO」确认</b>：<see cref="OnSuccess"/> 只能由一轮成功的同步调用，
/// 「连上了」「路径能打开」都不算数（与 <see cref="EndpointAvailabilityTracker"/> 同一把尺子）。</item>
/// </list>
/// </summary>
public sealed record EndpointWaitOptions
{
    /// <summary>默认配置。</summary>
    public static EndpointWaitOptions Default { get; } = new();

    /// <summary>第一次不可达后等多久再试。</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>每次等待的放大倍数（指数退避）。</summary>
    public double Multiplier { get; init; } = 2.0;

    /// <summary>单次等待上限（NAS 长时间断开时，每分钟试一次足够）。</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>抖动比例（0.25 = ±25%）：避免多个客户端同时醒来一起打刚启动的 NAS。</summary>
    public double JitterFraction { get; init; } = 0.25;

    /// <summary>校验配置自洽。</summary>
    public void Validate()
    {
        if (InitialDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(InitialDelay), InitialDelay, "初始等待必须为正。");
        }

        if (Multiplier < 1.0 || double.IsNaN(Multiplier) || double.IsInfinity(Multiplier))
        {
            throw new ArgumentOutOfRangeException(nameof(Multiplier), Multiplier, "放大倍数必须 ≥ 1。");
        }

        if (MaxDelay < InitialDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDelay), MaxDelay, "单次上限不得小于初始等待。");
        }

        if (JitterFraction is < 0 or >= 1 || double.IsNaN(JitterFraction))
        {
            throw new ArgumentOutOfRangeException(nameof(JitterFraction), JitterFraction, "抖动比例必须在 [0,1) 内。");
        }
    }
}

/// <summary>
/// 跨轮等待状态机（纯逻辑：时钟与抖动都从外部注入，因此可以在测试里逐毫秒断言）。
///
/// 典型用法：
/// <code>
/// if (policy.IsWaiting &amp;&amp; !policy.ShouldAttempt(now)) { /* 继续等，不跑这一轮 */ }
/// …
/// var delay = policy.OnAvailabilityLoss(kind);   // 记录一次不可达，返回本次等待时长
/// …
/// policy.OnSuccess();                           // 一轮真的做成了 IO → 等待结束
/// </code>
/// </summary>
public sealed class EndpointWaitPolicy
{
    private readonly Func<DateTimeOffset> _clock;

    private readonly Func<double> _jitter;

    public EndpointWaitPolicy(
        EndpointWaitOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        Func<double>? jitter = null)
    {
        Options = options ?? EndpointWaitOptions.Default;
        Options.Validate();

        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _jitter = jitter ?? (() => Random.Shared.NextDouble());
    }

    /// <summary>生效的配置。</summary>
    public EndpointWaitOptions Options { get; }

    /// <summary>当前是否处于「等待端点恢复」状态。</summary>
    public bool IsWaiting { get; private set; }

    /// <summary>连续不可达的次数（成功一次即清零）。</summary>
    public int ConsecutiveLosses { get; private set; }

    /// <summary>第一次不可达的时刻（用于告诉用户「从什么时候开始等的」）。</summary>
    public DateTimeOffset? WaitingSince { get; private set; }

    /// <summary>下一次允许尝试的时刻。</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>最近一次不可达的错误类别。</summary>
    public EndpointErrorKind? LastFailure { get; private set; }

    /// <summary>是否曾经不可达（用于区分「一直没连上过」与「连上过又断了」）。</summary>
    public bool EverUnavailable { get; private set; }

    /// <summary>
    /// 记录一次可用性丢失，进入等待态。
    /// </summary>
    /// <param name="kind">错误类别；非可用性丢失类错误不进入等待（返回零时长）。</param>
    /// <returns>本次应当等待的时长。</returns>
    public TimeSpan OnAvailabilityLoss(EndpointErrorKind kind)
    {
        if (!EndpointErrors.IsAvailabilityLoss(kind))
        {
            // 权限拒绝这类错误重试没有意义：让它按「失败轮」处理，不要被退避掩盖。
            return TimeSpan.Zero;
        }

        var now = _clock();

        ConsecutiveLosses++;
        EverUnavailable = true;
        LastFailure = kind;
        WaitingSince ??= now;
        IsWaiting = true;

        var delay = DelayFor(ConsecutiveLosses);
        NextAttemptAt = now + delay;

        return delay;
    }

    /// <summary>现在是否该再试一次（不在等待中，或等待已到期）。</summary>
    public bool ShouldAttempt(DateTimeOffset now) => !IsWaiting || now >= NextAttemptAt!.Value;

    /// <summary>还要等多久（不在等待中时返回零）。</summary>
    public TimeSpan Remaining(DateTimeOffset now)
    {
        if (!IsWaiting || NextAttemptAt is not { } next)
        {
            return TimeSpan.Zero;
        }

        var remaining = next - now;

        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// 一轮真的做成了 IO：等待结束，计数清零。
    ///
    /// 「连上了」不算恢复 —— 只有真的做成了读写/枚举才调用这里。
    /// </summary>
    public void OnSuccess()
    {
        ConsecutiveLosses = 0;
        WaitingSince = null;
        NextAttemptAt = null;
        LastFailure = null;
        IsWaiting = false;
    }

    /// <summary>第 <paramref name="attempt"/> 次等待的时长（指数退避 + 抖动 + 封顶）。</summary>
    private TimeSpan DelayFor(int attempt)
    {
        var exponent = Math.Min(attempt - 1, 30);
        var raw = Options.InitialDelay.TotalMilliseconds * Math.Pow(Options.Multiplier, exponent);
        var capped = Math.Min(raw, Options.MaxDelay.TotalMilliseconds);

        var sample = _jitter();

        if (sample is < 0 or > 1 || double.IsNaN(sample))
        {
            sample = 0.5;
        }

        var factor = 1.0 + (Options.JitterFraction * ((2.0 * sample) - 1.0));
        var milliseconds = Math.Max(0.0, capped * factor);

        return TimeSpan.FromMilliseconds(Math.Round(milliseconds));
    }
}
