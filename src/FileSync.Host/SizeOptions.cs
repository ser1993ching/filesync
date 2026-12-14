using System.Globalization;

namespace FileSync.Host;

/// <summary>
/// 字节数量的解析与格式化（<c>journal --compact --if-larger-than 64MB</c>）。
///
/// 为什么不塞进 <see cref="AuditOptions"/>：那边是**时长**语法（<c>24h</c> / <c>90m</c> / <c>7d</c>），
/// 单位集与语义完全不同（时长可以带小数，字节数必须整数，且 <c>m</c> 在两边含义相反 ——
/// 分钟 vs 兆字节）。混在一起迟早写出「<c>--if-larger-than 24h</c> 被当成 24 小时」这种错。
///
/// 单位一律**二进制**（<c>KB</c> = 1024、<c>MB</c> = 1024²、<c>GB</c> = 1024³）：
/// 这个值是拿来和 <see cref="FileInfo.Length"/> 比的，用十进制会让「64MB 报 67108864」与
/// 资源管理器显示的数字对不上，用户没法自己核对。
/// </summary>
public static class SizeOptions
{
    private const long KB = 1024L;
    private const long MB = 1024L * 1024L;
    private const long GB = 1024L * 1024L * 1024L;

    /// <summary>可用的单位写法（报错文本与帮助里共用这一份）。</summary>
    public const string UnitsHint = "512KB / 64MB / 1GB";

    /// <summary>
    /// 解析 <c>512KB</c> / <c>64MB</c> / <c>1GB</c>（也接受 <c>1024</c> 纯字节数）。
    ///
    /// 规则：
    /// <list type="bullet">
    /// <item>负数、0、小数一律拒绝 —— 「跳过阈值 0 字节」等于永远压缩，那不是阈值，是把开关换了个名字；</item>
    /// <item>大小写不敏感（<c>64mb</c> 也认），但单位必须在白名单里；</item>
    /// <item>溢出（<c>99999999GB</c>）按非法处理，不静默截断 —— 截断会得到一个比用户要求小得多的阈值。</item>
    /// </list>
    /// </summary>
    /// <param name="text">原始取值。</param>
    /// <param name="bytes">解析出的字节数。</param>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var multiplier = 1L;
        var digits = trimmed;

        // 先剥单位（两个字母，或 'b'），剩下的必须是纯整数。
        if (trimmed.EndsWith("kb", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = KB;
            digits = trimmed[..^2];
        }
        else if (trimmed.EndsWith("mb", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = MB;
            digits = trimmed[..^2];
        }
        else if (trimmed.EndsWith("gb", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = GB;
            digits = trimmed[..^2];
        }
        else if (trimmed.EndsWith('b') || trimmed.EndsWith('B'))
        {
            digits = trimmed[..^1];
        }

        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return false;
        }

        // 乘法溢出按非法处理（见方法注释第 3 条）。
        if (value > long.MaxValue / multiplier)
        {
            return false;
        }

        bytes = value * multiplier;
        return true;
    }

    /// <summary>字节数的人类可读写法（与 journal/status 的既有格式保持一致）。</summary>
    public static string Format(long bytes) =>
        bytes >= MB
            ? $"{bytes / 1024d / 1024d:0.0} MB"
            : $"{bytes / 1024d:0.0} KB";
}
