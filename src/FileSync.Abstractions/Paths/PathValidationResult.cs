namespace FileSync.Abstractions.Paths;

/// <summary>
/// 单个路径片段或整条相对路径的校验结果。
/// </summary>
public readonly record struct PathValidationResult(PathValidationError Error, string? Detail = null)
{
    public bool IsValid => Error == PathValidationError.None;

    public static PathValidationResult Valid { get; } = new(PathValidationError.None);

    public static PathValidationResult Fail(PathValidationError error, string detail) => new(error, detail);
}
