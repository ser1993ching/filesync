using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Availability;

namespace FileSync.Tests;

/// <summary>
/// T2.3 第一刀：退避纯逻辑 + 端点可用性状态机。
///
/// 这一层完全跑在注入的时钟与抖动采样上，**不 sleep、不碰真实 IO**，
/// 所以每条时间语义都能精确断言。
/// </summary>
public sealed class RetryBackoffTests
{
    private static readonly RetryBackoffOptions Tiny = new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(100),
        Multiplier = 2.0,
        MaxDelay = TimeSpan.FromMilliseconds(500),
        JitterFraction = 0.25,
        MaxAttempts = 5,
        MaxElapsed = TimeSpan.FromSeconds(3),
    };

    // ---------------------------------------------------------------- 退避曲线

    [Fact]
    public void 等待时长_按指数增长并在上限处封顶()
    {
        var noJitter = Tiny with { JitterFraction = 0 };

        Assert.Equal(TimeSpan.FromMilliseconds(100), RetryBackoff.DelayFor(1, noJitter, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(200), RetryBackoff.DelayFor(2, noJitter, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(400), RetryBackoff.DelayFor(3, noJitter, 0.5));

        // 第 4 次裸值 800ms > 上限 500ms → 封顶。
        Assert.Equal(TimeSpan.FromMilliseconds(500), RetryBackoff.DelayFor(4, noJitter, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(500), RetryBackoff.DelayFor(30, noJitter, 0.5));
    }

    [Fact]
    public void 抖动_只在中位数附近波动且不越界()
    {
        // 采样 0.5 = 不加抖动（这样「裸退避值」本身才可断言）。
        var nominal = RetryBackoff.DelayFor(2, Tiny, 0.5);
        var lowest = RetryBackoff.DelayFor(2, Tiny, 0.0);
        var highest = RetryBackoff.DelayFor(2, Tiny, 1.0);

        Assert.Equal(TimeSpan.FromMilliseconds(200), nominal);
        Assert.Equal(TimeSpan.FromMilliseconds(150), lowest);   // -25%
        Assert.Equal(TimeSpan.FromMilliseconds(250), highest);  // +25%
        Assert.True(lowest < nominal && nominal < highest);

        // 抖动永远不会把等待变成负数。
        var aggressive = Tiny with { JitterFraction = 0.99 };
        Assert.True(RetryBackoff.DelayFor(1, aggressive, 0.0) >= TimeSpan.Zero);
    }

    [Fact]
    public void 抖动采样越界_直接拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RetryBackoff.DelayFor(1, Tiny, -0.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => RetryBackoff.DelayFor(1, Tiny, 1.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => RetryBackoff.DelayFor(0, Tiny, 0.5));
    }

    // ---------------------------------------------------------------- 该不该重试

    [Theory]
    [InlineData(EndpointErrorKind.EndpointUnavailable, true)]
    [InlineData(EndpointErrorKind.Timeout, true)]
    [InlineData(EndpointErrorKind.SharingViolation, true)]
    [InlineData(EndpointErrorKind.Locked, true)]
    [InlineData(EndpointErrorKind.TransientIo, true)]
    [InlineData(EndpointErrorKind.AccessDenied, false)]
    [InlineData(EndpointErrorKind.InvalidName, false)]
    [InlineData(EndpointErrorKind.UnsupportedCapability, false)]
    [InlineData(EndpointErrorKind.NotFound, false)]
    [InlineData(EndpointErrorKind.OutOfSpace, false)]
    public void 只有可恢复错误才重试(EndpointErrorKind kind, bool retryable)
    {
        Assert.Equal(retryable, RetryBackoff.IsRetryable(kind));
        Assert.Equal(retryable, new EndpointException(kind, "x").IsRetryable);
    }

    [Fact]
    public void 永久失败_直接停手而不是耗尽预算()
    {
        var plan = RetryBackoff.NextAttempt(EndpointErrorKind.AccessDenied, 0, TimeSpan.Zero, Tiny, 0.5);

        Assert.Equal(RetryVerdict.StopPermanent, plan.Verdict);
        Assert.False(plan.ShouldRetry);
        Assert.Equal(TimeSpan.Zero, plan.Delay);
    }

    [Fact]
    public void 次数预算用尽_要求靠实际探测判定()
    {
        var plan = RetryBackoff.NextAttempt(EndpointErrorKind.EndpointUnavailable, 5, TimeSpan.Zero, Tiny, 0.5);

        Assert.Equal(RetryVerdict.BudgetExhausted, plan.Verdict);
        Assert.False(plan.ShouldRetry);
        Assert.Contains("尝试预算", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 时间预算用尽_也停手()
    {
        var plan = RetryBackoff.NextAttempt(
            EndpointErrorKind.EndpointUnavailable,
            completedAttempts: 2,
            elapsed: TimeSpan.FromSeconds(3.5),
            Tiny,
            0.5);

        Assert.Equal(RetryVerdict.BudgetExhausted, plan.Verdict);
        Assert.Contains("耗时预算", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 预算内_给出第几次尝试与等待时长()
    {
        var plan = RetryBackoff.NextAttempt(EndpointErrorKind.Timeout, 0, TimeSpan.Zero, Tiny, 0.5);

        Assert.True(plan.ShouldRetry);
        Assert.Equal(1, plan.Attempt);
        Assert.Equal(TimeSpan.FromMilliseconds(100), plan.Delay);
    }

    [Fact]
    public void 默认配置_能覆盖实验五实测的断线恢复时间()
    {
        // 实验五：SMB 断线后真正恢复可用需要 58 次尝试 / 29.5 秒。
        // 默认预算必须超过这个时长，否则「按实测校准」的常量根本不够用。
        var options = RetryBackoffOptions.Default;

        Assert.True(
            options.MaxElapsed >= TimeSpan.FromSeconds(29.5),
            $"默认耗时预算 {options.MaxElapsed.TotalSeconds}s 小于实测恢复时间 29.5s。");

        // 逐次累加裸退避值，第 N 次之后仍未超出预算 → 预算内至少能撑过实测时长。
        var elapsed = TimeSpan.Zero;
        var attempts = 0;

        while (elapsed < TimeSpan.FromSeconds(29.5) && attempts < 1000)
        {
            attempts++;
            elapsed += RetryBackoff.DelayFor(attempts, options, 0.5);
            Assert.True(attempts <= options.MaxAttempts, "次数预算先于时间预算耗尽，与实测标定不符。");
        }

        Assert.InRange(attempts, 2, options.MaxAttempts);
    }

    [Fact]
    public void 非法配置_全部拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (Tiny with { InitialDelay = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Tiny with { Multiplier = 0.5 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Tiny with { MaxDelay = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Tiny with { JitterFraction = 1.0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Tiny with { MaxAttempts = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Tiny with { MaxElapsed = TimeSpan.Zero }).Validate());
    }

    // ---------------------------------------------------------------- 可用性状态机

    [Fact]
    public void 初始健康_破坏性动作允许()
    {
        var tracker = new EndpointAvailabilityTracker("a");

        Assert.Equal(EndpointAvailability.Healthy, tracker.State);
        Assert.True(tracker.DestructiveAllowed);
        Assert.False(tracker.RequiresExplicitProbe);
    }

    [Fact]
    public void 可用性丢失_立即暂停破坏性判定()
    {
        var tracker = new EndpointAvailabilityTracker("a", Tiny, Clock());

        Assert.True(tracker.OnIOFailure(EndpointErrorKind.EndpointUnavailable));

        Assert.Equal(EndpointAvailability.Degraded, tracker.State);
        Assert.False(tracker.DestructiveAllowed);
        Assert.Equal(1, tracker.ConsecutiveAvailabilityFailures);
    }

    [Theory]
    [InlineData(EndpointErrorKind.AccessDenied)]
    [InlineData(EndpointErrorKind.NotFound)]
    [InlineData(EndpointErrorKind.Locked)]
    [InlineData(EndpointErrorKind.InvalidName)]
    public void 路径局部错误_不停摆整个端点(EndpointErrorKind kind)
    {
        var tracker = new EndpointAvailabilityTracker("a", Tiny, Clock());

        Assert.False(tracker.OnIOFailure(kind));

        Assert.Equal(EndpointAvailability.Healthy, tracker.State);
        Assert.True(tracker.DestructiveAllowed, "一个被占用的文件不该让整轮删除停掉。");
        Assert.Equal(1, tracker.ConsecutiveFailures);
        Assert.Equal(0, tracker.ConsecutiveAvailabilityFailures);
    }

    [Fact]
    public void 实际IO成功_立即恢复健康并清空计数()
    {
        var tracker = new EndpointAvailabilityTracker("a", Tiny, Clock());

        tracker.OnIOFailure(EndpointErrorKind.Timeout);
        tracker.OnIOSuccess();

        Assert.Equal(EndpointAvailability.Healthy, tracker.State);
        Assert.True(tracker.DestructiveAllowed);
        Assert.Equal(0, tracker.ConsecutiveFailures);
        Assert.Null(tracker.LastFailure);
    }

    [Fact]
    public void 预算用尽_进入不可达_必须靠实际探测才能回来()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var tracker = new EndpointAvailabilityTracker("b", Tiny, () => now, () => 0.5);

        // 连续失败 + 每次推进到下一次重试：直到预算耗尽。
        RetryPlan plan;
        do
        {
            tracker.OnIOFailure(EndpointErrorKind.EndpointUnavailable);
            plan = tracker.NextRetry();
            now += plan.Delay;
        }
        while (plan.ShouldRetry);

        Assert.Equal(RetryVerdict.BudgetExhausted, plan.Verdict);
        Assert.Equal(EndpointAvailability.Unavailable, tracker.State);
        Assert.False(tracker.DestructiveAllowed);
        Assert.True(tracker.RequiresExplicitProbe);
    }

    [Fact]
    public void 恢复声明_没有实际IO不算数()
    {
        var tracker = new EndpointAvailabilityTracker("b", Tiny, Clock());
        tracker.OnIOFailure(EndpointErrorKind.EndpointUnavailable);

        // 「连上了」/「句柄能打开」都不算证据：规范要求实际做一次读写。
        Assert.False(tracker.TryConfirmRecovery(actualIoPerformed: false, succeeded: true));

        Assert.Equal(EndpointAvailability.Degraded, tracker.State);
        Assert.False(tracker.DestructiveAllowed);
        Assert.Equal(1, tracker.RejectedProbes);

        // 真的做了读写且成功 → 接受。
        Assert.True(tracker.TryConfirmRecovery(actualIoPerformed: true, succeeded: true));
        Assert.Equal(EndpointAvailability.Healthy, tracker.State);
        Assert.True(tracker.DestructiveAllowed);
    }

    [Fact]
    public void 恢复探测仍然失败_维持不可达()
    {
        var tracker = new EndpointAvailabilityTracker("b", Tiny, Clock());
        tracker.OnIOFailure(EndpointErrorKind.EndpointUnavailable);

        Assert.False(tracker.TryConfirmRecovery(actualIoPerformed: true, succeeded: false));

        Assert.NotEqual(EndpointAvailability.Healthy, tracker.State);
        Assert.False(tracker.DestructiveAllowed);
    }

    [Fact]
    public void 快照_给出暂停判定所需的一切()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var tracker = new EndpointAvailabilityTracker("a", Tiny, () => now, () => 0.5);

        tracker.OnIOFailure(EndpointErrorKind.EndpointUnavailable);
        now = now.AddSeconds(5);
        tracker.OnIOFailure(EndpointErrorKind.Timeout);

        var snapshot = tracker.Snapshot();

        Assert.Equal("a", snapshot.Side);
        Assert.Equal(EndpointAvailability.Degraded, snapshot.State);
        Assert.Equal(2, snapshot.ConsecutiveFailures);
        Assert.Equal(EndpointErrorKind.Timeout, snapshot.LastFailure);
        Assert.Equal(TimeSpan.FromSeconds(5), snapshot.SinceFirstFailure);
        Assert.False(snapshot.DestructiveAllowed);
    }

    private static Func<DateTimeOffset> Clock()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        return () => now;
    }
}
