using FileSync.Abstractions.Ipc;
using FileSync.Host.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 「本机有哪些 FileSync 实例」的名字约定（管道名 / 单实例互斥体 / 激活消息）。
///
/// ### 为什么这些要有用例
///
/// 这些名字是**跨进程**约定：Host 与 UI 各算各的，早年各算一份（各写一遍前缀与过滤规则）。
/// 漂移的症状非常难查：UI 报「连不上 Host」，Host 明明在跑、管道明明在监听
/// （WORKLOG §82 修的正是这类症状）。现在两边共用一份实现，
/// 用例负责钉住「**谁跟谁必须一致**」。
/// </summary>
public class DesktopInstanceNameTests
{
    [Fact]
    public void 管道名由前缀与用户标识组成()
    {
        var name = DesktopInstanceNames.HostPipeName();

        Assert.StartsWith(DesktopInstanceNames.PipePrefix + ".", name, StringComparison.Ordinal);
        Assert.True(name.Length > DesktopInstanceNames.PipePrefix.Length + 1);
    }

    [Fact]
    public void 管道名里不含管道不允许的字符()
    {
        var name = DesktopInstanceNames.HostPipeName();

        Assert.DoesNotContain(name, c => c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
    }

    /// <summary>Host 与 UI 算出来的管道名必须一模一样（否则 UI 连不上 Host）。</summary>
    [Fact]
    public void Host_与_UI_的管道名一致()
    {
        Assert.Equal(DesktopInstanceNames.HostPipeName(), SessionHost.DefaultPipeName());
        Assert.Equal(DesktopInstanceNames.HostPipeName(), HostBridge.DefaultPipeName());
    }

    /// <summary>Host 的单实例锁名必须由管道名推导（锁与管道一一对应）。</summary>
    [Fact]
    public void Host_单实例锁名与共享约定一致()
    {
        Assert.Equal(DesktopInstanceNames.HostSingleInstanceMutexName(), SingleInstanceGuard.MutexName());
        Assert.Equal("Local\\" + DesktopInstanceNames.HostPipeName() + ".Single", SingleInstanceGuard.MutexName());
    }

    /// <summary>界面与后台服务的锁是**两把**（后台服务常驻，界面随时开关）。</summary>
    [Fact]
    public void 界面锁与后台服务锁不是同一把()
    {
        Assert.NotEqual(DesktopInstanceNames.UiSingleInstanceMutexName(), DesktopInstanceNames.HostSingleInstanceMutexName());
        Assert.Contains("FileSync.Ui.", DesktopInstanceNames.UiSingleInstanceMutexName(), StringComparison.Ordinal);
    }

    /// <summary>
    /// 激活消息名在两套实现里必须一致：启动器用平台层的 <c>RegisterWindowMessage</c>，
    /// 界面用自己那份 —— 两边拿到的消息号必须相同，否则「叫老窗口到前台」叫不动。
    /// </summary>
    [Fact]
    public void 激活消息号在界面与平台层一致()
    {
        var fromPlatform = FileSync.Platform.Windows.Shell.DesktopShell.RegisterMessage(
            DesktopInstanceNames.UiActivateMessageName);

        var fromUi = UiActivation.Register();

        Assert.NotEqual(0u, fromPlatform);
        Assert.Equal(fromPlatform, fromUi);
    }
}

/// <summary>
/// 界面单实例守卫：第二个界面进程不该开第二个窗口。
/// </summary>
public class UiInstanceGuardTests
{
    /// <summary>测试专用互斥体名：每次跑都是一把新的锁，不与真机上跑着的界面抢。</summary>
    private static string NewMutexName() => "Local\\FileSync.Tests.Ui." + Guid.NewGuid().ToString("N");

    [Fact]
    public void 第一次抢锁成功()
    {
        using var guard = UiInstanceGuard.TryAcquire(NewMutexName());

        Assert.NotNull(guard);
    }

    /// <summary>
    /// 同一进程里第二次抢必须失败。
    ///
    /// ★ 这是 Win32 互斥体「对持有线程可重入」的坑：同一线程再 WaitOne 会直接成功，
    /// 于是同进程第二次调用会**静默拿到第二把锁**，把「只有一个界面」变成谎言
    /// （Host 侧踩过一次，WORKLOG §83.3；这里照抄同一道防线）。
    /// </summary>
    [Fact]
    public void 同进程第二次抢不到()
    {
        using var first = UiInstanceGuard.TryAcquire(NewMutexName());
        var second = UiInstanceGuard.TryAcquire(NewMutexName());

        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public void 释放之后可以再抢()
    {
        var first = UiInstanceGuard.TryAcquire(NewMutexName());
        Assert.NotNull(first);
        first!.Dispose();

        using var second = UiInstanceGuard.TryAcquire(NewMutexName());
        Assert.NotNull(second);
    }
}
