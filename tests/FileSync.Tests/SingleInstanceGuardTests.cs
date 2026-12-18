using FileSync.Host.Ipc;

namespace FileSync.Tests;

/// <summary>
/// 「本机只允许一个后台 Host」的进程级互斥（WORKLOG §83）。
///
/// ### 为什么这组测试要小心
///
/// 锁是**整机 + 当前用户**粒度的（<c>Local\FileSync.Host.&lt;SID&gt;.Single</c>），
/// 不是每个测试目录一把。所以：
/// <list type="bullet">
/// <item>测试期间如果开发机上真有一个 Host 在跑，<see cref="SingleInstanceGuard.TryAcquire"/>
/// 会如实返回 null —— 那是**正确行为**，不该判红；</item>
/// <item>因此断言「能抢到」之前先看有没有别人占着，占着就跳过这条（而不是硬失败）。</item>
/// </list>
///
/// 反过来「抢不到」这类结论不受影响：只要我们**自己**先持有一把，第二次必然抢不到。
/// </summary>
public class SingleInstanceGuardTests
{
    /// <summary>锁名必须与默认管道名同源 —— 否则「锁唯一」和「管道唯一」会漂移成两件事。</summary>
    [Fact]
    public void 互斥体名由默认管道名推导()
    {
        var mutexName = SingleInstanceGuard.MutexName();
        var pipeName = SessionHost.DefaultPipeName();

        Assert.Contains(pipeName, mutexName, StringComparison.Ordinal);

        // 必须是 Local\ 前缀：Local 是「本会话」，Global 需要额外权限且跨会话没必要
        // （不同用户的数据目录本来就不同，各跑各的才对）。
        Assert.StartsWith(@"Local\", mutexName, StringComparison.Ordinal);
    }

    /// <summary>锁名带用户 SID，不同用户互不干扰。</summary>
    [Fact]
    public void 互斥体名带用户身份而不是固定常量()
    {
        var mutexName = SingleInstanceGuard.MutexName();

        Assert.Contains("S-1-", mutexName, StringComparison.Ordinal);
    }

    /// <summary>自己持有一把时，第二次必须抢不到 —— 否则「只起一个」根本没实现。</summary>
    [Fact]
    public void 已持有时第二次抢不到()
    {
        using var first = SingleInstanceGuard.TryAcquire();

        if (first is null)
        {
            // 开发机上确实有个 Host 在跑：结论同样成立（就是抢不到），只是没法从我们这边发起。
            return;
        }

        using var second = SingleInstanceGuard.TryAcquire();

        Assert.Null(second);
    }

    /// <summary>释放之后必须能再抢 —— 否则停过一次就再也起不来了。</summary>
    [Fact]
    public void 释放后可以重新获取()
    {
        var first = SingleInstanceGuard.TryAcquire();

        if (first is null)
        {
            return;
        }

        first.Dispose();

        using var second = SingleInstanceGuard.TryAcquire();

        Assert.NotNull(second);
    }

    /// <summary>重复 Dispose 不该抛（退出路径上会被正常回收和 finally 各调一次）。</summary>
    [Fact]
    public void 重复释放不抛异常()
    {
        var guard = SingleInstanceGuard.TryAcquire();

        if (guard is null)
        {
            return;
        }

        guard.Dispose();
        guard.Dispose();
    }

    /// <summary>
    /// 「已经有一个在跑」的那句话必须给人**照着能做的两步**：
    /// 怎么打开界面、怎么停掉后台。这两件事都是用户在
    /// 「双击了两次图标」之后真正会问的问题。
    /// </summary>
    [Fact]
    public void 已运行提示给出打开界面和停止后台两条路()
    {
        var message = SingleInstanceGuard.AlreadyRunningMessage("FileSync.Host.exe");

        // ① 说出进程叫什么 —— 人要能在任务管理器里对上号。
        Assert.Contains("FileSync.Host.exe", message, StringComparison.Ordinal);

        // ② 打开界面。
        Assert.Contains("打开", message, StringComparison.Ordinal);

        // ③ 停掉后台（托盘 + 任务管理器两条路）。
        Assert.Contains("托盘", message, StringComparison.Ordinal);
        Assert.Contains("任务管理器", message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 提示里的进程名是**可替换**的：单 exe 分流之后同一个后台可能以
    /// <c>FileSync.Host.exe</c> 或 <c>FileSync.exe</c> 出现，文案不能写死。
    /// </summary>
    [Fact]
    public void 已运行提示里的进程名可以替换()
    {
        var message = SingleInstanceGuard.AlreadyRunningMessage("FileSync.exe");

        Assert.Contains("FileSync.exe", message, StringComparison.Ordinal);
        Assert.DoesNotContain("FileSync.Host.exe", message, StringComparison.Ordinal);
    }
}
