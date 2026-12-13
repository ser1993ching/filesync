namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 重试退避的配置（`docs/v3-NAS与本地文件系统适配层.md` §10：
/// 「重试仅针对可恢复错误，采用指数退避 + 随机抖动 + 最大次数/时间预算」）。
/// </summary>
/// <param name="InitialDelay">第一次重试前的等待时长。</param>
/// <param name="Multiplier">每次重试等待时长的放大倍数（指数退避）。</param>
/// <param name="MaxDelay">单次等待上限（防止指数增长后长时间僵死）。</param>
/// <param name="JitterFraction">抖动比例：在 ±该比例内随机化（0.25 = ±25%）。</param>
/// <param name="MaxAttempts">总尝试次数预算。</param>
/// <param name="MaxElapsed">总耗时预算。</param>
public sealed record RetryBackoffOptions
{
    /// <summary>
    /// 默认配置。
    ///
    /// **按阶段 0 实验五标定**（`docs/experiments/05-smb-fault-injection.md`）：
    /// SMB 断线后客户端真正恢复可用需要 **58 次尝试 / 29.5 秒**，
    /// 期间错误码始终是 53。默认预算给到 60 秒（实验值的约 2 倍余量），
    /// 累计等待序列 0.25 / 0.5 / 1 / 2 / 4 / 8 / 8 … 秒，
    /// 约在第 11 次尝试时用满预算 —— 也就是说：**能覆盖实测恢复时间，又不会无限僵死**。
    ///
    /// 真机出现更长期断线时，**加大 <see cref="MaxElapsed"/> 而不是缩短间隔**：
    /// 缩短间隔只会让多个客户端同时打在还没起来的服务端上（惊群），
    /// 而且会把「链路抖动」放大成持续的无效 IO。
    /// </summary>
    public static RetryBackoffOptions Default { get; } = new();

    /// <summary>第一次重试前的等待时长。</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>每次重试等待时长的放大倍数。</summary>
    public double Multiplier { get; init; } = 2.0;

    /// <summary>单次等待上限。</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>抖动比例（0.25 = ±25%）。</summary>
    public double JitterFraction { get; init; } = 0.25;

    /// <summary>总尝试次数预算。</summary>
    public int MaxAttempts { get; init; } = 20;

    /// <summary>总耗时预算。</summary>
    public TimeSpan MaxElapsed { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>校验配置自洽性（构造后由使用方调用，避免把非法配置带进调度器）。</summary>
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

        if (MaxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, "尝试次数预算至少为 1。");
        }

        if (MaxElapsed <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxElapsed), MaxElapsed, "耗时预算必须为正。");
        }
    }
}

/// <summary>一次重试判定的结论。</summary>
public enum RetryVerdict
{
    /// <summary>可以再试一次（等 <see cref="RetryPlan.Delay"/> 之后再试）。</summary>
    Retry = 0,

    /// <summary>永久失败：重试没有意义（权限、名称非法、能力不支持、磁盘满等）。</summary>
    StopPermanent = 1,

    /// <summary>预算用尽：不是「永久失败」，但接下来必须靠**实际读写探测**判定能否恢复。</summary>
    BudgetExhausted = 2,
}

/// <summary>一次重试判定的结果。</summary>
/// <param name="Verdict">结论。</param>
/// <param name="Delay">等待时长（仅 <see cref="RetryVerdict.Retry"/> 时有意义）。</param>
/// <param name="Attempt">这次是第几次尝试（从 1 开始）。</param>
/// <param name="Reason">说明（给日志与 UI 用）。</param>
public sealed record RetryPlan(RetryVerdict Verdict, TimeSpan Delay, int Attempt, string Reason)
{
    /// <summary>是否应当再试。</summary>
    public bool ShouldRetry => Verdict == RetryVerdict.Retry;
}

/// <summary>
/// 退避与重试判定的纯逻辑（不碰时钟、不碰 IO，因此可以逐组合断言）。
///
/// 分工：**能不能重试**看错误分类，**隔多久重试**看退避策略，
/// **还该不该重试**看预算。这三件事在这一层定死，调度器只负责执行。
/// </summary>
public static class RetryBackoff
{
    /// <summary>指数增长的最大指数（防止 <see cref="Math.Pow"/> 溢出成 Infinity）。</summary>
    private const int MaxExponent = 30;

    /// <summary>
    /// 该错误类别是否值得重试（规范 §10：可恢复错误才重试）。
    ///
    /// **单一事实来源**：<see cref="EndpointException.IsRetryable"/> 也走这里，
    /// 免得「异常上说的」和「调度器做的」两处结论漂移。
    /// </summary>
    public static bool IsRetryable(EndpointErrorKind kind) => kind switch
    {
        EndpointErrorKind.EndpointUnavailable => true,
        EndpointErrorKind.Timeout => true,
        EndpointErrorKind.SharingViolation => true,
        EndpointErrorKind.Locked => true,
        EndpointErrorKind.TransientIo => true,
        _ => false,
    };

    /// <summary>
    /// 第 <paramref name="attempt"/> 次重试前的等待时长。
    /// </summary>
    /// <param name="attempt">第几次尝试（从 1 开始，1 = 第一次重试前）。</param>
    /// <param name="options">退避配置。</param>
    /// <param name="jitterSample">抖动采样，取值 [0,1]；0.5 表示不加抖动（等于裸退避值）。</param>
    public static TimeSpan DelayFor(int attempt, RetryBackoffOptions options, double jitterSample)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        if (jitterSample is < 0 or > 1 || double.IsNaN(jitterSample))
        {
            throw new ArgumentOutOfRangeException(nameof(jitterSample), jitterSample, "抖动采样必须在 [0,1] 内。");
        }

        var exponent = Math.Min(attempt - 1, MaxExponent);
        var raw = options.InitialDelay.TotalMilliseconds * Math.Pow(options.Multiplier, exponent);
        var capped = Math.Min(raw, options.MaxDelay.TotalMilliseconds);

        // 采样 0.5 落在区间正中 → 因子 1.0（不加抖动）；两端取到 ±JitterFraction。
        var factor = 1.0 + (options.JitterFraction * ((2.0 * jitterSample) - 1.0));
        var milliseconds = Math.Max(0.0, capped * factor);

        return TimeSpan.FromMilliseconds(Math.Round(milliseconds));
    }

    /// <summary>
    /// 判定下一次尝试。
    /// </summary>
    /// <param name="kind">上一次失败的错误类别。</param>
    /// <param name="completedAttempts">已经尝试过的次数（0 = 还没试过）。</param>
    /// <param name="elapsed">这一轮从第一次失败到现在累计流逝的时间。</param>
    /// <param name="options">退避配置。</param>
    /// <param name="jitterSample">抖动采样，取值 [0,1]。</param>
    public static RetryPlan NextAttempt(
        EndpointErrorKind kind,
        int completedAttempts,
        TimeSpan elapsed,
        RetryBackoffOptions options,
        double jitterSample)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(completedAttempts);

        if (!IsRetryable(kind))
        {
            return new RetryPlan(
                RetryVerdict.StopPermanent,
                TimeSpan.Zero,
                completedAttempts + 1,
                $"{kind} 不是可恢复错误，重试没有意义。");
        }

        if (completedAttempts >= options.MaxAttempts)
        {
            return new RetryPlan(
                RetryVerdict.BudgetExhausted,
                TimeSpan.Zero,
                completedAttempts + 1,
                $"已用完 {options.MaxAttempts} 次尝试预算。");
        }

        if (elapsed >= options.MaxElapsed)
        {
            return new RetryPlan(
                RetryVerdict.BudgetExhausted,
                TimeSpan.Zero,
                completedAttempts + 1,
                $"已用完 {options.MaxElapsed.TotalSeconds:0.#} 秒耗时预算。");
        }

        return new RetryPlan(
            RetryVerdict.Retry,
            DelayFor(completedAttempts + 1, options, jitterSample),
            completedAttempts + 1,
            $"{kind} 可恢复，等待后重试第 {completedAttempts + 1} 次。");
    }
}
