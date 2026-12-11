using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 端点层错误。携带结构化分类与可选路径，便于重试策略与"缺失不等于删除"判定。
/// </summary>
public sealed class EndpointException : Exception
{
    public EndpointException(
        EndpointErrorKind kind,
        string message,
        RelativePath? path = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Path = path;
    }

    public EndpointErrorKind Kind { get; }

    public RelativePath? Path { get; }

    /// <summary>按 v3 NAS 适配层 §9，只有可恢复错误才允许重试。</summary>
    public bool IsRetryable => Kind switch
    {
        EndpointErrorKind.EndpointUnavailable => true,
        EndpointErrorKind.Timeout => true,
        EndpointErrorKind.SharingViolation => true,
        EndpointErrorKind.Locked => true,
        EndpointErrorKind.TransientIo => true,
        _ => false,
    };

    /// <summary>远端不可达时，依赖"远端缺失"的删除判定必须暂停。</summary>
    public bool IsAvailabilityLoss => Kind is EndpointErrorKind.EndpointUnavailable or EndpointErrorKind.Timeout;
}
