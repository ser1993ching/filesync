using System.Security.Principal;

namespace FileSync.Abstractions.Ipc;

/// <summary>
/// 「本机有哪些 FileSync 实例」的名字约定 —— 管道名、单实例互斥体名、界面激活消息名。
///
/// ### 为什么把它放到 Abstractions
///
/// 以前 Host 与 UI **各算一份**管道名（<c>SessionHost.DefaultPipeName()</c> 与
/// <c>HostBridge.DefaultPipeName()</c>）：UI 只能依赖 <c>FileSync.Abstractions</c>，
/// 而 <c>SessionHost</c> 在 Host 模块里，所以「复制一份」是当时唯一的选择。
///
/// 复制两份的后果是**会漂移**：谁改了前缀或过滤规则，另一边不跟着改，
/// 于是 UI 报「连不上 Host」，而 Host 明明在跑（WORKLOG §82 修的正是这类症状）。
/// 现在两边都从这里取，同一份实现、同一个字符串。
///
/// ### 为什么带 SID 而不是用户名
///
/// 同一台机器上可能有同名不同 SID 的账号（不同配置文件 / 多用户登录）。
/// 管道名与互斥体名按 SID 分开，各人的 Host 与界面互不干扰 ——
/// 他们的数据目录本来就不同。
/// </summary>
public static class DesktopInstanceNames
{
    /// <summary>Host 管道名前缀（与 Host 侧历史实现同值，改动等于换管道名）。</summary>
    public const string PipePrefix = "FileSync.Host";

    /// <summary>
    /// 「把已有界面叫到前台」用的窗口消息名（<c>RegisterWindowMessage</c>）。
    ///
    /// ★ 必须用 <c>RegisterWindowMessage</c> 而不是写死一个 <c>WM_APP+n</c>：
    /// 写死的值在不同进程/不同会话里可能撞车，而注册过的名字由系统保证
    /// **全系统一致**，跨进程广播才对得上。
    /// </summary>
    public const string UiActivateMessageName = "FileSync.Ui.Activate";

    /// <summary>本机默认管道名：<c>FileSync.Host.&lt;用户 SID&gt;</c>。</summary>
    public static string HostPipeName() => PipePrefix + "." + UserToken();

    /// <summary>
    /// Host 单实例互斥体名：<c>Local\FileSync.Host.&lt;用户 SID&gt;.Single</c>。
    ///
    /// 刻意**由管道名推导**（而不是再算一遍 SID）：锁与管道必须一一对应
    /// （「管道能建的只有一个」=「Host 只有一个」）。两处各自算 SID 迟早会漂移成
    /// 「抢到了锁但管道名属于别人」这种谁也解释不清的状态。
    /// </summary>
    public static string HostSingleInstanceMutexName() => @"Local\" + HostPipeName() + ".Single";

    /// <summary>
    /// 界面单实例互斥体名：<c>Local\FileSync.Ui.&lt;用户 SID&gt;.Single</c>。
    ///
    /// 与 Host 的互斥体分开：Host 是后台服务，界面是前台窗口，
    /// 两者可以各有一个（后台服务常驻、界面随时开关）。
    /// </summary>
    public static string UiSingleInstanceMutexName() => @"Local\FileSync.Ui." + UserToken() + ".Single";

    /// <summary>
    /// 用户身份标识：优先用 SID（Windows 上唯一），拿不到就退回用户名。
    ///
    /// 失败时**不抛异常**：身份只是用来把不同用户的实例隔开，
    /// 拿不到就退化成用户名（同一台机器上极少见，但比启动失败强）。
    /// </summary>
    private static string UserToken()
    {
        string identity;

        try
        {
            identity = OperatingSystem.IsWindows()
                ? WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName
                : Environment.UserName;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or InvalidOperationException)
        {
            identity = Environment.UserName;
        }

        // 管道名不允许 \ / : * ? " < > |，过滤掉（与历史实现同一份规则）。
        var sanitized = new string([.. identity.Where(ch => ch is not ('\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))]);

        return sanitized.Length == 0 ? "unknown" : sanitized;
    }
}
