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
    /// <summary>
    /// 把任意异常归类为端点错误类别。
    ///
    /// 判定顺序不能按「由宽到窄」写反：<see cref="FileNotFoundException"/> 与
    /// <see cref="DirectoryNotFoundException"/> 都是 <see cref="IOException"/> 的子类，
    /// 放在 <c>IOException</c> 之后永远匹配不到 —— 「文件不存在」会被误判成 io 错误，
    /// 进而把「子树消失」当成「端点暂时不可用」，让整轮扫描因为一个消失的文件而中断。
    /// 因此派生类必须排在基类之前。
    /// </summary>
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
    /// 该错误是否意味着「端点整体不可用」（或至少「这一轮的观察已经不可信」）。
    /// 端点不可用时，依赖「远端缺失」的删除判定必须暂停，
    /// 绝不能把远端当成空目录（阶段 0 实验五：UNC 断线时报 Win32 53 而不是 2/3）。
    ///
    /// <see cref="EndpointErrorKind.TransientIo"/> 也归到这一类：托管的 <see cref="IOException"/>
    /// 分不出「这一个目录读不动」与「链路断了」，而两者在安全侧的处置完全一致 ——
    /// 继续扫下去就会用「读不到的子树」冒充「空的子树」，进而把它当成删除候选。
    /// 所以它必须中断本轮扫描、保留断点，而不是跳过该子树后上报「不完整但扫完了」。
    /// 真正路径局部的失败（权限、名称非法、路径过长、文件被占用）各有独立的错误类别，
    /// 不受这条影响。
    /// </summary>
    public static bool IsAvailabilityLoss(EndpointErrorKind kind) =>
        kind is EndpointErrorKind.EndpointUnavailable
            or EndpointErrorKind.Timeout
            or EndpointErrorKind.TransientIo;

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
