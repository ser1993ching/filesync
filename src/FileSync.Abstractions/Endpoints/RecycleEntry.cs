namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 回收区中的一个条目（文件，或代表空目录的占位目录）。
///
/// 保留策略（容量 + 保留天数）只依据本快照判断，不做递归遍历。
/// </summary>
public sealed record RecycleEntry
{
    /// <summary>回收区内的路径（相对回收根）。</summary>
    public required RecyclePath Path { get; init; }

    /// <summary>条目类型：文件，或代表空目录的占位目录。</summary>
    public required EntryKind Kind { get; init; }

    /// <summary>文件长度（字节）；目录为 0。</summary>
    public required long Length { get; init; }

    /// <summary>进入回收区的时间。</summary>
    public required DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>产生该条目的操作编号。</summary>
    public required string OperationId { get; init; }
}
