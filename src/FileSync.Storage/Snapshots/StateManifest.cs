namespace FileSync.Storage.Snapshots;

/// <summary>
/// 状态清单。指向当前可用的 Snapshot，是恢复流程的唯一入口。
/// </summary>
public sealed record StateManifest
{
    /// <summary>当前支持的清单结构版本。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>清单结构版本。未知版本必须拒绝写入，不得静默降级。</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>当前 Snapshot 对应的 Journal 序号。</summary>
    public long CurrentSnapshotSequence { get; init; }

    /// <summary>Snapshot 文件名（相对 snapshots 目录）。</summary>
    public string? CurrentSnapshotFile { get; init; }

    public long CurrentSnapshotLength { get; init; }

    /// <summary>Snapshot 内容的 CRC32C。</summary>
    public uint CurrentSnapshotChecksum { get; init; }

    public DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Snapshot 写入结果。
/// </summary>
public sealed record SnapshotWriteResult
{
    public required StateManifest Manifest { get; init; }

    /// <summary>临时 Snapshot 是否通过重新读取校验。</summary>
    public required bool ContentVerified { get; init; }

    /// <summary>清单文件是否通过重新读取校验后才被原子替换。</summary>
    public required bool ManifestVerified { get; init; }
}
