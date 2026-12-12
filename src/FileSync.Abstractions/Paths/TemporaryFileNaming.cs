namespace FileSync.Abstractions.Paths;

/// <summary>
/// 临时文件命名约定。
///
/// 临时文件必须放在目标同目录（保证同卷改名原子），因此它会出现在目录枚举结果里。
/// 扫描器据此把临时文件与用户文件区分开，回收区清理也据此判断归属
/// （v3 文件操作事务与崩溃恢复 §6 临时文件清理规则：禁止启动时无条件删除所有临时文件）。
///
/// 命名格式：`.{目标名}.filesync-tmp.{操作标识}`
/// 操作标识为 OperationId，用于在崩溃后判定临时文件的归属。
/// 目标名过长时按单级名称上限截断；临时文件与目标之间的完整映射由 journal 记录，
/// 不依赖文件名反推。
/// </summary>
public static class TemporaryFileNaming
{
    /// <summary>临时文件标记片段。</summary>
    public const string Marker = ".filesync-tmp.";

    /// <summary>临时文件名前缀（点开头，避免与用户文件混淆）。</summary>
    public const string Prefix = ".";

    /// <summary>单级名称长度上限。</summary>
    public const int MaxNameLength = PathValidator.MaxSegmentLength;

    /// <summary>构造临时文件名。</summary>
    public static string Create(string targetName, string operationId)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetName);
        ArgumentException.ThrowIfNullOrEmpty(operationId);

        var validation = PathValidator.ValidateSegment(operationId);
        if (!validation.IsValid)
        {
            throw new ArgumentException($"非法操作标识 '{operationId}': {validation.Error}", nameof(operationId));
        }

        // 操作标识会直接落进文件名，不能含路径分隔符或标记片段。
        if (operationId.Contains('/')
            || operationId.Contains('\\')
            || operationId.Contains(Marker, StringComparison.Ordinal))
        {
            throw new ArgumentException($"非法操作标识 '{operationId}'。", nameof(operationId));
        }

        // 临时文件名与目标名共享单级名称上限，超长时截断目标名部分。
        var budget = MaxNameLength - Prefix.Length - Marker.Length - operationId.Length;
        if (budget < 1)
        {
            throw new ArgumentException("操作标识过长，无法构造临时文件名。", nameof(operationId));
        }

        var stem = targetName.Length > budget ? targetName[..budget] : targetName;
        return $"{Prefix}{stem}{Marker}{operationId}";
    }

    /// <summary>构造与目标同目录的临时文件路径。</summary>
    public static RelativePath CreatePath(RelativePath targetPath, string operationId) =>
        targetPath.Parent.Combine(Create(targetPath.Name, operationId));

    /// <summary>是否是本工具创建的临时文件名。</summary>
    public static bool IsTemporaryFileName(string? fileName) => TryParse(fileName, out _, out _);

    /// <summary>
    /// 解析临时文件名，取出它对应的目标名与操作标识。
    /// 不是临时文件时返回 false。
    /// </summary>
    public static bool TryParse(string? fileName, out string targetName, out string operationId)
    {
        targetName = string.Empty;
        operationId = string.Empty;

        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        // 取最后一个标记：目标名本身可能含有标记片段。
        var markerIndex = fileName.LastIndexOf(Marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return false;
        }

        var prefix = fileName[..markerIndex];
        if (prefix.Length <= Prefix.Length || !prefix.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        targetName = prefix[Prefix.Length..];
        operationId = fileName[(markerIndex + Marker.Length)..];

        return operationId.Length > 0;
    }
}
