using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>目录项类型。</summary>
public enum EntryKind
{
    Unknown = 0,
    File,
    Directory,
    Other,
}

/// <summary>扫描或定点复核时观察到的目录项。</summary>
public sealed record DirectoryEntry
{
    public required RelativePath Path { get; init; }

    public required EntryKind Kind { get; init; }

    public required long Length { get; init; }

    public required DateTimeOffset LastWriteTimeUtc { get; init; }

    public required FileAttributes Attributes { get; init; }

    /// <summary>端点提供的文件身份（若可用且可信）。</summary>
    public string? FileId { get; init; }
}

/// <summary>定点元数据查询结果。</summary>
public sealed record FileMetadata
{
    public required RelativePath Path { get; init; }

    public required EntryKind Kind { get; init; }

    public required long Length { get; init; }

    public required DateTimeOffset LastWriteTimeUtc { get; init; }

    public required FileAttributes Attributes { get; init; }

    public string? FileId { get; init; }
}
