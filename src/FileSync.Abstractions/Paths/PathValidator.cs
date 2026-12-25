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

        return ValidateSegmentCore(segment.AsSpan());
    }

    /// <summary>
    /// 校验一个路径片段（不分配）。
    ///
    /// ### 为什么不分配（2026-12-25 内存优化）
    ///
    /// 这条校验在**每个被扫描 / 被解码的路径**上都会跑一遍：
    /// 一次三方判定要解码三路索引（A、B、Base），每路每条记录一次。
    /// 1 万条目的任务 = 约 3.6 万次调用。
    /// 原实现为了逐段校验而 <c>Split('/')</c>，
    /// 于是每个路径都要额外分配「一个 string[] + 每段一个 string」——
    /// 实测占掉了判定阶段约 **1/3 的瞬时分配**，
    /// 而这些垃圾在「每次 sync --run 起一个新进程」的产品路径里来不及回收，
    /// 直接变成进程工作集峰值（实测 12,101 条目的任务峰值 108 MB）。
    ///
    /// 现在改成在原字符串上按分隔符扫描，语义完全一致，零分配。
    /// </summary>
    private static PathValidationResult ValidateSegmentCore(ReadOnlySpan<char> segment)
    {
        if (segment.Length == 0)
        {
            return PathValidationResult.Fail(PathValidationError.Empty, "路径片段不能为空");
        }

        if (segment.SequenceEqual(".".AsSpan()) || segment.SequenceEqual("..".AsSpan()))
        {
            return PathValidationResult.Fail(PathValidationError.PathTraversal, segment.ToString());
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

        if (segment[^1] == '.' || segment[^1] == ' ')
        {
            return PathValidationResult.Fail(PathValidationError.TrailingDotOrSpace, segment.ToString());
        }

        var dot = segment.IndexOf('.');
        var stem = dot >= 0 ? segment[..dot] : segment;

        foreach (var reserved in ReservedDeviceNames)
        {
            if (MemoryExtensions.Equals(reserved.AsSpan(), stem, StringComparison.OrdinalIgnoreCase))
            {
                return PathValidationResult.Fail(PathValidationError.ReservedName, stem.ToString());
            }
        }

        return PathValidationResult.Valid;
    }

    /// <summary>
    /// 校验一条相对路径（不分配）。
    ///
    /// ### 口径（与旧实现逐条对齐，勿随意改动）
    ///
    /// 1. 空 → Empty；
    /// 2. 长度超限 → PathTooLong；
    /// 3. 以分隔符开头（'/' 或 '\\'）→ Rooted；
    /// 4. 第二位是 ':' → DriveQualified；
    /// 5. 含 '*' 或 '?' → InvalidWildcard；
    /// 6. 以分隔符结尾 → InvalidCharacter；
    /// 7. 逐段校验（空段、'.' / '..'、超长、控制字符、非法字符、结尾点或空格、保留设备名）；
    /// 8. 累计长度超限 → PathTooLong。
    ///
    /// 旧实现先 <c>Replace('\\', '/')</c> 再 <c>Split('/')</c>；
    /// 这里直接把 '\\' 当分隔符处理，语义完全一致，但**不分配任何字符串**。
    /// </summary>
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

        if (path[0] == '/' || path[0] == '\\')
        {
            return PathValidationResult.Fail(PathValidationError.Rooted, path);
        }

        if (path.Length >= 2 && path[1] == ':')
        {
            return PathValidationResult.Fail(PathValidationError.DriveQualified, path);
        }

        if (path.Contains('*', StringComparison.Ordinal) || path.Contains('?', StringComparison.Ordinal))
        {
            return PathValidationResult.Fail(PathValidationError.InvalidWildcard, path);
        }

        if (path[^1] == '/' || path[^1] == '\\')
        {
            return PathValidationResult.Fail(PathValidationError.InvalidCharacter, "以分隔符结尾");
        }

        var total = 0;
        var segmentStart = 0;

        for (var i = 0; i <= path.Length; i++)
        {
            var isEnd = i == path.Length;
            if (!isEnd && path[i] != '/' && path[i] != '\\')
            {
                continue;
            }

            var result = ValidateSegmentCore(path.AsSpan(segmentStart, i - segmentStart));
            if (!result.IsValid)
            {
                return result;
            }

            total += (i - segmentStart) + 1;
            if (total > MaxRelativePathLength)
            {
                return PathValidationResult.Fail(PathValidationError.PathTooLong, $"长度 {total}");
            }

            segmentStart = i + 1;
        }

        return PathValidationResult.Valid;
    }
}
