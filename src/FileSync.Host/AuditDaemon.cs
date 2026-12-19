using System.Globalization;
using System.Text.Json.Nodes;
using FileSync.Abstractions.State;
using FileSync.Engine.Audit;
using FileSync.Engine.Monitoring;

namespace FileSync.Host;

/// <summary>
/// 后台周期对账的<b>闹钟</b>：一个任务、一次运行、下一次到期时刻。
///
/// ## 它解决什么问题
///
/// T2.6 的判定（<see cref="AuditSchedule.Decide"/>）、配置持久化（<c>TaskDefinition.AuditIntervalTicks</c>）、
/// 可复核报告（<c>reports/audit-*.md</c>）都已落地，但**到期判定只在 `sync` 被手动调用时发生**。
/// 也就是说：没人敲命令 → 永远不到期 → 周期对账名存实亡。
/// 这一层把「到期」变成「真的会去跑」。
///
/// ## 设计边界（有意为之，不是没做完）
///
/// <list type="number">
/// <item><b>不是 Windows 服务</b>。它不装 SCM 服务、不注册开机自启——
/// 那属于 T3.4「monitor 服务化」，且需要管理员权限与安装器。
/// 这一层是**同一份代码**可以被前台命令（<c>audit daemon</c>）与将来的宿主宿主复用的核心。</item>
/// <item><b>不自己写 journal</b>。<see cref="AuditMarker.ReadStateAsync"/> 是只读的重放；
/// 「审计已发生」这条记录由引擎在跑完那一轮时写（<c>FullAuditPerformed</c>）——
/// 如果闹钟也写一条，就会出现「闹钟说审计了、引擎没跑」的假账。</item>
/// <item><b>判定一律走 <see cref="AuditSchedule.Decide"/></b>，这里没有一行时间比较。
/// 两处各算一次迟早会出现「status 说没到期、闹钟说该跑」。</item>
/// </list>
///
/// ## 时钟与等待都可注入
///
/// 闹钟按 <c>Interval</c>（默认 1 分钟）醒来一次**重新判定**，而不是「睡到 nextDueUtc」
/// —— 因为配置可能在这期间被改（间隔变短 / 关掉），一次长睡眠会让它错过。
/// 测试注入 <see cref="Delay"/> 就能零真实等待地把「第 N 次醒来」精确安排出来。
/// </summary>
public sealed class AuditDaemon
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>创建一个闹钟。</summary>
    /// <param name="clock">取当前时刻（测试可注入）。</param>
    /// <param name="delay">等待（测试可注入；null = <see cref="Task.Delay(TimeSpan, CancellationToken)"/>）。</param>
    public AuditDaemon(Func<DateTimeOffset>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((duration, ct) => Task.Delay(duration, ct));
    }

    /// <summary>取当前时刻（给调用方拼报告用，与判定同一个时钟）。</summary>
    public DateTimeOffset Now() => _clock();

    /// <summary>
    /// 读一个任务的审计状态，并按当前时刻判定「现在该不该审计」。
    ///
    /// 只读：不创建 journal、不写任何文件 —— 与 <c>status</c> 同一条纪律。
    /// </summary>
    /// <param name="journal">状态存储（journal 不存在时 <see cref="AuditMarker.ReadStateAsync"/> 返回 Never）。</param>
    /// <param name="options">审计配置（null = 没配周期）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>判定结果；没配周期时返回 null。</returns>
    public async Task<AuditDueCheck?> CheckAsync(
        IStateStore journal,
        AuditScheduleOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);

        if (options is null)
        {
            return null;
        }

        var now = _clock();
        var state = await AuditMarker.ReadStateAsync(journal, ct).ConfigureAwait(false);
        var decision = new AuditSchedule(options with { Clock = _clock }).Decide(state, now);

        return new AuditDueCheck(now, state, decision);
    }

    /// <summary>
    /// 循环：每 <see cref="AuditDaemonOptions.Interval"/> 醒来一次，
    /// 判定某个任务是否到期；到期就调 <c>onDue</c>。
    ///
    /// <para>
    /// <b><paramref name="onDue"/> 抛异常不会终止闹钟</b>：一次审计失败（NAS 掉线、权限）
    /// 不等于「以后不用审计了」。异常被记进报告后继续等下一条。
    /// 唯一的退出方式是取消。
    /// </para>
    /// </summary>
    /// <param name="stateOf">每次醒来重新解析「当前任务定义 → 审计配置」（null = 不再启用）。</param>
    /// <param name="journalOf">每次醒来重新解析 journal（任务被删掉时返回 null → 本轮跳过）。</param>
    /// <param name="onDue">到期的处理（跑一轮对账 / 打印 / 记一条）。返回值会进报告。</param>
    /// <param name="options">闹钟配置。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<AuditDaemonReport> RunAsync(
        Func<AuditDaemonTick, AuditScheduleOptions?> stateOf,
        Func<AuditScheduleOptions, Task<IStateStore?>> journalOf,
        Func<AuditDueCheck, CancellationToken, Task<string?>> onDue,
        AuditDaemonOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stateOf);
        ArgumentNullException.ThrowIfNull(journalOf);
        ArgumentNullException.ThrowIfNull(onDue);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Interval, TimeSpan.Zero);

        var ticks = 0;
        var dueCount = 0;
        var errors = new List<string>();
        var maxTicks = options.MaxTicksEffective;

        while (!ct.IsCancellationRequested && ticks < maxTicks)
        {
            // 第一次立即判定（用户敲了 daemon 就说明他希望现在就看一眼），
            // 之后每 Interval 一次。
            if (ticks > 0 || options.DelayFirstTick)
            {
                try
                {
                    await _delay(options.Interval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            ticks++;

            var audit = stateOf(new AuditDaemonTick(ticks, _clock()));

            if (audit is null)
            {
                options.OnTick?.Invoke(new AuditDaemonTickEvent(ticks, Due: false, Reason: null, Note: "任务未配置周期对账。"));

                if (options.ExitWhenNotConfigured)
                {
                    break;
                }

                continue;
            }

            IStateStore? journal;

            try
            {
                journal = await journalOf(audit).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 数据目录暂时读不到：下一拍再看，不当成致命错误。
                errors.Add(ex.Message);
                options.OnTick?.Invoke(new AuditDaemonTickEvent(ticks, Due: false, Reason: null, Note: ex.Message));
                continue;
            }

            if (journal is null)
            {
                options.OnTick?.Invoke(new AuditDaemonTickEvent(ticks, Due: false, Reason: null, Note: "任务状态目录不存在。"));

                if (options.ExitWhenNotConfigured)
                {
                    break;
                }

                continue;
            }

            AuditDueCheck check;

            try
            {
                check = (await CheckAsync(journal, audit, ct).ConfigureAwait(false))!;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex.Message);
                options.OnTick?.Invoke(new AuditDaemonTickEvent(ticks, Due: false, Reason: null, Note: ex.Message));
                continue;
            }

            if (!check.Decision.Due)
            {
                options.OnTick?.Invoke(
                    new AuditDaemonTickEvent(ticks, Due: false, Reason: check.Decision.Reason, Note: null));
                continue;
            }

            dueCount++;

            string? note;

            try
            {
                note = await onDue(check, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 一次审计失败 ≠ 以后不用审计：记下继续。
                errors.Add(ex.Message);
                note = "到期处理失败：" + ex.Message;
            }

            options.OnTick?.Invoke(new AuditDaemonTickEvent(ticks, Due: true, Reason: check.Decision.Reason, Note: note));
        }

        return new AuditDaemonReport(ticks, dueCount, errors);
    }

    /// <summary>
    /// 从任务定义算出审计配置，同时给出「为什么关着」。
    ///
    /// <see cref="AuditOptions.Resolve"/> 是给「一次 sync」用的；闹钟要的是长期语义：
    /// 没配周期 → 不是错误，就是「这个任务不参与周期对账」，返回 null 让调用方明确关掉，
    /// 而不是拿默认值把审计悄悄打开。
    /// </summary>
    public static AuditScheduleOptions? ResolveSchedule(TaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (definition.AuditIntervalTicks is not { } ticks)
        {
            return null;
        }

        return new AuditScheduleOptions
        {
            Interval = TimeSpan.FromTicks(ticks),
            MaxRunsBetweenAudits = definition.AuditMaxRuns ?? AuditOptions.DefaultMaxRuns,
        };
    }
}
/// <summary>一次醒来（传给「重新解析配置」的回调）。</summary>
/// <param name="Tick">第几拍（从 1 开始）。</param>
/// <param name="Now">这一拍的时刻。</param>
public sealed record AuditDaemonTick(int Tick, DateTimeOffset Now);

/// <summary>一拍的结果（给调用方打印人话）。</summary>
/// <param name="Tick">第几拍。</param>
/// <param name="Due">这一拍是否到期。</param>
/// <param name="Reason">判定原因（不到期时说明为什么）。</param>
/// <param name="Note">附加说明（到期处理的结果 / 跳过原因）。</param>
public sealed record AuditDaemonTickEvent(int Tick, bool Due, AuditReason? Reason, string? Note);

/// <summary>一次到期判定。</summary>
/// <param name="Now">判定时刻。</param>
/// <param name="State">上次审计状态（自 journal 重放）。</param>
/// <param name="Decision">判定结论。</param>
public sealed record AuditDueCheck(DateTimeOffset Now, AuditState State, AuditDecision Decision);

/// <summary>闹钟配置。</summary>
public sealed record AuditDaemonOptions
{
    /// <summary>醒来间隔（每一次都重新判定，不一次睡到到期）。</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>最多拍多少（null = 不限，直到取消）。</summary>
    public int? MaxTicks { get; init; }

    /// <summary>第一拍是否先等一个 Interval（默认 false = 立刻判定一次）。</summary>
    public bool DelayFirstTick { get; init; }

    /// <summary>什么时候收工：发现任务没配周期对账就退出（一次性诊断用）。</summary>
    public bool ExitWhenNotConfigured { get; init; }

    /// <summary>每一拍的通知（打印人话）。</summary>
    public Action<AuditDaemonTickEvent>? OnTick { get; init; }

    /// <summary>实际上限（null 会变成 int.MaxValue，方便循环里比较）。</summary>
    public int MaxTicksEffective => MaxTicks ?? int.MaxValue;
}

/// <summary>闹钟跑完之后的总结。</summary>
/// <param name="Ticks">总拍数。</param>
/// <param name="DueCount">到期拍数。</param>
/// <param name="Errors">期间的错误（不终止闹钟）。</param>
public sealed record AuditDaemonReport(int Ticks, int DueCount, IReadOnlyList<string> Errors)
{
    /// <summary>格式化成一行摘要。</summary>
    public string Summary =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"周期对账闹钟：共 {Ticks} 拍，到期 {DueCount} 次，错误 {Errors.Count} 次。");

    /// <summary>JSON 表示（Host 的信封里用）。</summary>
    public static JsonObject ToJson(AuditDaemonReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        return new JsonObject
        {
            ["ticks"] = report.Ticks,
            ["dueCount"] = report.DueCount,
            ["errorCount"] = report.Errors.Count,
            ["errors"] = JsonEnvelope.ToArray(report.Errors),
        };
    }
}
