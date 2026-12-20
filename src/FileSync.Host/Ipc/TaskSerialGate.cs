using System.Collections.Concurrent;

namespace FileSync.Host.Ipc;

/// <summary>
/// 进程内**任务级**串行门闩：同一个任务同一时刻只允许一个同步轮次在跑。
///
/// ### 为什么需要它（这就是待办 #39 的根因）
///
/// 同一个任务在一个进程里可能有两条会跑同步的路：
/// <list type="number">
/// <item>手动「立即同步」（<see cref="SyncRunManager"/> 的执行路径）；</item>
/// <item>自动监控轮次（<c>monitor serve</c> / 合并后的常驻循环）。</item>
/// </list>
///
/// 两者同时执行时会各拿一份「当时的」计划：先跑的那个把目标端改掉了，
/// 后跑的那个按旧计划逐项做乐观并发校验 —— 全部被拒 → 报一堆**假失败**。
/// 实测（待办 #39，100 个文件并发两个 <c>sync --run</c>）：
/// 第一个成功 100/100，第二个 100 项全失败、退出码 4，
/// 而磁盘上结果完全正确（100 个冲突副本齐全）。
///
/// ### 为什么不用 <c>lease.json</c>
///
/// 租约是**跨进程 / 跨机器**的，而且要求两侧端点能力里有 <c>ReliableLease</c>。
/// 这里是同一进程里的两条代码路径 —— 用租约等于为省一个信号量去要 NAS 能力，
/// 且每轮多一次心跳盘 IO。
/// **两层都要**：进程内用这个门闩，跨进程仍靠租约。
///
/// ### 为什么自动轮次「抢不到就跳过」而不是排队
///
/// 自动轮次的语义是「有变化就对齐」。排队会堆出一堆过时轮次（每轮都要重新扫描）；
/// 而下一轮周期轮会兜底，**不丢正确性**。手动路径则反过来 —— 必须排队等，
/// 因为那是用户点下去的动作，「跳过」等于「点了没反应」。
/// </summary>
public sealed class TaskSerialGate
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 手动路径：**排队等**，等到为止（尊重取消）。
    /// </summary>
    /// <param name="taskId">任务 id（大小写不敏感）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>释放句柄；<c>Dispose</c> 时放行下一个。</returns>
    public async ValueTask<IDisposable> AcquireAsync(string taskId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var gate = GetGate(taskId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        return new Holder(gate);
    }

    /// <summary>
    /// 自动轮次：**抢不到就跳过**（不排队、不阻塞）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <returns>抢到的释放句柄；已被占时返回 <c>null</c>（本轮跳过）。</returns>
    public IDisposable? TryAcquire(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var gate = GetGate(taskId);
        return gate.Wait(TimeSpan.Zero) ? new Holder(gate) : null;
    }

    /// <summary>
    /// 该任务当前是否有人占着（供 <c>status</c> 类只读查询用，不加锁语义）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <returns>有人占着 = true。</returns>
    public bool IsHeld(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        // CurrentCount == 0 表示已被占用（初始 1）。
        // 读它不是原子协议，只用来说「大概在跑」——不得用它做正确性判断。
        return _gates.TryGetValue(taskId, out var gate) && gate.CurrentCount == 0;
    }

    private SemaphoreSlim GetGate(string taskId) =>
        _gates.GetOrAdd(taskId, static _ => new SemaphoreSlim(1, 1));

    /// <summary>释放句柄：只能释放一次（重复 Dispose 不得把信号量多放一次）。</summary>
    private sealed class Holder : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _released;

        public Holder(SemaphoreSlim gate) => _gate = gate;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _gate.Release();
            }
        }
    }
}
