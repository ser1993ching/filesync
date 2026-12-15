using System.Runtime.InteropServices;
using System.Text;

namespace FileSync.Platform.Windows.Native;

/// <summary>
/// 网络（重定向器）相关的原生调用。
///
/// 只放 Platform.Windows 层：架构门禁规定只有平台适配层与自绘 UI 允许 P/Invoke。
/// </summary>
internal static class NetworkNative
{
    /// <summary>
    /// 查询本地驱动器映射到的远程路径。
    ///
    /// <paramref name="driveRoot"/> 必须是盘符根（形如 <c>Z:</c>，**不带**尾部反斜杠）——
    /// 传 <c>Z:\</c> 会返回 ERROR_NOT_SUPPORTED（真机实测）。
    /// </summary>
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WNetGetConnection(
        string lpLocalName,
        StringBuilder lpRemoteName,
        ref int lpnLength);

    /// <summary>
    /// 取映射盘背后的 UNC 路径（如 <c>Z:</c> → <c>\\server\share</c>）。
    /// 不是网络映射、或调用失败时返回 null。
    /// </summary>
    internal static string? TryGetConnection(string driveRoot)
    {
        var buffer = new StringBuilder(1024);
        var length = buffer.Capacity;

        var result = WNetGetConnection(driveRoot, buffer, ref length);
        if (result != 0)
        {
            return null;
        }

        var value = buffer.ToString();

        // 只有真正的 UNC 才认：本地卷、CD-ROM 之类一律当作「没有网络映射」。
        return value.StartsWith(@"\\", StringComparison.Ordinal) ? value : null;
    }

    /// <summary>连接的持续类型：资源类型为磁盘。</summary>
    internal const int ResTypeDisk = 1;

    /// <summary>只在本登录会话内有效，不写进用户配置（凭据会话不该持久化）。</summary>
    internal const uint ConnectTemporary = 0x00000001;

    /// <summary>只读挂载（不需要写权限时用；这里不用它，但列出来免得以后误用）。</summary>
    internal const uint ConnectUpdateProfile = 0x00000008;

    /// <summary>
    /// 网络资源描述（<c>NETRESOURCE</c>）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WNetAddConnection2(
        ref NetResource netResource,
        string? password,
        string? username,
        uint flags,
        IntPtr access,
        IntPtr outBuffer,
        ref uint bufferLength);

    /// <summary>
    /// 用指定凭据为远端共享建立 SMB 会话（等价于 <c>net use \\server\share /user:...</c>）。
    ///
    /// 返回 Win32 错误码（0 = 成功），**不回显密码**。
    /// </summary>
    internal static int AddConnection(string remoteName, string? userName, string? password)
    {
        var resource = new NetResource
        {
            Scope = 0,
            Type = ResTypeDisk,
            DisplayType = 0,
            Usage = 0,
            RemoteName = remoteName,
        };

        uint bufferLength = 0;

        return WNetAddConnection2(ref resource, password, userName, ConnectTemporary, IntPtr.Zero, IntPtr.Zero, ref bufferLength);
    }
}
