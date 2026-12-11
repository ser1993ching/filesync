namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 端点错误的结构化分类。不得把所有异常都压成"文件不存在"（v3 NAS 适配层 §3）。
/// </summary>
public enum EndpointErrorKind
{
    Unknown = 0,
    NotFound,
    AccessDenied,
    EndpointUnavailable,
    Timeout,
    SharingViolation,
    Locked,
    InvalidName,
    PathTooLong,
    OutOfSpace,
    UnsupportedCapability,
    TransientIo,
    PermanentIo,
    IncompleteEnumeration,
}
