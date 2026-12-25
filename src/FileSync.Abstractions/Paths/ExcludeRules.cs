using System.Security.Cryptography;
using System.Text;

namespace FileSync.Abstractions.Paths;

/// <summary>
/// 一条排除规则（T4.5）。
///
/// ### 语法（刻意最小）
///
/// <list type="bullet">
/// <item><c>*</c>：一段里的任意多个字符（不跨 <c>/</c>）；</item>
/// <item><c>?</c>：一段里的恰好一个字符；</item>
/// <item><c>**</c>：**整段**的 <c>*</c>，跨任意层目录（含 0 层）；</item>
/// <item>末尾 <c>/</c>：目录前缀 —— 匹配该目录本身及其下所有内容。</item>
/// <item>★ **只写一段的通配规则（如 <c>*.log</c>）自动跨任意层**：
///   等价于 <c>**/*.log</c>，匹配任意层级下的 <c>.log</c> 文件。</item>
/// </list>
///
/// <para>
/// 最后一条是刻意的「所见即所得」：用户写 <c>*.log</c> 时想的是「所有日志」，
/// 不是「根目录下那一个日志」。旧语义（只匹配根下）是静默失效的来源 ——
/// 只有一种情况仍按「根下」解释：<b>不带任何通配符的单段名字</b>（<c>node_modules</c>），
/// 因为那更像一个具体的文件/目录名，写成目录要加 <c>/</c>（这种情况会给出 ⚠ 警告）。
/// </para>
///
/// **不做**正则、不做取反（<c>!</c>）、不做嵌套规则文件、不做大小写敏感开关。
/// 理由：规则是「用户以为排掉了什么」与「实际排掉了什么」之间的契约 ——
/// 语义越复杂，误读的概率越高，而误读的后果是**静默漏同步或静默多删**。
///
/// ### 匹配的是**相对路径**
///
/// 路径侧一律走 <see cref="RelativePath"/>（分段、大小写规则都由它统一），
/// 不自己拼字符串比较。
/// </summary>
public sealed record ExcludeRule
{
    /// <summary>原始写法（用于回显与去重）。</summary>
    public required string Pattern { get; init; }

    /// <summary>是否是目录前缀规则（写法以 <c>/</c> 结尾）。</summary>
    public required bool IsDirectoryPrefix { get; init; }

    /// <summary>按 <c>/</c> 分段后的模式段。</summary>
    public required IReadOnlyList<string> Segments { get; init; }

    /// <summary>模式里是否含通配符（<c>*</c> 或 <c>?</c>）。</summary>
    public bool HasWildcard => Segments.Any(static s =>
        s.Contains('*', StringComparison.Ordinal) || s.Contains('?', StringComparison.Ordinal));

    /// <summary>
    /// 是否是**隐式跨层**的通配规则（写法只有一段、含通配符、不带末尾 <c>/</c>）。
    ///
    /// 例如 <c>*.log</c>、<c>~$*</c>、<c>temp?</c> —— 这些按「任意层级」匹配，
    /// 与显式写成 <c>**/*.log</c> 完全等价。用户写通配时想的是「所有这类文件」，
    /// 不是「根目录下那一个」；按根下解释是静默漏同步的来源。
    /// </summary>
    public bool IsRecursiveWildcard => !IsDirectoryPrefix && Segments.Count == 1 && HasWildcard;

    /// <summary>
    /// 目录前缀里**一段目录名都不含通配符**（即这条规则只可能命中「真正的某个目录」）。
    /// 用于「漏写 <c>/</c> 就静默不递归」的 ⚠ 警告判定：
    /// 只有「像目录名」的写法才警告，通配写法已经自动跨层，不该再吓用户。
    /// </summary>
    public bool LooksLikeDirectoryName => !IsDirectoryPrefix
        && Segments.Count == 1
        && !HasWildcard;

    /// <summary>
    /// 这条规则**实际会匹配什么**的一句话说明（回显给用户看）。
    ///
    /// 为什么需要它：规则的语义有一处**极易误读**的地方，而且误读是静默的 ——
    /// 规则不带末尾 <c>/</c> 也不是目录前缀时，它走的是**逐段精确匹配、段数必须相等**。
    /// 于是：
    /// <list type="bullet">
    /// <item><c>node_modules</c> 只匹配**根下同名文件**，匹配不到 <c>node_modules/pkg.js</c>；</item>
    /// <item><c>*.log</c> 只匹配**根下**的 <c>.log</c>，匹配不到 <c>a/b/x.log</c>。</item>
    /// </list>
    /// 用户以为「整个目录都排掉了」、实际全量同步 —— 正是项目最不能接受的静默失效。
    /// 既然语义刻意保持最小（不做正则/取反），就必须把「它到底匹配什么」说清楚。
    /// </summary>
    public string DescribeScope()
    {
        if (IsDirectoryPrefix)
        {
            return $"目录前缀：匹配 {Pattern} 这个目录及其下所有内容";
        }

        if (IsRecursiveWildcard)
        {
            return $"任意层级匹配：等价于 \"**/{Pattern}\"（任何目录深度都命中）";
        }

        if (Segments.Contains("**", StringComparer.Ordinal))
        {
            return "跨层匹配：** 可跨任意层目录（含 0 层）";
        }

        var depth = Segments.Count;

        if (LooksLikeDirectoryName)
        {
            return "⚠ 只匹配根目录下同名文件/目录（不递归）。想排掉整个目录请写成 \"" + Pattern + "/\"";
        }

        return $"⚠ 精确匹配 {depth} 层路径（段数必须相等，不递归）";
    }
}

/// <summary>
/// 一组排除规则（按任务配置，随任务走）。
///
/// ### ★ 最重要的一条语义：排除 ≡ 在判定表里不存在
///
/// 排除一个路径，意味着**两侧都不看它**：
/// <list type="number">
/// <item>它不会产生复制、删除、冲突等任何动作；</item>
/// <item>它在 <b>Base 里已存在的记录原样保留</b>（排除不改基线）；</item>
/// <item>因此**绝不可能**因为「加了排除规则」而多产生一条删除结论。</item>
/// </list>
///
/// 换句话说：把某个路径排除掉，等价于这个路径在 A、B、Base 三方判定里**都不存在**。
/// 如果实现成「看到了但决定不管」，就会出现「A 侧被排除了 → B 侧那个文件被判为该删」的
/// 灾难 —— 排除规则绝不能变成删除规则。
/// </summary>
public sealed class ExcludeRuleSet
{
    /// <summary>空规则集（没有规则时用它，匹配恒为 false）。</summary>
    public static readonly ExcludeRuleSet Empty = new([], StringComparison.OrdinalIgnoreCase);

    private readonly ExcludeRule[] _rules;

    /// <summary>
    /// 构造规则集。
    /// </summary>
    /// <param name="patterns">规则写法（原始文本）。非法写法会被跳过（构造期不抛）。</param>
    /// <param name="comparison">
    /// 路径比较规则。默认与「不区分大小写」一致；
    /// 生产代码应传入**任务自己的**比较规则（任一端区分大小写 → 区分），
    /// 与扫描、判定、基线保持同一条规则。
    /// </param>
    public ExcludeRuleSet(IEnumerable<string> patterns, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        ArgumentNullException.ThrowIfNull(patterns);

        var rules = new List<ExcludeRule>();

        foreach (var pattern in patterns)
        {
            if (TryParse(pattern, out var rule, out _))
            {
                rules.Add(rule);
            }
        }

        _rules = [.. rules];
        Comparison = comparison;
    }

    /// <summary>路径比较规则。</summary>
    public StringComparison Comparison { get; }

    /// <summary>规则条数。</summary>
    public int Count => _rules.Length;

    /// <summary>是否没有规则。</summary>
    public bool IsEmpty => _rules.Length == 0;

    /// <summary>规则列表（只读）。</summary>
    public IReadOnlyList<ExcludeRule> Rules => _rules;

    /// <summary>
    /// 判断一个相对路径是否被排除。
    ///
    /// ### 为什么不把路径拆成段数组（2026-12-25 内存优化）
    ///
    /// 旧实现用 <c>path.Segments</c>（一个 <c>string[]</c> + 每段一个 <c>string</c>）
    /// 作为匹配输入，于是**每个路径**都要分配一次。
    /// 而排除判定在扫描层与判定层都是**逐路径**跑的：
    /// 1 万条目的任务 = 约 2.4 万次（<c>Matches</c> + <c>CoversSubtree</c>），
    /// 实测占掉了判定阶段约 **1/4 的瞬时分配**，
    /// 在「每次 <c>sync --run</c> 起一个新进程」的产品路径里直接变成工作集峰值。
    ///
    /// 现在改成在原字符串上按段扫描（零分配），语义逐条保持一致。
    /// </summary>
    /// <param name="path">相对路径（路径侧一律走 <see cref="RelativePath"/>）。</param>
    public bool Matches(RelativePath path)
    {
        if (_rules.Length == 0 || path.IsRoot)
        {
            return false;
        }

        var value = path.Value;
        var segmentCount = CountSegments(value);

        foreach (var rule in _rules)
        {
            bool matched;

            if (rule.IsDirectoryPrefix)
            {
                matched = MatchPrefix(rule, value, segmentCount, Comparison);
            }
            else if (rule.IsRecursiveWildcard)
            {
                // <c>*.log</c> 等价于 <c>**/*.log</c>：前面的 ** 允许吞掉任意层（含 0 层）。
                // 不这样做的后果是静默漏同步 —— 用户以为写的是「所有日志」，
                // 实际只匹配到了根目录下那一两个。
                matched = MatchSegment(rule.Segments[0].AsSpan(), GetSegment(value, segmentCount - 1), Comparison);
            }
            else
            {
                matched = MatchSegments(rule, 0, value, 0, segmentCount, Comparison);
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 该路径是否被某条**目录前缀规则**覆盖 —— 即它的**整棵子树**都在排除范围内。
    ///
    /// ### 为什么需要这个判断（扫描层剪枝的前提）
    ///
    /// 扫描层要「不枚举被排除的目录」，前提是**被排除的目录下面每个路径也都被排除**。
    /// 只有目录前缀规则（写法以 <c>/</c> 结尾）才有这个性质；
    /// 普通规则（例如 <c>node_modules</c>）只匹配**那一个路径**，
    /// 它下面的子项并不在排除范围内 —— 对这种目录剪枝，就会让子项「凭空消失」，
    /// 而消失会被判定成「另一侧删了它」→ 删除结论。
    /// 所以：<b>只有 <see cref="CoversSubtree"/> 为 true 的目录才能剪枝。</b>
    /// </summary>
    /// <param name="path">相对路径。</param>
    public bool CoversSubtree(RelativePath path)
    {
        if (_rules.Length == 0 || path.IsRoot)
        {
            return false;
        }

        var value = path.Value;
        var segmentCount = CountSegments(value);

        foreach (var rule in _rules)
        {
            if (rule.IsDirectoryPrefix && MatchPrefix(rule, value, segmentCount, Comparison))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 规则集的**稳定签名**（十六进制）。
    ///
    /// 用途：扫描 checkpoint 续扫时必须确认「规则没变」——
    /// 规则变了，旧观察里被剪掉的子树就不再被剪掉（或反之），
    /// 拿旧观察续扫会得出错误的删除结论。签名不一致就不许续扫。
    ///
    /// 口径：规则写法**排序后**拼接 + 比较规则 —— 书写顺序不影响语义，签名也就不该变。
    /// </summary>
    public string Signature()
    {
        var text = string.Join('\n', _rules.Select(rule => rule.Pattern).OrderBy(pattern => pattern, StringComparer.Ordinal))
            + "\n#"
            + Comparison.ToString();

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));

        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    /// <summary>
    /// 校验一组规则写法（全部合法才返回 true）。
    /// </summary>
    /// <param name="patterns">规则写法。</param>
    /// <param name="error">第一条错误（可读，直接给用户看）。</param>
    public static bool TryValidateAll(IEnumerable<string> patterns, out string? error)
    {
        ArgumentNullException.ThrowIfNull(patterns);

        foreach (var pattern in patterns)
        {
            if (!TryParse(pattern, out _, out var reason))
            {
                error = reason;
                return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>
    /// 解析一条规则。
    /// </summary>
    /// <param name="pattern">原始写法。</param>
    /// <param name="rule">解析结果。</param>
    /// <param name="error">不可读的原因（合法时为 null）。</param>
    public static bool TryParse(string? pattern, out ExcludeRule rule, out string? error)
    {
        rule = null!;
        error = null;

        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "排除规则不能为空。";
            return false;
        }

        var text = pattern.Trim();

        if (text.Contains('\\', StringComparison.Ordinal))
        {
            error = $"排除规则只能用 '/' 作分隔符：{pattern}";
            return false;
        }

        if (text.StartsWith('/'))
        {
            error = $"排除规则必须是相对路径（不能以 '/' 开头）：{pattern}";
            return false;
        }

        if (text.Length >= 2 && text[1] == ':')
        {
            error = $"排除规则必须是相对路径（不能带盘符）：{pattern}";
            return false;
        }

        var isDirectory = text.EndsWith('/');
        var body = isDirectory ? text[..^1] : text;

        if (body.Length == 0)
        {
            error = $"排除规则不能只有目录前缀：{pattern}";
            return false;
        }

        var segments = body.Split('/');

        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                error = $"排除规则里有空段（'//'）：{pattern}";
                return false;
            }

            if (segment is "." or "..")
            {
                error = $"排除规则不能含 '.' 或 '..' 段：{pattern}";
                return false;
            }
        }

        rule = new ExcludeRule
        {
            Pattern = text,
            IsDirectoryPrefix = isDirectory,
            Segments = segments,
        };

        return true;
    }

    /// <summary>
    /// 逐段匹配（模式段数必须与路径段数一致，<c>**</c> 可跨任意层）。
    /// </summary>
    private static bool MatchSegments(
        ExcludeRule rule,
        int patternIndex,
        string path,
        int pathIndex,
        int pathSegmentCount,
        StringComparison comparison)
    {
        var pattern = rule.Segments;

        while (patternIndex < pattern.Count)
        {
            var segment = pattern[patternIndex];

            if (segment == "**")
            {
                // '**' 匹配 0..n 段：逐个尝试跳过多少段。
                for (var skip = pathIndex; skip <= pathSegmentCount; skip++)
                {
                    if (MatchSegments(rule, patternIndex + 1, path, skip, pathSegmentCount, comparison))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (pathIndex >= pathSegmentCount)
            {
                return false;
            }

            if (!MatchSegment(segment.AsSpan(), GetSegment(path, pathIndex), comparison))
            {
                return false;
            }

            patternIndex++;
            pathIndex++;
        }

        return pathIndex == pathSegmentCount;
    }

    /// <summary>
    /// 前缀式匹配（目录规则）：模式是路径的前缀，路径可以更长。
    /// </summary>
    private static bool MatchPrefix(
        ExcludeRule rule,
        string path,
        int pathSegmentCount,
        StringComparison comparison)
    {
        var pattern = rule.Segments;
        var patternIndex = 0;
        var pathIndex = 0;

        while (patternIndex < pattern.Count)
        {
            var segment = pattern[patternIndex];

            if (segment == "**")
            {
                // 前缀模式下 '**' 吃掉剩下的全部。
                return true;
            }

            if (pathIndex >= pathSegmentCount)
            {
                return false;
            }

            if (!MatchSegment(segment.AsSpan(), GetSegment(path, pathIndex), comparison))
            {
                return false;
            }

            patternIndex++;
            pathIndex++;
        }

        // 模式全部匹配完：路径可能更长（那就是「该目录下的内容」）—— 成立。
        return true;
    }

    /// <summary>路径段数（不分配）。</summary>
    private static int CountSegments(string path)
    {
        if (path.Length == 0)
        {
            return 0;
        }

        var count = 1;
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == RelativePath.Separator)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// 取路径的第 <paramref name="index"/> 段（不分配；越界返回空段）。
    ///
    /// 从头扫，所以是 O(段数)；调用点都是「一段一段往前」或「** 回溯」，
    /// 段数就是路径深度（通常个位数到几十），代价可以忽略。
    /// </summary>
    private static ReadOnlySpan<char> GetSegment(string path, int index)
    {
        if (index < 0)
        {
            return default;
        }

        var start = 0;
        for (var i = 0; i < index; i++)
        {
            var next = path.IndexOf(RelativePath.Separator, start);
            if (next < 0)
            {
                return default;
            }

            start = next + 1;
        }

        var end = path.IndexOf(RelativePath.Separator, start);
        return end < 0 ? path.AsSpan(start) : path.AsSpan(start, end - start);
    }

    /// <summary>
    /// 单段通配符匹配：<c>*</c> 任意多字符、<c>?</c> 恰好一个字符。
    /// </summary>
    /// <remarks>
    /// 回溯实现：遇到不匹配就回退到最近的一个 <c>*</c>，让它多吞一个字符。
    /// 单段最长也就是一个文件名的长度，回溯代价可以忽略。
    /// </remarks>
    private static bool MatchSegment(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> text,
        StringComparison comparison)
    {
        var patternIndex = 0;
        var textIndex = 0;
        var starIndex = -1;
        var starMatch = 0;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?'
                    || SegmentCharEquals(pattern.Slice(patternIndex, 1), text.Slice(textIndex, 1), comparison)))
            {
                patternIndex++;
                textIndex++;
                continue;
            }

            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex;
                starMatch = textIndex;
                patternIndex++;
                continue;
            }

            if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                starMatch++;
                textIndex = starMatch;
                continue;
            }

            return false;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    /// <summary>单字符比较（口径与旧实现的 <c>string.Compare(..., 1, comparison)</c> 一致）。</summary>
    private static bool SegmentCharEquals(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> text,
        StringComparison comparison) => comparison switch
        {
            StringComparison.Ordinal => pattern[0] == text[0],
            StringComparison.OrdinalIgnoreCase => char.ToUpperInvariant(pattern[0]) == char.ToUpperInvariant(text[0]),

            // 文化相关比较（罕见用法）：只有这条路会分配，且只分配 1 个字符。
            _ => string.Compare(pattern.ToString(), text.ToString(), comparison) == 0,
        };
}
