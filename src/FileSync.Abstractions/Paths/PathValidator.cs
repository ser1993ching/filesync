namespace FileSync.Abstractions.Paths;

/// <summary>
/// 路径片段与相对路径的校验规则。所有读写操作前必须先通过本校验（v3 NAS 适配层 §5）。
/// </summary>
public static class PathValidator
{
    /// <summary>Windows 禁止出现在文件名中的字符。</summary>
    public static ReadOnlySpan<char> InvalidNameCharacters => "<>:\"|?*";

    /// <summary>Windows 保留设备名（不区分大小写，忽略扩展名）。</summary>
    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    public const int MaxSegmentLength = 255;

    /// <summary>Windows 扩展路径前缀去掉后的最大路径长度。</summary>
    public const int MaxRelativePathLength = 32000;

    public static PathValidationResult ValidateSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return PathValidationResult.Fail(PathValidationError.Empty, "路径片段不能为空");
        }

        if (segment == "." || segment == "..")
        {
            return PathValidationResult.Fail(PathValidationError.PathTraversal, segment);
        }

        if (segment.Length > MaxSegmentLength)
        {
            return PathValidationResult.Fail(PathValidationError.SegmentTooLong, $"长度 {segment.Length}");
        }

        foreach (var c in segment)
        {
            if (c < ' ' || c == (char)0x7F)
            {
                return PathValidationResult.Fail(PathValidationError.InvalidCharacter, $"控制字符 U+{(int)c:X4}");
            }

            if (InvalidNameCharacters.Contains(c))
            {
                return PathValidationResult.Fail(PathValidationError.InvalidCharacter, $"字符 '{c}'");
            }
        }

        if (segment.EndsWith('.') || segment.EndsWith(' '))
        {
            return PathValidationResult.Fail(PathValidationError.TrailingDotOrSpace, segment);
        }

        var stem = segment;
        var dot = stem.IndexOf('.');
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        if (ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            return PathValidationResult.Fail(PathValidationError.ReservedName, stem);
        }

        return PathValidationResult.Valid;
    }

    public static PathValidationResult ValidateRelative(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return PathValidationResult.Fail(PathValidationError.Empty, "路径不能为空");
        }

        if (path.Length > MaxRelativePathLength)
        {
            return PathValidationResult.Fail(PathValidationError.PathTooLong, $"长度 {path.Length}");
        }

        var normalized = path.Replace('\\', '/');

        if (normalized.StartsWith('/'))
        {
            return PathValidationResult.Fail(PathValidationError.Rooted, path);
        }

        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            return PathValidationResult.Fail(PathValidationError.DriveQualified, path);
        }

        if (normalized.Contains('*') || normalized.Contains('?'))
        {
            return PathValidationResult.Fail(PathValidationError.InvalidWildcard, path);
        }

        if (normalized.EndsWith('/'))
        {
            return PathValidationResult.Fail(PathValidationError.InvalidCharacter, "以分隔符结尾");
        }

        var total = 0;
        foreach (var segment in normalized.Split('/'))
        {
            var result = ValidateSegment(segment);
            if (!result.IsValid)
            {
                return result;
            }

            total += segment.Length + 1;
            if (total > MaxRelativePathLength)
            {
                return PathValidationResult.Fail(PathValidationError.PathTooLong, $"长度 {total}");
            }
        }

        return PathValidationResult.Valid;
    }
}
