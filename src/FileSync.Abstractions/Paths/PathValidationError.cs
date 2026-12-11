namespace FileSync.Abstractions.Paths;

/// <summary>
/// 路径校验失败原因。区分 InvalidName 与 UnsupportedName：
/// 前者表示路径本身非法，后者表示端点无法表达该名称。
/// </summary>
public enum PathValidationError
{
    None = 0,
    Empty,
    Rooted,
    DriveQualified,
    PathTraversal,
    InvalidCharacter,
    ReservedName,
    TrailingDotOrSpace,
    SegmentTooLong,
    PathTooLong,
    AlternateDataStream,
    InvalidWildcard,
}
