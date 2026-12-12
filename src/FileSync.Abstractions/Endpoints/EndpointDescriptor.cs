namespace FileSync.Abstractions.Endpoints;

/// <summary>路径比较规则。禁止全局一律使用 OrdinalIgnoreCase。</summary>
/// <param name="IsCaseSensitive">名称比较是否区分大小写。</param>
/// <param name="MaxNameLength">单级名称最大长度。</param>
/// <param name="MaxPathLength">整条路径最大长度。</param>
/// <param name="InvalidNameCharacters">端点不允许的名称字符。</param>
/// <param name="ReservedNames">端点保留名称。</param>
/// <param name="SupportsAlternateDataStreams">是否支持 NTFS 备用数据流。</param>
public sealed record PathComparisonRules(
    bool IsCaseSensitive,
    int MaxNameLength,
    int MaxPathLength,
    IReadOnlyList<char> InvalidNameCharacters,
    IReadOnlyList<string> ReservedNames,
    bool SupportsAlternateDataStreams)
{
    public static PathComparisonRules WindowsNtfs { get; } = new(
        IsCaseSensitive: false,
        MaxNameLength: 255,
        MaxPathLength: 32000,
        InvalidNameCharacters: PathList.WindowsInvalid,
        ReservedNames: PathList.WindowsReserved,
        SupportsAlternateDataStreams: true);
}

/// <summary>时间戳精度与时区语义。</summary>
/// <param name="Precision">时间戳精度。</param>
/// <param name="IsUtc">时间戳是否为 UTC。</param>
/// <param name="SupportsChangeTime">是否提供最后访问/更改时间等额外时间戳。</param>
public sealed record TimestampSemantics(TimestampPrecision Precision, bool IsUtc, bool SupportsChangeTime);

public enum TimestampPrecision
{
    Unknown = 0,
    OneSecond,
    TwoSecond,
    Millisecond,
    Microsecond,
    Nanosecond,
}

/// <summary>文件身份语义。用于重命名识别，不得跨范围假设稳定。</summary>
/// <param name="IsStable">端点生命周期内是否稳定。</param>
/// <param name="Scope">稳定范围（卷、共享、端点）。</param>
/// <param name="SurvivesRestart">重启后是否仍然有效。</param>
public sealed record FileIdentitySemantics(bool IsStable, string Scope, bool SurvivesRestart);

/// <summary>原子性与持久性能力。</summary>
/// <param name="AtomicCreate">原子创建（不覆盖）是否可用。</param>
/// <param name="SameDirectoryRename">同目录重命名是否原子。</param>
/// <param name="AtomicReplace">原子替换是否可用。</param>
/// <param name="DurableFlush">Flush 是否提供服务端持久化保证。</param>
/// <param name="FileLocking">文件锁语义是否可用。</param>
public sealed record DurabilitySemantics(
    bool AtomicCreate,
    bool SameDirectoryRename,
    bool AtomicReplace,
    bool DurableFlush,
    bool FileLocking);

/// <summary>
/// 端点描述符（v3 NAS 适配层 §4）。同时保存用户输入根路径与规范化根路径。
/// </summary>
public sealed record EndpointDescriptor
{
    public required string EndpointId { get; init; }

    public required EndpointKind Kind { get; init; }

    /// <summary>用户输入的原始根路径。</summary>
    public required string OriginalRootPath { get; init; }

    /// <summary>规范化后的根路径（用于比较与去重）。</summary>
    public required string CanonicalRootPath { get; init; }

    /// <summary>文件系统类型（NTFS、SMB2/3 等）。</summary>
    public string FileSystemType { get; init; } = "Unknown";

    /// <summary>服务器标识（UNC 时为服务器名，本地时为卷标识）。</summary>
    public string ServerIdentity { get; init; } = string.Empty;

    /// <summary>根目录身份（卷序列号、共享 ID 等），用于跳过子树的信任判定。</summary>
    public string RootIdentity { get; init; } = string.Empty;

    /// <summary>
    /// 任务数据目录（绝对路径）。回收区位于其下（<c>&lt;state&gt;/recycle</c>）。
    ///
    /// 必须与同步 root 不重叠（F15，见 <see cref="Paths.StateRootGuard"/>），
    /// 否则内部状态会被当成用户数据同步。未配置时为空字符串：端点不具备回收语义。
    /// </summary>
    public string StateRootPath { get; init; } = string.Empty;

    public PathComparisonRules Comparison { get; init; } = PathComparisonRules.WindowsNtfs;

    public TimestampSemantics Timestamps { get; init; } = new(TimestampPrecision.Unknown, true, false);

    public FileIdentitySemantics FileIdentity { get; init; } = new(false, "Unknown", false);

    public DurabilitySemantics Durability { get; init; } = new(false, false, false, false, false);

    public EndpointCapabilities Capabilities { get; init; } = EndpointCapabilities.None;

    /// <summary>可用空间字节数；未知为 null。</summary>
    public long? AvailableBytes { get; init; }

    /// <summary>能力档案版本，用于判断能力档案是否过期。</summary>
    public int CapabilityVersion { get; init; } = 1;

    /// <summary>能力探测时间（UTC）。</summary>
    public DateTimeOffset ProbedAt { get; init; } = DateTimeOffset.MinValue;
}

internal static class PathList
{
    public static readonly char[] WindowsInvalid = ['<', '>', ':', '"', '|', '?', '*'];

    public static readonly string[] WindowsReserved =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];
}
