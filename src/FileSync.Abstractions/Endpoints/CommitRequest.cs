using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>提交请求：把临时文件原子地转正为正式文件。</summary>
public sealed record CommitRequest
{
    /// <summary>临时文件路径（与目标同目录）。</summary>
    public required RelativePath TemporaryPath { get; init; }

    /// <summary>正式文件路径。</summary>
    public required RelativePath TargetPath { get; init; }

    /// <summary>覆盖已存在文件时，期望被替换目标的旧版本标识（用于提交前复核）。</summary>
    public string? ExpectedExistingFileId { get; init; }

    /// <summary>
    /// 旧版本的回收位置（**回收区命名空间**）。目标端不支持原子替换时，旧版本必须先移到这里再提交新版本，
    /// 否则旧版本会被覆盖丢失（见 docs/experiments/08-commit-and-recovery.md 结论 1）。
    /// </summary>
    public RecyclePath? RecyclePath { get; init; }

    public required long ExpectedLength { get; init; }

    /// <summary>期望的完整内容摘要（SHA-256 十六进制），提交前必须复核。</summary>
    public required string ExpectedFullHash { get; init; }
}

/// <summary>提交结果。</summary>
public sealed record CommitResult
{
    public required bool Succeeded { get; init; }

    /// <summary>提交后文件的身份标识。</summary>
    public string? FileId { get; init; }

    public required DateTimeOffset CommittedAtUtc { get; init; }

    /// <summary>是否使用了原子替换语义。</summary>
    public required bool UsedAtomicReplace { get; init; }

    /// <summary>
    /// 失败时的结构化原因。提交失败必须给出分类，不得只回一个 false。
    /// </summary>
    public EndpointErrorKind? ErrorKind { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>提交失败时是否已把旧版本从回收区搬回正式路径（不留空目标）。</summary>
    public bool RestoredOldVersion { get; init; }

    public bool Failed => ErrorKind is not null;
}
