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
}
