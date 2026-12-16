using FileSync.Abstractions.Leases;

namespace FileSync.Engine.Sync;

/// <summary>
/// 任务租约接入配置（T2.4 第二刀）。
///
/// 为什么放在引擎而不是 Host：租约要守的是「**破坏性动作之前必须还持有租约**」这条不变量，
/// 而破坏性动作发生在执行器里，只有编排层同时知道「计划是什么」和「什么时候要执行」。
/// Host 只负责决定「这个任务要不要接管」，接管之后的时序由引擎负责。
/// </summary>
public sealed record LeaseWiring
{
    /// <summary>租约提供方（本地文件 / 未来其它实现）。</summary>
    public required ILeaseProvider Provider { get; init; }

    /// <summary>
    /// 租约时长。默认 1 分钟：足够覆盖一轮常规同步，又不至于在客户端崩溃后
    /// 让别人等太久（过期才允许接管）。
    /// </summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 心跳续租间隔（T2.4 心跳续租）；<see cref="TimeSpan.Zero"/> = 不启用（默认）。
    ///
    /// 为什么需要它：扫描一棵大树可能要几分钟，超过 1 分钟的租约时长，
    /// 没有心跳时租约会在扫描中途过期 → 另一个客户端可以接管 → 我们执行前复核时才发现
    /// （安全，但白扫一轮）。有心跳时扫描期间租约持续被续，别人的接管会被拒绝。
    ///
    /// 心跳只做一件事：周期调一次续租。它**不代替**阶段边界续租与执行前复核 ——
    /// 心跳失败（已被接管）后只是退出循环，真正停手靠下一处边界/复核抛出。
    /// 默认 0（不启）：单客户端不产生任何定时器。
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.Zero;
}

/// <summary>
/// 一轮同步的任务租约会话（T2.4 第二刀）。
///
/// 时序（全部是**同步点**，没有后台定时器 —— 见 <see cref="RenewAsync"/> 的说明）：
/// <list type="number">
/// <item>开跑前 <see cref="AcquireAsync"/>：拿不到就整轮不启动（一个字节都不写）；</item>
/// <item>每次重试尝试开头 <see cref="RenewAsync"/>：退避等待可能已经吃掉大半个租约；</item>
/// <item>执行破坏性动作前 <see cref="VerifyAsync"/>：扫描可能很久，期间租约可能已被接管；</item>
/// <item>结束时 <see cref="ReleaseAsync"/>：只删自己的租约（提供方按 LeaseId 匹配）。</item>
/// </list>
///
/// **为什么没有后台心跳定时器**：定时器要在「取消 / 异常 / 释放」三条路径上都不能泄漏，
/// 而它带来的收益只是「更早发现丢失」；本类在每个阶段边界都续租一次，
/// 加上执行前的复核，已经保证「丢失后不会再有破坏性动作」。真正的周期性心跳
/// 与 Host 的后台调度（T2.6 定时器）一起做，避免两套时间源互相打架。
/// </summary>
internal sealed class LeaseSession
{
    private readonly ILeaseProvider _provider;
    private readonly TimeSpan _duration;
    private readonly TaskLease _lease;

    private LeaseSession(ILeaseProvider provider, TimeSpan duration, TaskLease lease)
    {
        _provider = provider;
        _duration = duration;
        _lease = lease;
    }

    /// <summary>本会话持有的租约标识（释放时按它匹配，绝不删别人的）。</summary>
    public string LeaseId => _lease.LeaseId.Value;

    /// <summary>获取租约；拿不到直接抛，**不降级为「先跑再说」**。</summary>
    public static async ValueTask<LeaseSession> AcquireAsync(
        LeaseWiring wiring,
        string taskId,
        CancellationToken ct)
    {
        var result = await wiring.Provider
            .TryAcquireAsync(taskId, wiring.Duration, ct)
            .ConfigureAwait(false);

        if (!result.Acquired || result.Lease is null)
        {
            var holder = result.ExistingLease;

            var detail = holder is null
                ? result.Reason ?? "原因未知"
                : $"持有者 {holder.OwnerId}（进程 {holder.ProcessInstanceId}），"
                  + $"租约 {holder.LeaseId}，到期 {holder.ExpiresAtUtc:u}";

            throw new LeaseNotHeldException(
                $"任务「{taskId}」的租约未获得，本轮同步不启动（不做任何读写）：{detail}",
                holder);
        }

        return new LeaseSession(wiring.Provider, wiring.Duration, result.Lease);
    }

    /// <summary>
    /// 续租被拒（返回 false）说明租约已经不属于我们 → 抛 <see cref="LeaseLostException"/> 停止。
    /// </summary>
    public async ValueTask RenewAsync(CancellationToken ct)
    {
        var renewed = await _provider
            .TryRenewAsync(_lease.LeaseId, _duration, ct)
            .ConfigureAwait(false);

        if (!renewed)
        {
            throw new LeaseLostException(
                $"租约 {LeaseId} 续租被拒绝：它已不属于本进程（可能已过期并被其它客户端接管），本轮停止。");
        }
    }

    /// <summary>
    /// 破坏性动作前的复核：当前持有者必须**还是我们**。
    ///
    /// 为什么不能只依赖续租：续租成功只证明「我们还能写」，
    /// 而接管路径（另一个客户端判定我们过期后接管）恰恰是先夺走、再让我们写失败；
    /// 中间的窗口里执行计划就是双写。查询一次当前持有者是最直接的证据。
    /// </summary>
    public async ValueTask VerifyAsync(CancellationToken ct)
    {
        var current = await _provider
            .QueryAsync(_lease.TaskId, ct)
            .ConfigureAwait(false);

        if (current is null
            || !string.Equals(current.LeaseId.Value, _lease.LeaseId.Value, StringComparison.Ordinal))
        {
            throw new LeaseLostException(
                $"执行前复核发现租约已不属于本进程（本进程 {LeaseId}，"
                + $"当前 {(current is null ? "无持有者" : current.LeaseId.Value)}），"
                + "本轮已放弃执行（不产生任何破坏性动作）。");
        }
    }

    /// <summary>
    /// 释放租约（尽力而为）。
    ///
    /// 两条刻意的选择：
    /// <list type="bullet">
    /// <item>用 <see cref="CancellationToken.None"/>：用户按了 Ctrl+C 也要把租约还回去，
    /// 否则下一个客户端得白等一个租约周期；</item>
    /// <item>失败**不上抛**：同步已经做完，释放失败最多让别人等到过期；
    /// 把一次成功的同步变成失败才是真事故。</item>
    /// </list>
    /// </summary>
    public async ValueTask ReleaseAsync()
    {
        try
        {
            await _provider.ReleaseAsync(_lease.LeaseId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 记在结果里没有意义（结果已经返回），交给下一次接管时的过期判定兜底。
        }
    }

    /// <summary>
    /// 心跳续租循环（T2.4）：每 <paramref name="interval"/> 调一次续租，直到 <paramref name="ct"/> 取消。
    ///
    /// 两条刻意的选择：
    /// <list type="bullet">
    /// <item>心跳失败（续租返回 false → <see cref="LeaseLostException"/>）只退出循环，**不上抛**：
    /// 后台任务里抛了也没人接；真正停手靠下一处阶段边界续租 / 执行前复核。
    /// 那些位置在扫描/退避/执行前，能拦住破坏性动作。</item>
    /// <item>延迟函数由调用方注入（引擎选项 <c>HeartbeatDelay</c>）：测试用零真实等待的延迟，
    /// 不需要为了让定时器响而真的睡；生产用 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。</item>
    /// </list>
    /// </summary>
    public async Task RunHeartbeatAsync(
        TimeSpan interval,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await delay(interval, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await RenewAsync(ct).ConfigureAwait(false);
                }
                catch (LeaseLostException)
                {
                    // 已在別处被接管：下一处边界/复核会抛出；这里只是不再白续。
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 轮次结束（或被取消）：正常退出。
        }
    }
}

/// <summary>
/// 拿不到租约（已被别的客户端持有 / 锁等待超时）。
///
/// 这不是「失败」，而是**明确拒绝启动**：继续跑就会双写（F10）。
/// 调用方应把它呈现为「另一个客户端正在同步这个任务」，而不是重试到成功。
/// </summary>
public sealed class LeaseNotHeldException : Exception
{
    public LeaseNotHeldException(string message, TaskLease? holder)
        : base(message)
    {
        Holder = holder;
    }

    /// <summary>当前持有者（可空：锁等待超时时可能读不到）。</summary>
    public TaskLease? Holder { get; }
}

/// <summary>
/// 跑着跑着发现租约已经不属于本进程（过期被接管 / 续租被拒 / 执行前复核不符）。
///
/// 抛出即代表**本轮没有产生破坏性动作**：复核点就在执行之前。
/// </summary>
public sealed class LeaseLostException : Exception
{
    public LeaseLostException(string message)
        : base(message)
    {
    }
}
