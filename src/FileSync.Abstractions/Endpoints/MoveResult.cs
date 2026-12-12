namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 移动（改名）结果。失败必须给出结构化分类，不得只回一个 false。
/// </summary>
public sealed record MoveResult
{
    public required bool Succeeded { get; init; }

    /// <summary>是否使用了原子替换语义。</summary>
    public required bool UsedAtomicReplace { get; init; }

    /// <summary>失败时的结构化原因。</summary>
    public EndpointErrorKind? ErrorKind { get; init; }

    public string? ErrorMessage { get; init; }

    public bool Failed => ErrorKind is not null;
}
