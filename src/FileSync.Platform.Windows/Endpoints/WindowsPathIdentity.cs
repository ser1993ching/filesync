using FileSync.Platform.Windows.Native;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// 网络驱动器（映射盘）解析能力。
///
/// 抽成接口是为了让「这条路径是不是远端」「它背后的 UNC 是什么」这两个判定
/// 可以被确定性地测试（测试侧注入假解析器），生产实现走真实系统状态。
/// </summary>
public interface INetworkDriveResolver
{
    /// <summary>该路径是否位于一个网络驱动器（映射盘）上。</summary>
    bool IsNetworkDrive(string path);

    /// <summary>把映射盘路径解析成它背后的 UNC 路径；不是映射盘时返回 false。</summary>
    bool TryResolveUnc(string path, out string uncPath);
}

/// <summary>基于真实系统状态的解析器（驱动类型 + <c>WNetGetConnection</c>）。</summary>
public sealed class SystemNetworkDriveResolver : INetworkDriveResolver
{
    /// <summary>共享实例。</summary>
    public static readonly SystemNetworkDriveResolver Instance = new();

    /// <inheritdoc />
    public bool IsNetworkDrive(string path)
    {
        if (!WindowsPathIdentity.TryGetDriveRoot(path, out var driveRoot))
        {
            return false;
        }

        foreach (var drive in DriveInfo.GetDrives())
        {
            // DriveInfo.Name 带尾部反斜杠（"Z:\"），盘符根是 "Z:" —— 比之前必须去掉斜杠。
            var name = drive.Name.TrimEnd('\\', '/');

            if (string.Equals(name, driveRoot, StringComparison.OrdinalIgnoreCase))
            {
                // 映射盘即使当前断开，DriveType 仍然是 Network —— 这正是我们要的：
                // 「断开的映射盘」属于环境问题，不能报成「路径写错了」。
                return drive.DriveType == DriveType.Network;
            }
        }

        // 盘符根本没注册（例如 Z: 从来没被映射过）：那是配置问题，不是网络映射。
        return false;
    }

    /// <inheritdoc />
    public bool TryResolveUnc(string path, out string uncPath)
    {
        uncPath = string.Empty;

        if (!WindowsPathIdentity.TryGetDriveRoot(path, out var driveRoot))
        {
            return false;
        }

        var remote = NetworkNative.TryGetConnection(driveRoot);
        if (remote is null)
        {
            return false;
        }

        // driveRoot 形如 "Z:"，余下部分形如 "\dir\file"；拼回去就是完整 UNC。
        var remainder = path[driveRoot.Length..].TrimStart('\\', '/');
        uncPath = remainder.Length == 0 ? remote : remote + "\\" + remainder;

        return true;
    }
}

/// <summary>
/// Windows 路径身份判定：哪些路径算「远端」。
///
/// 为什么要区分 UNC 与映射盘：两者指向同一个 SMB 共享，但字面形式不同。
/// 只认 <c>\\server\share</c> 的旧判定会把映射盘当成本地卷，导致三处不一致：
/// <list type="bullet">
/// <item>能力档案按本地卷判定（远端语义丢失）；</item>
/// <item>「远端完整但为空」保护不生效（§34.2 抓到的数据破坏 bug 会从映射盘回来）；</item>
/// <item>卷身份判定把映射盘与它背后的共享当成两个卷（回收区同卷校验误判）。</item>
/// </list>
/// </summary>
public static class WindowsPathIdentity
{
    /// <summary>
    /// 是否是 UNC 路径（<c>\\server\share\…</c>）。
    ///
    /// 扩展长度前缀要单独看：<c>\\?\UNC\server\share</c> 仍然是远端，
    /// 而 <c>\\?\C:\dir</c>、<c>\\.\device</c> 是本地路径 —— 不能一律当 UNC。
    /// </summary>
    public static bool IsUnc(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return path[4..].StartsWith("UNC\\", StringComparison.OrdinalIgnoreCase);
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal);
    }

    /// <summary>取出路径的盘符根（<c>Z:\dir</c> → <c>Z:</c>）；不是盘符路径时返回 false。</summary>
    public static bool TryGetDriveRoot(string path, out string driveRoot)
    {
        driveRoot = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || path.Length < 2 || path[1] != ':' || !char.IsLetter(path[0]))
        {
            return false;
        }

        driveRoot = path[..2];

        return true;
    }

    /// <summary>该路径是否指向远端（UNC 或网络映射盘）。</summary>
    public static bool IsRemote(string path, INetworkDriveResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        if (IsUnc(path))
        {
            return true;
        }

        return resolver.IsNetworkDrive(path);
    }

    /// <summary>该路径是否指向远端（UNC 或网络映射盘）。</summary>
    public static bool IsRemote(string path) => IsRemote(path, SystemNetworkDriveResolver.Instance);

    /// <summary>把路径解析成它背后的 UNC 路径；UNC 本身原样返回。</summary>
    public static bool TryResolveUnc(string path, out string uncPath, INetworkDriveResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            // 扩展长度形式的 UNC 还原成普通形式，卷身份比较才有意义。
            uncPath = @"\\" + path[8..];
            return true;
        }

        if (IsUnc(path))
        {
            uncPath = path;
            return true;
        }

        return resolver.TryResolveUnc(path, out uncPath);
    }

    /// <summary>把路径解析成它背后的 UNC 路径；UNC 本身原样返回。</summary>
    public static bool TryResolveUnc(string path, out string uncPath) =>
        TryResolveUnc(path, out uncPath, SystemNetworkDriveResolver.Instance);

    /// <summary>
    /// 规范化路径身份：映射盘 → 它背后的 UNC，其它路径原样返回。
    /// 卷身份比较必须先过这一步，否则 <c>Z:\data</c> 与 <c>\\nas\share\data</c> 会被当成两个卷。
    /// </summary>
    public static string Canonicalize(string path, INetworkDriveResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        return TryResolveUnc(path, out var unc, resolver) ? unc : path;
    }

    /// <summary>规范化路径身份：映射盘 → 它背后的 UNC，其它路径原样返回。</summary>
    public static string Canonicalize(string path) => Canonicalize(path, SystemNetworkDriveResolver.Instance);

    /// <summary>
    /// 取 UNC 路径的共享根（<c>\\server\share\dir</c> → <c>\\server\share</c>）。
    /// 不是远端路径时返回 false。
    /// </summary>
    public static bool TryGetShareRoot(string path, out string shareRoot, INetworkDriveResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        shareRoot = string.Empty;

        if (!TryResolveUnc(path, out var unc, resolver))
        {
            return false;
        }

        var parts = unc.TrimEnd('\\', '/')[2..].Split('\\', '/');
        if (parts.Length < 2)
        {
            return false;
        }

        shareRoot = @"\\" + parts[0] + @"\" + parts[1];

        return true;
    }
}
