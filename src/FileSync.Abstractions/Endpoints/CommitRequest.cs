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
}
