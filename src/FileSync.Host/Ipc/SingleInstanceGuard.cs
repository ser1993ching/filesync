using System.Globalization;

namespace FileSync.Host.Ipc;

/// <summary>
/// 「本机只允许一个后台 Host」的进程级互斥（WORKLOG §83）。
///
/// ### 为什么需要它
///
/// 以前跑到第二个 <c>ipc serve</c> 才会发现管道名被占，而那时的处理是
/// 「退出码 6 + 让人去 <c>tasklist</c> 杀进程」（§82 修好的）。但那仍然是**事后**：
/// 用户双击了两次图标，第二次要么报错、要么悄悄多占一份内存。
///
/// 这里提前一步：起服务**之前**先抢一把命名 Mutex，抢不到就直接说「已经有一个在跑」，
/// 并告诉人怎么把它叫回来 / 怎么停掉它 —— 不再有第二个 Host 走到建管道那一步。
///
/// ### 为什么是 Mutex 而不是文件锁
///
/// Mutex 由内核管：进程被强杀（任务管理器「结束任务」、崩溃）时句柄随进程消失，
/// **不会留下需要人工清理的残留**。文件锁会留下锁文件，反而要额外做陈旧检测。
///
/// ### 名字为什么带 SID
///
/// 与管道名同一个理由：快速用户切换 / 多会话下，不同用户各自跑一个自己的 Host 是对的，
/// 它们的数据目录本来就不同。把别人的锁当成自己的会用错数据。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    /// <summary>
    /// 本进程是否已经抢过锁（无论成败）。
    ///
    /// ★ 这是必要的：Win32 互斥体**对持有线程是可重入的** —— 同一个线程再 <c>WaitOne</c>
    /// 会直接成功并累加计数。生产上每个进程只抢一次，本来碰不到；但一旦有人
    /// 在同一个进程里跑两次 <c>ipc serve</c>（测试就这么干），会**静默地**拿到第二把锁，
    /// 把「本机只有一个 Host」这个谎言坐实。用一个进程级标志把它变成真的一次性语义。
    ///
    /// 代价：锁不跟着线程走而是跟着进程，所以只有**主线程**该调 <see cref="TryAcquire"/>。
    /// </summary>
    private static int _acquiredInThisProcess;

    private Mutex? _mutex;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    /// <summary>
    /// 本机当前用户的 Host 互斥体名。
    ///
    /// **刻意由 <see cref="SessionHost.DefaultPipeName"/> 推导**，而不是再算一遍 SID：
    /// 锁与管道必须一一对应（「管道能建的只有一个」=「Host 只有一个」）。
    /// 两处各自算 SID 迟早会漂移——那时会出现「抢到了锁但管道名属于别人」这种
    /// 谁也解释不清的状态。
    /// </summary>
    public static string MutexName() =>
        @"Local\" + SessionHost.DefaultPipeName() + ".Single";

    /// <summary>
    /// 尝试成为唯一的那个 Host。
    /// 成功返回已持有锁的 <see cref="SingleInstanceGuard"/>（**必须 Dispose 才会释放**）；
    /// 已有一个在跑则返回 <c>null</c>（这是正常结果，不是错误）。
    /// </summary>
    public static SingleInstanceGuard? TryAcquire()
    {
        // 本进程已经拿过（或已经退货)：不再重入（见 _acquiredInThisProcess 的说明）。
        if (Interlocked.CompareExchange(ref _acquiredInThisProcess, 1, 0) != 0)
        {
            return null;
        }

        var mutex = new Mutex(initiallyOwned: false, MutexName());

        try
        {
            // 0 毫秒：只要拿不到就立刻返回，绝不阻塞启动路径。
            if (mutex.WaitOne(0))
            {
                return new SingleInstanceGuard(mutex);
            }
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者没走正常释放就死了（被强杀 / 崩溃）。
            // 内核已经把锁交给我们了 —— 这正是我们想要的，继续往下当成「抢到」。
            return new SingleInstanceGuard(mutex);
        }

        mutex.Dispose();

        // 抢不到，说明确实有别人在跑。把标志退回，让调用方下次还能再试
        // （否则一个「先试一下看有没有人」的探针就会把本进程永久锁死）。
        Volatile.Write(ref _acquiredInThisProcess, 0);

        return null;
    }

    /// <summary>
    /// 第二个实例该说的话：不报错误码，而是告诉人**已经有一个在跑，怎么找它**。
    ///
    /// 措辞面向「用 Windows 自带工具的人」：给出任务管理器里看得见的名字
    /// （<c>FileSync.Host.exe</c>）和托盘退出方式，而不是让他去猜。
    /// </summary>
    public static string AlreadyRunningMessage(string processName) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "已经有一个 FileSync 后台服务在运行（{0}），本次启动直接退出。\n"
            + "  · 要打开界面：双击 FileSync 图标，或点托盘的「打开主窗口」。\n"
            + "  · 要停掉后台：右键托盘图标选「退出 FileSync 后台服务」，\n"
            + "    或在任务管理器里找到 {0} 结束它（详细信息页按名称排序即可看到）。",
            processName);

    public void Dispose()
    {
        var mutex = _mutex;
        _mutex = null;

        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 当前线程并不持有它（不该发生；发生了也不值得让退出路径崩掉）。
        }

        mutex.Dispose();

        // 释放后本进程可以再抢（与 _acquiredInThisProcess 的语义配套）。
        Volatile.Write(ref _acquiredInThisProcess, 0);
    }
}
