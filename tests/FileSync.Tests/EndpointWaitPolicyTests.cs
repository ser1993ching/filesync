using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Availability;

namespace FileSync.Tests;

/// <summary>
/// 端点不可达时的**跨轮**等待策略（NAS 断开韧性）。
///
/// 这组用例盯的是三条纪律：
/// <list type="number">
/// <item><b>退避是跨轮的</b>：不可达之后不是立刻下一轮，而是等一等；</item>
/// <item><b>没有次数预算</b>：NAS 可以断几天，绝不能「用完预算就再也不试了」；</item>
/// <item><b>只处理可用性丢失</b>：权限拒绝这类错误不该被退避掩盖成「NAS 掉线」。</item>
/// </list>
/// </summary>
public sealed class EndpointWaitPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 初始状态_不在等待中()
    {
        var policy = new EndpointWaitPolicy(clock: () => Start);

        Assert.False(policy.IsWaiting);
        Assert.False(policy.EverUnavailable);
        Assert.Equal(0, policy.ConsecutiveLosses);
        Assert.True(policy.ShouldAttempt(Start));
        Assert.Equal(TimeSpan.Zero, policy.Remaining(Start));
    }

    [Fact]
    public void 不可达_进入等待_并给出等待时长()
    {
        var policy = NewPolicy();

        var delay = policy.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable);

        Assert.True(policy.IsWaiting);
        Assert.True(policy.EverUnavailable);
        Assert.Equal(1, policy.ConsecutiveLosses);
        Assert.Equal(Start, policy.WaitingSince);
        Assert.Equal(EndpointErrorKind.EndpointUnavailable, policy.LastFailure);
        Assert.Equal(TimeSpan.FromSeconds(5), delay);
        Assert.Equal(Start + TimeSpan.FromSeconds(5), policy.NextAttemptAt);
    }

    [Fact]
    public void 连续不可达_等待时长指数增长()
    {
        var policy = NewPolicy();

        var delays = new List<TimeSpan>();

        for (var i = 0; i < 4; i++)
        {
            delays.Add(policy.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable));
        }

        Assert.Equal(
            [
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(20),
                TimeSpan.FromSeconds(40),
            ],
            delays);
    }

    [Fact]
    public void 等待时长封顶_不会无限增长()
    {
        var policy = NewPolicy();

        TimeSpan delay = default;

        for (var i = 0; i < 30; i++)
        {
            delay = policy.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable);
        }

        Assert.Equal(TimeSpan.FromMinutes(1), delay);
    }

    [Fact]
    public void 没有次数预算_断很久也继续等也继续试()
    {
        var policy = NewPolicy();

        for (var i = 0; i < 500; i++)
        {
            policy.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable);
        }

        // 关键：500 次不可达之后仍然在等待状态，而不是「放弃」。
        Assert.True(policy.IsWaiting);
        Assert.Equal(500, policy.ConsecutiveLosses);
    }

    [Fact]
    public void 等待未到期_不许再试_到期后可以试()
    {
        var policy = NewPolicy();
        policy.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable);

        Assert.False(policy.ShouldAttempt(Start));
        Assert.False(policy.ShouldAttempt(Start + TimeSpan.FromSeconds(4)));
        Assert.True(policy.ShouldAttempt(Start + TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.FromSeconds(1), policy.Remaining(Start + TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void 一次成功_等待结束_计数清零()
    {
        var policy = NewPolicy();

        policy.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable);
        policy.OnAvailabilityLoss(EndpointErrorKind.Timeout);

        Assert.Equal(2, policy.ConsecutiveLosses);

        policy.OnSuccess();

        Assert.False(policy.IsWaiting);
        Assert.Equal(0, policy.ConsecutiveLosses);
        Assert.Null(policy.WaitingSince);
        Assert.Null(policy.NextAttemptAt);
        Assert.Null(policy.LastFailure);

        // 但「曾经不可达」这个事实要留着（诊断要回答「是不是刚才掉过线」）。
        Assert.True(policy.EverUnavailable);
    }

    [Theory]
    [InlineData(EndpointErrorKind.AccessDenied)]
    [InlineData(EndpointErrorKind.OutOfSpace)]
    [InlineData(EndpointErrorKind.PermanentIo)]
    public void 非可用性丢失_不进入等待(EndpointErrorKind kind)
    {
        var policy = NewPolicy();

        var delay = policy.OnAvailabilityLoss(kind);

        Assert.Equal(TimeSpan.Zero, delay);
        Assert.False(policy.IsWaiting);
        Assert.False(policy.EverUnavailable);
        Assert.Equal(0, policy.ConsecutiveLosses);
    }

    [Fact]
    public void 抖动_在配置比例内()
    {
        var options = new EndpointWaitOptions
        {
            InitialDelay = TimeSpan.FromSeconds(10),
            Multiplier = 1,
            MaxDelay = TimeSpan.FromSeconds(10),
            JitterFraction = 0.25,
        };

        var low = new EndpointWaitPolicy(options, () => Start, () => 0.0);
        var high = new EndpointWaitPolicy(options, () => Start, () => 1.0);
        var mid = new EndpointWaitPolicy(options, () => Start, () => 0.5);

        Assert.Equal(TimeSpan.FromSeconds(7.5), low.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable));
        Assert.Equal(TimeSpan.FromSeconds(12.5), high.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable));
        Assert.Equal(TimeSpan.FromSeconds(10), mid.OnAvailabilityLoss(EndpointErrorKind.EndpointUnavailable));
    }

    [Fact]
    public void 配置非法_构造时拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointWaitOptions { InitialDelay = TimeSpan.Zero }.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointWaitOptions { Multiplier = 0.5 }.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointWaitOptions
            {
                InitialDelay = TimeSpan.FromMinutes(5),
                MaxDelay = TimeSpan.FromMinutes(1),
            }.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointWaitOptions { JitterFraction = 1.0 }.Validate());
    }

    private static EndpointWaitPolicy NewPolicy() =>
        new(EndpointWaitOptions.Default, () => Start, () => 0.5);
}
