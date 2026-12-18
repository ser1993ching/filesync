using System.Runtime.InteropServices;
using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 界面单实例守卫：本机只允许**一个** FileSync 界面窗口。
///
/// ### 为什么需要它
///
/// 用户要的是「双击一个图标就能用」（待办清单 #1）。但双击两次就会开两个窗口：
/// 两个窗口各自连同一个 Host、各自轮询任务页 —— 白占一份内存（UI 的预算只有 4–7 MB），
/// 而且用户会以为「怎么有两个」。
///
/// ### 第二个实例做什么
///
/// 不是报错退出，而是**把已有窗口叫到前台**（广播「激活」消息），然后自己退出。
/// 这样「双击图标」永远只有一个窗口，且第二次双击是有用的动作。
///
/// ### 为什么用命名 Mutex 而不是文件锁
///
/// 与 Host 侧同一个理由（WORKLOG §83）：进程被强杀时句柄随进程消失，
/// 不留下需要人工清理的残留。
///
/// ### ★ 可重入陷阱（Host 侧踩过一次，这里照抄防线）
///
/// Win32 互斥体对**持有线程**是可重入的：同一线程再 <c>WaitOne</c> 会直接成功。
/// 若不加进程级标志，同一进程里第二次调用会**静默拿到第二把锁**，
/// 把「只有一个界面」变成谎言（WORKLOG §83.3）。
/// </summary>
public sealed class UiInstanceGuard : IDisposable
{
    /// <summary>本进程是否已经抢过锁（无论成败）。</summary>
    private static int _acquiredInThisProcess;

    private Mutex? _mutex;

    private UiInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    /// <summary>
    /// 尝试成为唯一的那个界面进程（用约定的互斥体名）。
    /// </summary>
    /// <returns>抢到返回守卫（**必须 Dispose 才释放**）；已有界面在跑返回 null。</returns>
    public static UiInstanceGuard? TryAcquire() =>
        TryAcquire(DesktopInstanceNames.UiSingleInstanceMutexName());

    /// <summary>
    /// 尝试成为唯一的那个界面进程（指定互斥体名）。
    /// </summary>
    /// <param name="mutexName">互斥体名（测试用唯一名字，避免与真机上跑着的界面互相干扰）。</param>
    /// <returns>抢到返回守卫；已被占用返回 null。</returns>
    public static UiInstanceGuard? TryAcquire(string mutexName)
    {
        ArgumentException.ThrowIfNullOrEmpty(mutexName);

        if (Interlocked.CompareExchange(ref _acquiredInThisProcess, 1, 0) != 0)
        {
            // 本进程已经拿过（或已经退货）：不再重入。
            return null;
        }

        var mutex = new Mutex(initiallyOwned: false, mutexName);

        try
        {
            // 0 毫秒：拿不到立刻返回，绝不阻塞启动路径。
            if (mutex.WaitOne(0))
            {
                return new UiInstanceGuard(mutex);
            }
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者被强杀了：内核已经把锁交给我们，继续当成「抢到」。
            return new UiInstanceGuard(mutex);
        }

        mutex.Dispose();

        // 抢不到：把标志退回，让调用方下次还能再试。
        Volatile.Write(ref _acquiredInThisProcess, 0);

        return null;
    }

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

        Volatile.Write(ref _acquiredInThisProcess, 0);
    }
}

/// <summary>
/// 「把已有界面叫到前台」的跨进程消息。
///
/// ### 为什么用注册消息而不是写死的 <c>WM_APP+n</c>
///
/// <c>RegisterWindowMessageW</c> 注册的名字由系统保证**全系统一致**：
/// 所有进程拿到的消息号相同，广播才对得上。
/// 写死的数值在不同进程/会话里可能撞车，撞车就意味着「广播唤醒了不相干的窗口」。
/// </summary>
public static class UiActivation
{
    /// <summary>本进程注册到的消息号（0 = 注册失败，调用方按「不支持激活」处理）。</summary>
    public static uint MessageId { get; private set; }

    /// <summary>注册激活消息（进程启动时调一次）。</summary>
    /// <returns>消息号；0 = 注册失败。</returns>
    public static uint Register()
    {
        MessageId = RegisterWindowMessage(DesktopInstanceNames.UiActivateMessageName);
        return MessageId;
    }

    /// <summary>广播「请把界面叫到前台」。</summary>
    /// <returns>true = 已投递。</returns>
    public static bool Broadcast()
    {
        if (MessageId == 0)
        {
            return false;
        }

        return PostMessage(new IntPtr(-1), MessageId, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW", ExactSpelling = true, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
