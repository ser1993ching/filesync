using FileSync.Engine.Audit;

namespace FileSync.Tests;

/// <summary>
/// T2.6 第一刀：「这一轮该不该做强制全量对账」的判定（T2.6 周期对账与内容审计）。
///
/// 这是**纯逻辑**门禁：不跑同步、不碰文件系统，只穷举判定的边界。
/// 边界一共五条，每一条都必须有明确的结论与原因：
/// <list type="number">
/// <item>从未审计过 → 首轮必须审计；</item>
/// <item>刚好到期（差一秒不算）→ 审计；</item>
/// <item>时钟回拨（now &lt; 上次审计时间）→ 审计，否则永远等不到到期；</item>
/// <item>轮数超限 → 审计（与时间无关的兜底）；</item>
/// <item>最小间隔 → 只约束「计划内」审计，拦不住「必须审计」的三种情形。</item>
/// </list>
/// </summary>
public class AuditScheduleTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    private static AuditState StateAfter(DateTimeOffset lastAudit, int runs = 0) =>
        new() { LastAuditUtc = lastAudit, RunsSinceLastAudit = runs };

    [Fact]
    public void 从未审计过_首轮必须审计()
    {
        var decision = new AuditSchedule().Decide(AuditState.Never, Origin);

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.NeverAudited, decision.Reason);
        Assert.NotEmpty(decision.Explanation);
    }

    [Fact]
    public void 刚好到期_算到期()
    {
        var decision = new AuditSchedule().Decide(StateAfter(Origin), Origin + TimeSpan.FromHours(24));

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.IntervalElapsed, decision.Reason);
    }

    [Fact]
    public void 差一秒没到期_不审计()
    {
        var decision = new AuditSchedule().Decide(StateAfter(Origin), Origin + TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

        Assert.False(decision.Due);
        Assert.Equal(AuditReason.NotYetDue, decision.Reason);
    }

    [Fact]
    public void 时钟回拨_必须审计_否则永远等不到到期()
    {
        // now < 上次审计时间：「距上次审计」是负数，按时间条件永远等不到 Interval。
        var decision = new AuditSchedule().Decide(StateAfter(Origin), Origin - TimeSpan.FromHours(1));

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.ClockRollback, decision.Reason);
    }

    [Fact]
    public void 轮数超限_必须审计_哪怕时间还没到()
    {
        var decision = new AuditSchedule().Decide(
            StateAfter(Origin, runs: 24),
            Origin + TimeSpan.FromMinutes(1));

        Assert.True(decision.Due);
        Assert.Equal(AuditReason.MaxRunsExceeded, decision.Reason);
    }

    [Fact]
    public void 轮数没超限_不审计()
    {
        var decision = new AuditSchedule().Decide(
            StateAfter(Origin, runs: 23),
            Origin + TimeSpan.FromMinutes(1));

        Assert.False(decision.Due);
        Assert.Equal(AuditReason.NotYetDue, decision.Reason);
    }

    [Fact]
    public void 最小间隔_计划内审计不早于它()
    {
        // 间隔配得比最小间隔还短（5 分钟 vs 1 小时）：听最小间隔的。
        var schedule = new AuditSchedule(new AuditScheduleOptions
        {
            Interval = TimeSpan.FromMinutes(5),
            MinimumGapBetweenAudits = TimeSpan.FromHours(1),
        });

        var tooEarly = schedule.Decide(StateAfter(Origin), Origin + TimeSpan.FromMinutes(10));
        Assert.False(tooEarly.Due);
        Assert.Equal(AuditReason.NotYetDue, tooEarly.Reason);

        var afterGap = schedule.Decide(StateAfter(Origin), Origin + TimeSpan.FromHours(1));
        Assert.True(afterGap.Due);
        Assert.Equal(AuditReason.IntervalElapsed, afterGap.Reason);
    }

    [Fact]
    public void 安全触发_不受最小间隔约束()
    {
        // 「必须审计」的三种情形优先于最小间隔：宁可提前审计，也不许无限推迟。
        var schedule = new AuditSchedule(new AuditScheduleOptions
        {
            Interval = TimeSpan.FromMinutes(5),
            MinimumGapBetweenAudits = TimeSpan.FromHours(1),
            MaxRunsBetweenAudits = 24,
        });

        var now = Origin + TimeSpan.FromMinutes(1);

        Assert.Equal(AuditReason.NeverAudited, schedule.Decide(AuditState.Never, now).Reason);
        Assert.Equal(
            AuditReason.ClockRollback,
            schedule.Decide(StateAfter(Origin), Origin - TimeSpan.FromMinutes(1)).Reason);
        Assert.Equal(
            AuditReason.MaxRunsExceeded,
            schedule.Decide(StateAfter(Origin, runs: 24), now).Reason);
    }

    [Fact]
    public void 下一次到期时刻_是上次审计加有效间隔()
    {
        var decision = new AuditSchedule().Decide(StateAfter(Origin), Origin + TimeSpan.FromHours(1));

        Assert.False(decision.Due);
        Assert.Equal(Origin + TimeSpan.FromHours(24), decision.NextDueUtc);
    }

    [Fact]
    public void 间隔比最小间隔短时_有效间隔取大的那个()
    {
        var schedule = new AuditSchedule(new AuditScheduleOptions
        {
            Interval = TimeSpan.FromMinutes(5),
            MinimumGapBetweenAudits = TimeSpan.FromHours(1),
        });

        var decision = schedule.Decide(StateAfter(Origin), Origin + TimeSpan.FromMinutes(1));

        Assert.Equal(Origin + TimeSpan.FromHours(1), decision.NextDueUtc);
    }

    [Fact]
    public void 时钟注入生效()
    {
        var fixedNow = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var schedule = new AuditSchedule(new AuditScheduleOptions { Clock = () => fixedNow });

        Assert.Equal(fixedNow, schedule.Now());
    }

    [Fact]
    public void 默认参数就是文档里那组()
    {
        var options = AuditScheduleOptions.Default;

        Assert.Equal(TimeSpan.FromHours(24), options.Interval);
        Assert.Equal(TimeSpan.FromHours(1), options.MinimumGapBetweenAudits);
        Assert.Equal(24, options.MaxRunsBetweenAudits);
    }
}
