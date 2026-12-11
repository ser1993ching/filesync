using FileSync.Abstractions.Endpoints;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// 单项能力探测结论。证据必须是可复现的观察值，不接受"应该可以"这类推断。
/// </summary>
public sealed record CapabilityFinding
{
    /// <summary>能力名称。</summary>
    public required string Name { get; init; }

    /// <summary>探测结果：支持 / 不支持 / 部分支持。</summary>
    public required CapabilitySupport Support { get; init; }

    /// <summary>可复现的观察证据。</summary>
    public required string Evidence { get; init; }

    /// <summary>对实现的影响与降级要求。</summary>
    public required string Conclusion { get; init; }
}

/// <summary>能力支持程度。</summary>
public enum CapabilitySupport
{
    Unsupported = 0,
    Supported,
    Partial,
    Inconclusive,
}

/// <summary>
/// 端点能力探测报告。能力未知按保守策略处理。
/// </summary>
public sealed record EndpointCapabilityReport
{
    public required string ProbeRoot { get; init; }

    public required string VolumeRoot { get; init; }

    public required string VolumeName { get; init; }

    public required uint VolumeSerialNumber { get; init; }

    public required string FileSystemType { get; init; }

    /// <summary>端点类型。本地与 SMB 的结论不得互相外推。</summary>
    public required EndpointKind Kind { get; init; }

    public required IReadOnlyList<CapabilityFinding> Findings { get; init; }

    /// <summary>由探测结论推导出的端点能力标志。</summary>
    public required EndpointCapabilities Capabilities { get; init; }

    /// <summary>无法通过静态探测证明、必须另行验证的事项。</summary>
    public required IReadOnlyList<string> Unproven { get; init; }

    public required DateTimeOffset ProbedAtUtc { get; init; }

    public CapabilityFinding? Find(string name) =>
        Findings.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
}
