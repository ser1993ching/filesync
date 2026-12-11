using FileSync.Abstractions.Paths;

namespace FileSync.Core.Model;

/// <summary>
/// 单个相对路径的三方状态：Base + A 观察 + B 观察。
/// </summary>
public sealed record PathState
{
    public required RelativePath Path { get; init; }

    public required SideObservation A { get; init; }

    public required SideObservation B { get; init; }

    public BaseEntry? Base { get; init; }

    /// <summary>冲突状态标识。</summary>
    public bool IsConflict { get; init; }

    /// <summary>端点声明的名称比较规则是否与本路径相关（例如大小写折叠冲突）。</summary>
    public bool HasNameConflict { get; init; }
}
