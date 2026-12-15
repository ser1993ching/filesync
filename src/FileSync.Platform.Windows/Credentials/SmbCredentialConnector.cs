using FileSync.Platform.Windows.Native;

namespace FileSync.Platform.Windows.Credentials;

/// <summary>
/// SMB 会话建立的结果。
///
/// **本类型与它的所有消息都不含密钥** —— 这是硬约束：
/// 凭据失败是最容易被顺手打进日志的地方（「连不上，用户名是 xxx，密码是 yyy」）。
/// </summary>
public sealed record SmbConnectResult
{
    /// <summary>是否成功建立会话。</summary>
    public required bool Connected { get; init; }

    /// <summary>Win32 错误码（0 = 成功）。</summary>
    public required int Win32Error { get; init; }

    /// <summary>可读说明（不含密钥）。</summary>
    public required string Message { get; init; }

    /// <summary>是否属于「凭据本身不对」（用户名/密码错或已过期）。</summary>
    public bool IsCredentialRejected =>
        Win32Error is SmbCredentialConnector.ErrorLogonFailure or SmbCredentialConnector.ErrorInvalidPassword;

    /// <summary>是否属于「该服务器已有会话、用不了这个凭据」。</summary>
    public bool IsSessionConflict => Win32Error == SmbCredentialConnector.ErrorNoLogonServers;
}

/// <summary>
/// 用 Windows 凭据管理器里的凭据为远端 SMB 共享**建立会话**。
///
/// 为什么必须显式建会话：访问 <c>\\server\share</c> 时，重定向器默认用**当前登录用户**的凭据
/// （或凭据管理器里的同名条目）。当 NAS 要求的是**另一个账号**时，不显式建会话就等于
/// 「用错了身份」，表现出来的错误是莫名其妙的「拒绝访问」或「共享名不对」。
/// 显式建会话（<c>net use</c> 的同一套原语）才能让后续的文件访问**用指定凭据**。
///
/// 几条刻意的选择：
/// <list type="bullet">
/// <item><b>密钥只在这一层出现</b>，且**绝不进消息、绝不进日志</b>；</item>
/// <item><b>会话只在本登录会话内有效</b>（<c>CONNECT_TEMPORARY</c>），不写进用户配置 ——
/// 凭据会话不该被持久化到「网络连接」列表里；</item>
/// <item><b>不抛异常，返回结果对象</b>：连不上是环境问题，不是程序 bug；</item>
/// <item><b>已有会话（1219）单独成一类</b>：那不是「凭据错」，处置完全不同（见消息文本）。</item>
/// </list>
/// </summary>
public static class SmbCredentialConnector
{
    /// <summary>ERROR_LOGON_FAILURE：用户名或密码不对。</summary>
    public const int ErrorLogonFailure = 1326;

    /// <summary>ERROR_INVALID_PASSWORD：密码不对。</summary>
    public const int ErrorInvalidPassword = 86;

    /// <summary>
    /// 1219：同一用户不能对同一服务器使用两个不同的用户名连接。
    /// 名字是历史遗留（"No Logon Servers"），实际含义是「这个服务器已经有一个会话了」。
    /// </summary>
    public const int ErrorNoLogonServers = 1219;

    /// <summary>ERROR_ALREADY_ASSIGNED：本地名已被占用（映射盘场景）。</summary>
    public const int ErrorAlreadyAssigned = 85;

    /// <summary>ERROR_BAD_NETPATH：网络路径不可达。</summary>
    public const int ErrorBadNetPath = 53;

    /// <summary>ERROR_NETNAME_DELETED：网络名已不可用（NAS 掉线）。</summary>
    public const int ErrorNetNameDeleted = 64;

    /// <summary>
    /// 用给定凭据为远端共享建立会话。
    /// </summary>
    /// <param name="remoteName">远端名（形如 <c>\\server\share</c>）。</param>
    /// <param name="credential">凭据（密钥只在本方法内被使用）。</param>
    public static SmbConnectResult Connect(string remoteName, StoredCredential credential)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteName);
        ArgumentNullException.ThrowIfNull(credential);

        var error = NetworkNative.AddConnection(remoteName, credential.UserName, credential.Secret);

        return error == 0
            ? new SmbConnectResult
            {
                Connected = true,
                Win32Error = 0,
                Message = $"已用凭据「{credential.UserName}」建立到 {remoteName} 的会话。",
            }
            : new SmbConnectResult
            {
                Connected = false,
                Win32Error = error,
                Message = DescribeFailure(error, remoteName, credential.UserName),
            };
    }

    /// <summary>
    /// 把 Win32 错误码翻成一句能指使行动的话（**不含密钥**）。
    ///
    /// 公开成纯函数是为了能对 1326 / 86 / 1219 这几条分类直接上单测 ——
    /// 它们不能在真机上随时复现（真机现在报的是 1219：同一台 NAS 已有会话）。
    /// </summary>
    public static string DescribeFailure(int error, string remoteName, string userName) => error switch
    {
        ErrorLogonFailure =>
            $"凭据无效或已过期：用户「{userName}」在 {remoteName} 上认证失败"
            + $"（Win32 错误 {error}，ERROR_LOGON_FAILURE）—— 请重新设置该凭据（用户名或密码不对/已过期）",

        ErrorInvalidPassword =>
            $"凭据无效或已过期：用户「{userName}」在 {remoteName} 上的密码被拒绝"
            + $"（Win32 错误 {error}，ERROR_INVALID_PASSWORD）—— 请重新设置该凭据",

        ErrorNoLogonServers =>
            $"{remoteName} 已经有一个会话（本机不允许对同一服务器同时用两个用户名）"
            + $"（Win32 错误 {error}）—— 先断开既有会话，或改用既有会话的凭据",

        ErrorAlreadyAssigned =>
            $"{remoteName} 的本地名已被占用（Win32 错误 {error}，ERROR_ALREADY_ASSIGNED）",

        ErrorBadNetPath =>
            $"{remoteName} 不可达（Win32 错误 {error}，ERROR_BAD_NETPATH）—— NAS 掉线或共享名写错",

        ErrorNetNameDeleted =>
            $"{remoteName} 的网络名已不可用（Win32 错误 {error}，ERROR_NETNAME_DELETED）—— NAS 掉线",

        _ =>
            $"用凭据连接 {remoteName} 失败（Win32 错误 {error}）",
    };
}
