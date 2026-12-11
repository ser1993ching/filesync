namespace FileSync.Core.Model;

/// <summary>指纹层级。语义不得混淆：只有 Full 能证明内容相同。</summary>
public enum FingerprintKind
{
    None = 0,

    /// <summary>长度、时间、属性、文件 ID。只能快速筛选。</summary>
    Metadata,

    /// <summary>文件头尾/采样区。只能排序与减少完整哈希概率。</summary>
    Quick,

    /// <summary>完整内容 SHA-256。可用于内容等价判断与复制后校验。</summary>
    Full,
}

/// <summary>
/// 内容指纹。Metadata 与内容摘要分开存储。
/// </summary>
public sealed record ContentFingerprint
{
    public required FingerprintKind Kind { get; init; }

    /// <summary>十六进制摘要；Metadata 层为空。</summary>
    public string? Value { get; init; }

    public required long Length { get; init; }

    public DateTimeOffset ComputedAtUtc { get; init; } = DateTimeOffset.MinValue;

    /// <summary>能否证明内容相同。</summary>
    public bool ProvesContentEquality => Kind == FingerprintKind.Full && !string.IsNullOrEmpty(Value);

    public static ContentFingerprint Full(string sha256Hex, long length) => new()
    {
        Kind = FingerprintKind.Full,
        Value = sha256Hex,
        Length = length,
        ComputedAtUtc = DateTimeOffset.UtcNow,
    };

    public static ContentFingerprint Metadata(long length) => new()
    {
        Kind = FingerprintKind.Metadata,
        Length = length,
    };
}
