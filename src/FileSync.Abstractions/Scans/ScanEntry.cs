using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Scans;

/// <summary>
/// 扫描观察条目。
///
/// 扫描结果必须流式落盘，条目不得在内存里累积全量
/// （v3 低内存存储与扫描架构 §1「禁止一次性递归枚举整棵目录树并构造全量 List/Dictionary」、
/// §3「扫描结果以小批次写入磁盘临时索引」）。
///
/// 放在 Abstractions 层的原因：平台适配层（枚举、元数据）与引擎层（扫描、判定）都要用它，
/// 而两者是同层兄弟，无法互相引用。
/// </summary>
public sealed record ScanEntry
{
    /// <summary>端点内相对路径。</summary>
    public required RelativePath Path { get; init; }

    /// <summary>条目类型。</summary>
    public required EntryKind Kind { get; init; }

    /// <summary>文件长度（字节）；目录为 0。</summary>
    public required long Length { get; init; }

    /// <summary>最后写入时间（UTC）。</summary>
    public required DateTimeOffset LastWriteTimeUtc { get; init; }

    /// <summary>文件属性。</summary>
    public required FileAttributes Attributes { get; init; }

    /// <summary>端点文件身份（若可用且可信）。</summary>
    public string? FileId { get; init; }

    /// <summary>
    /// 完整内容摘要（SHA-256 十六进制）。未计算时为 null。
    /// 只有完整指纹才能证明内容相同（v3 同步引擎 §4）。
    /// </summary>
    public string? FullHash { get; init; }

    /// <summary>
    /// 是否是墓碑（已确认删除的基线记录）。
    /// 只可能出现在 Base 索引里；扫描索引永远不带墓碑。
    /// </summary>
    public bool IsTombstone { get; init; }

    /// <summary>
    /// 该路径是否**被排除规则排除**（扫描层生效）。
    ///
    /// 它的含义是「这个路径用户主动不看」：
    /// 目录条目被排除时，它下面的内容**没有被枚举**（没有观察就没有摘要）。
    /// 但它仍然要写进索引 —— 否则判定层会以为「这个路径不存在了」，
    /// 而「不存在」会变成删除结论（排除绝不能变成删除）。
    /// </summary>
    public bool IsExcluded { get; init; }

    /// <summary>最近一次成功提交该路径的 OperationId（只可能出现在 Base 索引里）。</summary>
    public string? LastOperationId { get; init; }

    /// <summary>是否是目录。</summary>
    public bool IsDirectory => Kind == EntryKind.Directory;

    /// <summary>是否携带可证明内容相同的完整指纹。</summary>
    public bool HasFullHash => !string.IsNullOrEmpty(FullHash);

    /// <summary>从端点枚举结果转换（不携带摘要）。</summary>
    public static ScanEntry FromDirectoryEntry(DirectoryEntry entry) => new()
    {
        Path = entry.Path,
        Kind = entry.Kind,
        Length = entry.Length,
        LastWriteTimeUtc = entry.LastWriteTimeUtc,
        Attributes = entry.Attributes,
        FileId = entry.FileId,
    };
}
