using FileSync.Abstractions.Endpoints;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// 端点不可用时的诊断文案。
///
/// 为什么单独成一层：CLI 的退出码表是**对外契约**（0/2/3/4/5/6），
/// 但同一个退出码背后可能是完全不同的原因，用户要靠提示分辨：
/// <list type="bullet">
/// <item>「目录不可写 / 权限不足」→ 环境或凭据问题，等环境恢复再重试；</item>
/// <item>「共享或主机不可达」→ NAS 掉线、共享名写错、凭据过期；</item>
/// <item>「路径不存在」→ 目录没建或路径写错。</item>
/// </list>
/// 原始 Win32 错误码必须出现在提示里 —— 这是现场排障的第一手证据
/// （真机实测：Samba 上「共享不存在」报 53，「共享里的目录不存在」报 3）。
/// </summary>
public static class EndpointDiagnostics
{
    /// <summary>
    /// 为端点不可用生成一句可读的诊断。
    /// </summary>
    /// <param name="root">出问题的端点路径。</param>
    /// <param name="exception">底层异常。</param>
    /// <param name="resolver">网络驱动器解析器（测试可注入）。</param>
    public static string Describe(string root, Exception exception, INetworkDriveResolver? resolver = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentNullException.ThrowIfNull(exception);

        resolver ??= SystemNetworkDriveResolver.Instance;

        var win32Error = WindowsErrorClassifier.TryGetWin32Error(exception);
        var kind = WindowsErrorClassifier.Classify(exception);

        var reason = Explain(root, kind, win32Error, resolver);
        var codeText = win32Error is { } code ? $"；Win32 错误 {code}{ErrorName(code)}" : string.Empty;

        return $"端点不可用：{root}（{reason}{codeText}；原始信息：{exception.Message}）";
    }

    private static string Explain(
        string root,
        EndpointErrorKind kind,
        int? win32Error,
        INetworkDriveResolver resolver)
    {
        // 「路径不是目录」单独说：它是最典型的一种“配置写错”，但发生在探测层，
        // 提示必须让用户知道该改配置而不是等 NAS 恢复。
        if (win32Error is 50 or 267)
        {
            return "路径不是目录（同步 root 必须是一个目录，请修正配置）";
        }

        switch (kind)
        {
            case EndpointErrorKind.AccessDenied:
                return "目录不可写或权限不足（凭据/ACL 问题，不是配置写错）";

            case EndpointErrorKind.Timeout:
                return "端点超时（网络无响应）";

            case EndpointErrorKind.EndpointUnavailable:
                return "共享或主机不可达（共享名/主机名不对、NAS 掉线或凭据失效）";

            case EndpointErrorKind.NotFound:
                return ExplainNotFound(root, win32Error, resolver);

            case EndpointErrorKind.SharingViolation:
            case EndpointErrorKind.Locked:
                return "目录被占用（文件锁/共享冲突）";

            case EndpointErrorKind.PathTooLong:
                return "路径过长";

            case EndpointErrorKind.OutOfSpace:
                return "端点所在卷空间不足";

            default:
                return "端点不可用";
        }
    }

    /// <summary>
    /// 「路径不存在」在远端有两种完全不同的成因，必须分开：
    /// 共享本身不可达（报 53）与共享可达但目录没建（报 3）。
    /// 判据是**再看一眼共享根**：共享根也访问不到，就是共享/主机的问题。
    /// </summary>
    private static string ExplainNotFound(string root, int? win32Error, INetworkDriveResolver resolver)
    {
        if (!WindowsPathIdentity.TryGetShareRoot(root, out var shareRoot, resolver))
        {
            return "路径不存在（请先创建该目录或修正配置）";
        }

        try
        {
            // 只取第一个条目：共享根可能很大，但这里只需要「能不能打开它」这个事实。
            using var enumerator = new DirectoryInfo(shareRoot).EnumerateFileSystemInfos().GetEnumerator();
            enumerator.MoveNext();

            return "路径不存在（共享可达，但该目录没有建；请先创建该目录或修正配置）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var shareError = WindowsErrorClassifier.TryGetWin32Error(ex);
            var codeText = shareError is { } code ? $"（共享根探测：Win32 错误 {code}{ErrorName(code)}）" : string.Empty;

            return $"共享或主机不可达（共享根 {shareRoot} 也访问不到{codeText}）";
        }
    }

    /// <summary>Win32 错误码的可读名字（只列诊断里用得到的）。</summary>
    private static string ErrorName(int win32Error) => win32Error switch
    {
        2 => "（ERROR_FILE_NOT_FOUND）",
        3 => "（ERROR_PATH_NOT_FOUND）",
        5 => "（ERROR_ACCESS_DENIED）",
        32 => "（ERROR_SHARING_VIOLATION）",
        33 => "（ERROR_LOCK_VIOLATION）",
        50 => "（ERROR_NOT_SUPPORTED）",
        51 => "（ERROR_REM_NOT_LIST）",
        53 => "（ERROR_BAD_NETPATH）",
        59 => "（ERROR_UNEXP_NET_ERR）",
        64 => "（ERROR_NETNAME_DELETED）",
        67 => "（ERROR_BAD_NET_NAME）",
        121 => "（ERROR_SEM_TIMEOUT）",
        267 => "（ERROR_DIRECTORY）",
        1326 => "（ERROR_LOGON_FAILURE）",
        _ => string.Empty,
    };
}
