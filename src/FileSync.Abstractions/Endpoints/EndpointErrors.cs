using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 异常到端点错误分类的统一入口。
///
/// 分层原则：Windows 特有的 Win32 错误码映射留在平台层
/// （<c>WindowsErrorClassifier</c>），本文件只处理与平台无关的托管异常，
/// 供引擎层在没有平台依赖的情况下也能得到结构化分类。
///
/// 核心约束：端点故障不得压成「文件不存在」（v3 NAS 适配层 §7、阶段 0 实验五）。
/// </summary>
public static class EndpointErrors
{
    /// <summary>把任意异常归类为端点错误类别。</summary>
    public static EndpointErrorKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            EndpointException endpoint => endpoint.Kind,
            FileNotFoundException => EndpointErrorKind.NotFound,
            DirectoryNotFoundException => EndpointErrorKind.NotFound,
            UnauthorizedAccessException => EndpointErrorKind.AccessDenied,
            PathTooLongException => EndpointErrorKind.PathTooLong,
            IOException => EndpointErrorKind.TransientIo,
            _ => EndpointErrorKind.Unknown,
        };
    }

    /// <summary>把异常包装成结构化的端点异常。</summary>
    public static EndpointException Wrap(Exception exception, RelativePath? path = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is EndpointException endpoint)
        {
            return endpoint;
        }

        return new EndpointException(Classify(exception), exception.Message, path, exception);
    }

    /// <summary>
    /// 该错误是否意味着「端点整体不可用」。
    /// 端点不可用时，依赖「远端缺失」的删除判定必须暂停，
    /// 绝不能把远端当成空目录（阶段 0 实验五：UNC 断线时报 Win32 53 而不是 2/3）。
    /// </summary>
    public static bool IsAvailabilityLoss(EndpointErrorKind kind) =>
        kind is EndpointErrorKind.EndpointUnavailable or EndpointErrorKind.Timeout;

    /// <summary>
    /// 该错误是否只影响单个路径，可以跳过该子树继续扫描其余部分。
    /// </summary>
    public static bool IsPathLocal(EndpointErrorKind kind) =>
        kind is EndpointErrorKind.NotFound
            or EndpointErrorKind.AccessDenied
            or EndpointErrorKind.SharingViolation
            or EndpointErrorKind.Locked
            or EndpointErrorKind.InvalidName
            or EndpointErrorKind.PathTooLong
            or EndpointErrorKind.TransientIo
            or EndpointErrorKind.PermanentIo;
}
