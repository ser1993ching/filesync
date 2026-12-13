using FileSync.Abstractions.Endpoints;

namespace FileSync.Engine.Availability;

/// <summary>
/// 端点可用性（T2.3；`docs/v3-NAS与本地文件系统适配层.md` §7、§10）。
///
/// 三态而不是布尔，是因为「还没确认断」和「确认断了」的处置不同：
/// 前者还能靠退避重试自己恢复，后者只能靠一次**实际读写**探测恢复。
/// 但两者在安全侧一致：**都不允许做依赖「远端缺失」的判定与删除**。
/// </summary>
public enum EndpointAvailability
{
    /// <summary>最近一次真实 IO 成功：观察结果可信。</summary>
    Healthy = 0,

    /// <summary>出现过可用性丢失错误，仍在退避预算内：暂停破坏性判定，等重试。</summary>
    Degraded = 1,

    /// <summary>预算用尽（或明确不可达）：只能由一次实际读写探测确认恢复。</summary>
    Unavailable = 2,
}

/// <summary>端点可用性的快照（供 Host / UI / 日志输出）。</summary>
/// <param name="Side">端点（"a" / "b"）。</param>
/// <param name="State">当前状态。</param>
/// <param name="ConsecutiveFailures">连续失败次数。</param>
/// <param name="LastFailure">最近一次失败类别。</param>
/// <param name="SinceFirstFailure">从第一次可用性失败至今的时长。</param>
/// <param name="DestructiveAllowed">是否允许破坏性动作（只有 Healthy 才允许）。</param>
/// <param name="RequiresExplicitProbe">是否必须由实际读写探测才能恢复。</param>
/// <param name="RejectedProbes">被拒绝的「没有实际 IO 的恢复声明」次数（诊断用）。</param>
public sealed record EndpointAvailabilityReport(
    string Side,
    EndpointAvailability State,
    int ConsecutiveFailures,
    EndpointErrorKind? LastFailure,
    TimeSpan SinceFirstFailure,
    bool DestructiveAllowed,
    bool RequiresExplicitProbe,
    int RejectedProbes);

/// <summary>
/// 单个端点的可用性状态机（T2.3）。
///
/// 为什么需要它：现在「断线不产生伪删除」只有一条兜底（扫描不完整 → 不许删），
/// 而真正的危险形态是**重连后的下一轮**：链路恢复了、扫描「完整」了，
/// 于是删除判定被放行 —— 但如果恢复只是链路层面恢复、服务端数据还没回来，
/// 这一轮就会用「读到的空目录」冒充「用户删光了」。
///
/// 因此规则是：
/// <list type="number">
/// <item>只有**实际 IO 成功**才能宣告 Healthy（连接可用、路径存在都不算）；</item>
/// <item>只有 <see cref="EndpointErrorKind"/> 里属于「可用性丢失」的错误才改变状态
/// （权限拒绝、文件被占用这类**路径局部**错误不该让整个端点停摆）；</item>
/// <item>非 Healthy 期间 <see cref="DestructiveAllowed"/> 恒为 false。</item>
/// </list>
///
/// 时钟与抖动都从外部注入：时间相关逻辑必须能在测试里精确断言，不能靠 sleep。
/// </summary>
public sealed class EndpointAvailabilityTracker
{
    private readonly Func<DateTimeOffset> _clock;

    private readonly Func<double> _jitter;

    private DateTimeOffset? _firstFailureAt;

    private DateTimeOffset? _lastFailureAt;

    public EndpointAvailabilityTracker(
        string side,
        RetryBackoffOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        Func<double>? jitter = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(side);

        Side = side;
        Options = options ?? RetryBackoffOptions.Default;
        Options.Validate();

        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _jitter = jitter ?? (() => Random.Shared.NextDouble());
    }

    /// <summary>端点标识（"a" / "b"）。</summary>
    public string Side { get; }

    /// <summary>退避配置。</summary>
    public RetryBackoffOptions Options { get; }

    /// <summary>当前状态。</summary>
    public EndpointAvailability State { get; private set; } = EndpointAvailability.Healthy;

    /// <summary>连续失败次数（任意类别，仅用于展示）。</summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>连续**可用性**失败次数（退避预算按这个算）。</summary>
    public int ConsecutiveAvailabilityFailures { get; private set; }

    /// <summary>最近一次失败类别。</summary>
    public EndpointErrorKind? LastFailure { get; private set; }

    /// <summary>被拒绝的「没有实际 IO 的恢复声明」次数。</summary>
    public int RejectedProbes { get; private set; }

    /// <summary>
    /// 是否允许破坏性动作（删除、覆盖）。
    ///
    /// 只有 <see cref="EndpointAvailability.Healthy"/> 才允许：
    /// 不可达期间的「远端缺失」不能当作删除依据（实验五：UNC 断线报 53 而不是 2/3）。
    /// </summary>
    public bool DestructiveAllowed => State == EndpointAvailability.Healthy;

    /// <summary>是否必须由实际读写探测才能恢复。</summary>
    public bool RequiresExplicitProbe => State == EndpointAvailability.Unavailable;

    /// <summary>
    /// 记录一次 IO 失败。
    /// </summary>
    /// <returns>true 表示这次失败改变了可用性（属于可用性丢失类别）。</returns>
    public bool OnIOFailure(EndpointErrorKind kind)
    {
        ConsecutiveFailures++;
        LastFailure = kind;

        if (!EndpointErrors.IsAvailabilityLoss(kind))
        {
            // 路径局部错误（权限、被占用、名称非法……）：端点整体仍然可用，
            // 不该因为它停摆 —— 否则一个用户锁着的文件就能让整轮删除停掉。
            return false;
        }

        var now = _clock();
        _firstFailureAt ??= now;
        _lastFailureAt = now;
        ConsecutiveAvailabilityFailures++;

        State = State == EndpointAvailability.Unavailable
            ? EndpointAvailability.Unavailable
            : EndpointAvailability.Degraded;

        return true;
    }

    /// <summary>
    /// 记录一次 IO 成功：立即回到 Healthy 并清空失败计数。
    ///
    /// 注意：**只有真的做过 IO 才能调这里**（读、写、枚举都算）。
    /// 「连上了」不是证据 —— 由 <see cref="TryConfirmRecovery"/> 守住这条。
    /// </summary>
    public void OnIOSuccess()
    {
        State = EndpointAvailability.Healthy;
        ConsecutiveFailures = 0;
        ConsecutiveAvailabilityFailures = 0;
        LastFailure = null;
        _firstFailureAt = null;
        _lastFailureAt = null;
    }

    /// <summary>
    /// 下一次重试计划（预算用尽时把状态推到 <see cref="EndpointAvailability.Unavailable"/>）。
    /// </summary>
    public RetryPlan NextRetry()
    {
        var elapsed = _firstFailureAt is { } first ? _clock() - first : TimeSpan.Zero;

        var plan = RetryBackoff.NextAttempt(
            LastFailure ?? EndpointErrorKind.Unknown,
            ConsecutiveAvailabilityFailures,
            elapsed,
            Options,
            _jitter());

        if (plan.Verdict == RetryVerdict.BudgetExhausted)
        {
            State = EndpointAvailability.Unavailable;
        }

        return plan;
    }

    /// <summary>
    /// 用一次**实际读写**的结果确认恢复（规范：恢复判定必须实际做一次读写）。
    /// </summary>
    /// <param name="actualIoPerformed">这次是否真的做了读/写/枚举（只看连通性不算）。</param>
    /// <param name="succeeded">那次 IO 是否成功。</param>
    /// <returns>
    /// true = 恢复声明被接受（状态已更新）；
    /// false = 声明被拒（没有实际 IO）或 IO 仍然失败 —— 两种情况都不改变可见性放行。
    /// </returns>
    public bool TryConfirmRecovery(bool actualIoPerformed, bool succeeded)
    {
        if (!actualIoPerformed)
        {
            // 不接受「连上了 / 路径能打开句柄」这种间接证据当恢复依据。
            RejectedProbes++;
            return false;
        }

        if (!succeeded)
        {
            OnIOFailure(EndpointErrorKind.EndpointUnavailable);
            return false;
        }

        OnIOSuccess();
        return true;
    }

    /// <summary>当前快照。</summary>
    public EndpointAvailabilityReport Snapshot()
    {
        var now = _clock();
        var since = _firstFailureAt is { } first
            ? (now > first ? now - first : TimeSpan.Zero)
            : TimeSpan.Zero;

        return new EndpointAvailabilityReport(
            Side,
            State,
            ConsecutiveFailures,
            LastFailure,
            since,
            DestructiveAllowed,
            RequiresExplicitProbe,
            RejectedProbes);
    }
}
