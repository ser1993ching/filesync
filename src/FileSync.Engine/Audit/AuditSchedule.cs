namespace FileSync.Engine.Audit;

/// <summary>
/// 审计判定的原因（这一轮为什么该 / 不该做强制全量对账）。
///
/// 原因必须能被报出来：「这轮为什么强制全量」是用户会问的问题，
/// 只给一个 bool 的话，出了事没人能解释。
/// </summary>
public enum AuditReason
{
    /// <summary>还没到期。</summary>
    NotYetDue,

    /// <summary>从未审计过 —— 首轮必须审计一次。</summary>
    NeverAudited,

    /// <summary>距上次审计已满一个间隔（计划内审计）。</summary>
    IntervalElapsed,

    /// <summary>
    /// 时钟回拨（<c>now &lt; 上次审计时间</c>）。
    ///
    /// 为什么必须当成「该审计」：回拨后「距上次审计」是负数，
    /// 按时间条件就**永远等不到到期** —— 那等于「永远不审计」。
    /// </summary>
    ClockRollback,

    /// <summary>
    /// 距上次审计已跑满最大轮数。
    ///
    /// 这是与时间无关的兜底：不管时钟怎么走、间隔配得多长，
    /// 审计最多隔这么多轮就必须做一次。
    /// </summary>
    MaxRunsExceeded,
}

/// <summary>
/// 审计的跨轮状态（上一次审计是什么时候、之后跑了几轮）。
///
/// 「跑了几轮」必须单独记：只有「上次审计时间」的话，
/// 一台跑得极密的机器可能一直卡在「距上次审计还没满 24 小时」里，
/// 于是审计被无限推迟 —— 轮数是时间之外的第二把尺子。
/// </summary>
public sealed record AuditState
{
    /// <summary>上一次审计完成的时间（UTC）；null = 从未审计过。</summary>
    public DateTimeOffset? LastAuditUtc { get; init; }

    /// <summary>上次审计之后已经跑了几轮。</summary>
    public int RunsSinceLastAudit { get; init; }

    /// <summary>「从未审计过」的初始状态。</summary>
    public static AuditState Never { get; } = new();
}

/// <summary>审计判定结果。</summary>
public sealed record AuditDecision
{
    /// <summary>这一轮是否该做强制全量对账。</summary>
    public required bool Due { get; init; }

    /// <summary>判定原因（人能读懂的依据）。</summary>
    public required AuditReason Reason { get; init; }

    /// <summary>
    /// 下一次**最早可能**到期的时刻（null = 已经到期 / 立即）。
    ///
    /// 注意是「最早可能」，不是「保证会审计」：轮数上限可能让它更早。
    /// </summary>
    public DateTimeOffset? NextDueUtc { get; init; }

    /// <summary>一句中文说明（直接进日志 / 报告）。</summary>
    public string Explanation { get; init; } = string.Empty;
}

/// <summary>
/// 周期对账的判定参数（T2.6 第一刀）。
///
/// 这一刀只回答「**该不该审计**」，不负责「什么时候跑」——
/// 后台定时器是 Host/服务层的事（另一张卡），不在这里。
/// </summary>
public sealed record AuditScheduleOptions
{
    /// <summary>
    /// 两次审计之间的目标间隔（默认 24 小时）。
    ///
    /// 语义是「距上次审计满这么久就该审计一次」。
    /// </summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// 两次**计划内**审计之间的最小间隔（默认 1 小时）。
    ///
    /// 它只给「计划内」审计兜底：间隔被配得比它还短时（例如 0 或 5 分钟），
    /// 听它的 —— 审计不是「跑一轮就查一遍」。
    ///
    /// 它**不拦**「该审计就必须审计」的三种情形（从未审计 / 时钟回拨 / 轮数超限）：
    /// 那三种是「不能永远不审计」的兜底，轮数超限宁可提前审计也不推迟。
    /// </summary>
    public TimeSpan MinimumGapBetweenAudits { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// 距上次审计最多允许跑多少轮（默认 24）。
    ///
    /// 超过就必须审计一次：这是与时间无关的第二把尺子，
    /// 保证「跑得很密」或「时钟不对」都不会把审计无限推迟。
    /// </summary>
    public int MaxRunsBetweenAudits { get; init; } = 24;

    /// <summary>时钟注入（测试用；默认 UTC now）。</summary>
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>默认参数。</summary>
    public static AuditScheduleOptions Default { get; } = new();
}

/// <summary>
/// 「这一轮该不该做强制全量对账」的判定器（T2.6 第一刀）。
///
/// 这是一个**纯逻辑**组件：给它上一轮的状态和当前时刻，它给出一个结论 + 原因。
/// 没有任何 IO、没有定时器、不读时钟（时钟由调用方注入）——
/// 这样「该不该审计」这件事可以被单独穷举测试，
/// 不用起一轮真实同步。
///
/// 判定规则（按顺序）：
/// <list type="number">
/// <item><b>从未审计过</b> → 该审计（首轮必须有一次全量基线）；</item>
/// <item><b>时钟回拨</b>（now &lt; 上次审计时间）→ 该审计
/// （否则「距上次审计」永远是负数，等于永远不审计）；</item>
/// <item><b>轮数超限</b>（距上次审计已跑满 <see cref="AuditScheduleOptions.MaxRunsBetweenAudits"/> 轮）
/// → 该审计（与时间无关的兜底）；</item>
/// <item><b>满间隔</b>（距上次审计 ≥ <see cref="AuditScheduleOptions.Interval"/>，
/// 且 ≥ <see cref="AuditScheduleOptions.MinimumGapBetweenAudits"/>）→ 该审计；</item>
/// <item>否则 → 不该审计。</item>
/// </list>
///
/// 前三条是「硬触发」：它们的共同点是**不能让审计被无限推迟**，
/// 因此不受最小间隔约束。第四条是「计划内」审计，受最小间隔约束。
/// </summary>
public sealed class AuditSchedule
{
    private readonly AuditScheduleOptions _options;

    /// <summary>用默认参数构造。</summary>
    public AuditSchedule()
        : this(null)
    {
    }

    /// <summary>用指定参数构造。</summary>
    public AuditSchedule(AuditScheduleOptions? options)
    {
        _options = options ?? new AuditScheduleOptions();
    }

    /// <summary>生效的参数。</summary>
    public AuditScheduleOptions Options => _options;

    /// <summary>当前时刻（走注入的时钟）。</summary>
    public DateTimeOffset Now() => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>判定这一轮该不该做强制全量对账。</summary>
    /// <param name="last">上一轮的审计状态（<see cref="AuditState.Never"/> = 从未审计过）。</param>
    /// <param name="now">当前时刻。</param>
    public AuditDecision Decide(AuditState last, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(last);

        if (last.LastAuditUtc is not { } lastAudit)
        {
            return new AuditDecision
            {
                Due = true,
                Reason = AuditReason.NeverAudited,
                NextDueUtc = now,
                Explanation = "从未审计过：首轮必须做一次强制全量对账。",
            };
        }

        // 时钟回拨：now < last 时按时间条件永远等不到到期 —— 不能因此永远不审计。
        if (now < lastAudit)
        {
            return new AuditDecision
            {
                Due = true,
                Reason = AuditReason.ClockRollback,
                NextDueUtc = now,
                Explanation =
                    $"时钟回拨（现在 {now:O} 早于上次审计 {lastAudit:O}）：本轮强制审计一次，避免永远等不到到期。",
            };
        }

        var elapsed = now - lastAudit;

        // 轮数上限：与时间无关的兜底。
        if (last.RunsSinceLastAudit >= _options.MaxRunsBetweenAudits)
        {
            return new AuditDecision
            {
                Due = true,
                Reason = AuditReason.MaxRunsExceeded,
                NextDueUtc = now,
                Explanation =
                    $"距上次审计已跑满 {last.RunsSinceLastAudit} 轮（上限 {_options.MaxRunsBetweenAudits}）：本轮强制审计一次。",
            };
        }

        // 计划内审计：满间隔，且不早于最小间隔。
        var interval = _options.Interval;
        var gap = _options.MinimumGapBetweenAudits;

        if (elapsed >= interval && elapsed >= gap)
        {
            return new AuditDecision
            {
                Due = true,
                Reason = AuditReason.IntervalElapsed,
                NextDueUtc = now,
                Explanation =
                    $"距上次审计已过 {elapsed.TotalHours:F1} 小时（间隔 {interval.TotalHours:F1} 小时）：本轮强制审计一次。",
            };
        }

        var effective = interval > gap ? interval : gap;

        return new AuditDecision
        {
            Due = false,
            Reason = AuditReason.NotYetDue,
            NextDueUtc = lastAudit + effective,
            Explanation =
                $"距上次审计才过 {elapsed.TotalHours:F1} 小时（间隔 {interval.TotalHours:F1} 小时，"
                + $"已跑 {last.RunsSinceLastAudit}/{_options.MaxRunsBetweenAudits} 轮）：本轮不强制全量。",
        };
    }
}
