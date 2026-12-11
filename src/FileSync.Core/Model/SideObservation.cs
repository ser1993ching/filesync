using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Tasks;

namespace FileSync.Core.Model;

/// <summary>
/// 单侧（端点）的观察结果。"未扫描到"不得直接写成"不存在"，必须带可信度。
/// </summary>
public sealed record SideObservation
{
    public required ObservationConfidence Confidence { get; init; }

    public bool Exists { get; init; }

    public long Length { get; init; }

    public DateTimeOffset LastWriteTimeUtc { get; init; } = DateTimeOffset.MinValue;

    /// <summary>端点文件身份（若可用且可信）。</summary>
    public string? FileId { get; init; }

    public ContentFingerprint? Fingerprint { get; init; }

    public EntryKind Kind { get; init; } = EntryKind.File;

    /// <summary>该侧本轮是否可信到可以据此判定缺失。</summary>
    public bool CanProveAbsence => Confidence == ObservationConfidence.Complete;

    public static SideObservation Missing(ObservationConfidence confidence) => new()
    {
        Confidence = confidence,
        Exists = false,
    };
}
