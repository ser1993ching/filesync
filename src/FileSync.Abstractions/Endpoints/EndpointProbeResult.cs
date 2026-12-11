namespace FileSync.Abstractions.Endpoints;

/// <summary>能力探测结果。带版本与探测时间；能力未知按保守策略处理。</summary>
public sealed record EndpointProbeResult
{
    public required bool IsReachable { get; init; }

    public required EndpointDescriptor Descriptor { get; init; }

    /// <summary>探测过程中的可恢复降级说明。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>探测到的不可支持操作。</summary>
    public IReadOnlyList<string> UnsupportedOperations { get; init; } = [];

    public DateTimeOffset ProbedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public int CapabilityVersion { get; init; } = 1;
}
