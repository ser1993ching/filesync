using FileSync.Abstractions.Endpoints;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// Win32 错误码 → 端点错误分类。
///
/// 映射依据来自阶段 0 实验五（docs/experiments/05-smb-fault-injection.md）的实测：
/// 断线、权限收回、凭据失效分别表现为 53/59、5、1326，绝不能与 2/3（文件/路径不存在）混为一谈。
///
/// 最重要的一条：UNC 路径上的 ERROR_BAD_NETPATH(53) 表示"服务端不可达"而不是"路径不存在"。
/// 把它判成 NotFound 会让远端被误当成空目录，从而触发批量删除。
/// </summary>
public static class WindowsErrorClassifier
{
    /// <summary>把 Win32 错误码映射成端点错误分类。</summary>
    public static EndpointErrorKind Classify(int win32Error) => win32Error switch
    {
        // 文件确实不存在。
        2 => EndpointErrorKind.NotFound,          // ERROR_FILE_NOT_FOUND
        3 => EndpointErrorKind.NotFound,          // ERROR_PATH_NOT_FOUND

        // 权限与认证。都不是可重试错误（NAS 适配层 §9）。
        5 => EndpointErrorKind.AccessDenied,      // ERROR_ACCESS_DENIED
        1326 => EndpointErrorKind.AccessDenied,   // ERROR_LOGON_FAILURE

        // 占用。
        32 => EndpointErrorKind.SharingViolation, // ERROR_SHARING_VIOLATION
        33 => EndpointErrorKind.Locked,           // ERROR_LOCK_VIOLATION

        // 服务端不可达。UNC 上的 53 绝不能当成"路径不存在"。
        51 => EndpointErrorKind.EndpointUnavailable, // ERROR_REM_NOT_LIST
        53 => EndpointErrorKind.EndpointUnavailable, // ERROR_BAD_NETPATH
        59 => EndpointErrorKind.EndpointUnavailable, // ERROR_UNEXP_NET_ERR
        64 => EndpointErrorKind.EndpointUnavailable, // ERROR_NETNAME_DELETED
        67 => EndpointErrorKind.EndpointUnavailable, // ERROR_BAD_NET_NAME
        71 => EndpointErrorKind.EndpointUnavailable, // ERROR_REQ_NOT_ACCEP
        121 => EndpointErrorKind.Timeout,             // ERROR_SEM_TIMEOUT
        10053 => EndpointErrorKind.EndpointUnavailable, // WSAECONNABORTED
        10054 => EndpointErrorKind.EndpointUnavailable, // WSAECONNRESET
        10060 => EndpointErrorKind.Timeout,             // WSAETIMEDOUT
        10061 => EndpointErrorKind.EndpointUnavailable, // WSAECONNREFUSED

        // 名称与路径。
        87 => EndpointErrorKind.PermanentIo,        // ERROR_INVALID_PARAMETER
        123 => EndpointErrorKind.InvalidName,        // ERROR_INVALID_NAME
        206 => EndpointErrorKind.PathTooLong,        // ERROR_FILENAME_EXCED_RANGE
        1117 => EndpointErrorKind.InvalidName,       // ERROR_DIRECTORY

        // 目标已存在：降级协议下不得覆盖他人文件，按永久性冲突处理。
        80 => EndpointErrorKind.PermanentIo,         // ERROR_FILE_EXISTS
        183 => EndpointErrorKind.PermanentIo,        // ERROR_ALREADY_EXISTS

        // 容量与磁盘。
        112 => EndpointErrorKind.OutOfSpace,         // ERROR_DISK_FULL

        // 其它 I/O。
        995 => EndpointErrorKind.TransientIo,        // ERROR_OPERATION_ABORTED
        145 => EndpointErrorKind.PermanentIo,        // ERROR_DIR_NOT_EMPTY

        _ => EndpointErrorKind.Unknown,
    };

    /// <summary>从异常中提取 Win32 错误码；非 Win32 异常返回 null。</summary>
    public static int? TryGetWin32Error(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var hresult = exception.HResult;
        return hresult == 0 ? null : hresult & 0xFFFF;
    }

    /// <summary>把异常分类成端点错误。无法识别时归为 Unknown，按不可重试处理。</summary>
    public static EndpointErrorKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return TryGetWin32Error(exception) is { } code
            ? Classify(code)
            : EndpointErrorKind.Unknown;
    }

    /// <summary>
    /// 该错误是否意味着"端点不可达"。此期间必须暂停依赖远端缺失的判定与删除动作。
    /// </summary>
    public static bool IsAvailabilityLoss(int win32Error) =>
        Classify(win32Error) is EndpointErrorKind.EndpointUnavailable or EndpointErrorKind.Timeout;
}
