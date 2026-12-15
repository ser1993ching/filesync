using FileSync.Engine.Audit;

namespace FileSync.Tests;

/// <summary>
/// 空闲时段审计（T2.6）：只让**计划内**审计落在用户指定的时间窗口里。
///
/// 守两件事：
/// <list type="number">
/// <item>白天不该做那次「全盘遍历」的重活（但到了间隔这件事必须单独报出来，不能伪装成「未到期」）；</item>
/// <item>三个硬触发（从未审计 / 时钟回拨 / 轮数超限）**不能被窗口推迟** ——
/// 它们的全部意义就是「不许无限推迟审计」。</item>
/// </list>
/// </summary>
public sealed class AuditIdleWindowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 不配空闲时段时_到间隔就审()
    {
        var decision = Schedule().Decide(AuditedAt(T0), T0.AddHours(30));

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.IntervalElapsed, decision.Reason);
    }

    [Fact]
    public void 窗口内到间隔_立即审()
    {
        var window = Window(2, 5);
        var decision = Schedule(window).Decide(AuditedAt(T0), new DateTimeOffset(2026, 1, 2, 3, 0, 0, TimeSpan.Zero));

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.IntervalElapsed, decision.Reason);
    }

    [Fact]
    public void 窗口外到间隔_推迟到下一个窗口_并如实说是推迟不是未到期()
    {
        var window = Window(2, 5);
        var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

        var decision = Schedule(window).Decide(AuditedAt(T0), now);

        Assert.False(decision.Due);
        Assert.Equal(AuditReason.OutsideIdleWindow, decision.Reason);
        Assert.Equal(new DateTimeOffset(2026, 1, 3, 2, 0, 0, TimeSpan.Zero), decision.NextDueUtc);
        Assert.Contains("推迟", decision.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void 未到期时_报出的最早到期时刻也落在窗口内()
    {
        // 间隔 24h → 最早 2026-01-02T00:00Z，但那不在 02:00–05:00 里，应报 02:00Z。
        var decision = Schedule(Window(2, 5)).Decide(AuditedAt(T0), T0.AddHours(10));

        Assert.False(decision.Due);
        Assert.Equal(AuditReason.NotYetDue, decision.Reason);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 2, 0, 0, TimeSpan.Zero), decision.NextDueUtc);
    }

    [Fact]
    public void 硬触发之一_从未审计_不被窗口拦住()
    {
        var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

        var decision = Schedule(Window(2, 5)).Decide(AuditState.Never, now);

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.NeverAudited, decision.Reason);
    }

    [Fact]
    public void 硬触发之二_轮数超限_不被窗口拦住()
    {
        var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

        var decision = Schedule(Window(2, 5)).Decide(AuditedAt(now.AddMinutes(-5), runs: 24), now);

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.MaxRunsExceeded, decision.Reason);
    }

    [Fact]
    public void 硬触发之三_时钟回拨_不被窗口拦住()
    {
        var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

        var decision = Schedule(Window(2, 5)).Decide(AuditedAt(now.AddHours(6)), now);

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.ClockRollback, decision.Reason);
    }

    [Theory]
    [InlineData(23, 30, true)]
    [InlineData(2, 0, true)]
    [InlineData(21, 59, false)]
    [InlineData(3, 0, false)]
    [InlineData(12, 0, false)]
    public void 跨午夜窗口的边界(int hour, int minute, bool expected)
    {
        var window = new AuditIdleWindow { Start = new TimeOnly(22, 0), End = new TimeOnly(3, 0) };
        var now = new DateTimeOffset(2026, 1, 2, hour, minute, 0, TimeSpan.Zero);

        Assert.Equal(expected, window.Contains(now));
    }

    [Fact]
    public void 跨午夜窗口的下一个开始时刻()
    {
        var window = new AuditIdleWindow { Start = new TimeOnly(22, 0), End = new TimeOnly(3, 0) };

        // 白天 → 今天 22:00。
        Assert.Equal(
            new DateTimeOffset(2026, 1, 2, 22, 0, 0, TimeSpan.Zero),
            window.NextStart(new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero)));

        // 已在窗口内（23:30）→ 明天 22:00。
        Assert.Equal(
            new DateTimeOffset(2026, 1, 3, 22, 0, 0, TimeSpan.Zero),
            window.NextStart(new DateTimeOffset(2026, 1, 2, 23, 30, 0, TimeSpan.Zero)));

        // 窗口尾巴（01:00，属于昨晚开的那一段）→ 今天 22:00。
        Assert.Equal(
            new DateTimeOffset(2026, 1, 2, 22, 0, 0, TimeSpan.Zero),
            window.NextStart(new DateTimeOffset(2026, 1, 2, 1, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void 窗口按时区解释_而不是按UTC()
    {
        // +08:00 的 02:00–05:00 == UTC 的 18:00–21:00。
        var zone = TimeZoneInfo.CreateCustomTimeZone("t+8", TimeSpan.FromHours(8), "T+8", "T+8");
        var window = new AuditIdleWindow
        {
            Start = new TimeOnly(2, 0),
            End = new TimeOnly(5, 0),
            TimeZone = zone,
        };

        Assert.True(window.Contains(new DateTimeOffset(2026, 1, 2, 19, 0, 0, TimeSpan.Zero)));
        Assert.False(window.Contains(new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero)));

        // 该时刻在 +8 是 01-03 02:00，所以「到间隔了」这一轮会审。
        var decision = Schedule(window).Decide(AuditedAt(T0), new DateTimeOffset(2026, 1, 2, 18, 30, 0, TimeSpan.Zero));

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.IntervalElapsed, decision.Reason);
    }

    [Fact]
    public void 空窗口等于永远不审计_必须拒绝()
    {
        var window = new AuditIdleWindow { Start = new TimeOnly(3, 0), End = new TimeOnly(3, 0) };

        var error = Assert.Throws<ArgumentException>(() => Schedule(window));

        Assert.Contains("永远不审计", error.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    private static AuditSchedule Schedule(AuditIdleWindow? window = null) =>
        new(new AuditScheduleOptions { Interval = TimeSpan.FromHours(24), IdleWindow = window });

    private static AuditIdleWindow Window(int startHour, int endHour) =>
        new() { Start = new TimeOnly(startHour, 0), End = new TimeOnly(endHour, 0) };

    private static AuditState AuditedAt(DateTimeOffset lastAudit, int runs = 0) =>
        new() { LastAuditUtc = lastAudit, RunsSinceLastAudit = runs };
}
