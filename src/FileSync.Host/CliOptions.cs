namespace FileSync.Host;

/// <summary>
/// 一个命令的参数规格：哪些选项带值、哪些是开关、哪些可以重复给。
///
/// 手写解析而不是引第三方库：CLI 参数面很小（十来个选项），
/// 引库的收益抵不上它的依赖与启动开销 —— Host 是要常驻的进程。
/// </summary>
/// <param name="Name">命令名（用于报错文本）。</param>
/// <param name="ValueOptions">带值的选项名（不含 <c>--</c>）。</param>
/// <param name="FlagOptions">开关型选项名（不含 <c>--</c>）。</param>
/// <param name="MultiValueOptions">
/// 可重复给出的选项名（不含 <c>--</c>）。
///
/// 为什么需要：<c>--exclude</c> 这类「列表型」配置天然要能写多条。
/// 早先的解析器对重复选项一律报错，于是列表型选项根本没法用。
/// </param>
public sealed record CommandSpec(
    string Name,
    IReadOnlyList<string> ValueOptions,
    IReadOnlyList<string> FlagOptions)
{
    /// <summary>
    /// 可重复给出的选项名（不含 <c>--</c>）。
    ///
    /// 为什么需要：<c>--exclude</c> 这类「列表型」配置天然要能写多条。
    /// 早先的解析器对重复选项一律报错，于是列表型选项根本没法用。
    /// </summary>
    public IReadOnlyList<string> MultiValueOptions { get; init; } = [];
}

/// <summary>参数解析结果。</summary>
public sealed record CliParseResult(
    bool Ok,
    IReadOnlyDictionary<string, string> Values,
    IReadOnlySet<string> Flags,
    string? Error)
{
    /// <summary>可重复选项的全部取值（按选项名分组）。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> MultiValues { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    /// <summary>取选项值；没给返回 null。</summary>
    public string? Value(string name) => Values.TryGetValue(name, out var value) ? value : null;

    /// <summary>取可重复选项的全部取值（没给返回空列表）。</summary>
    public IReadOnlyList<string> ValuesOf(string name) =>
        MultiValues.TryGetValue(name, out var values) ? values : [];

    /// <summary>开关是否打开。</summary>
    public bool Has(string name) => Flags.Contains(name);

    /// <summary>构造一个失败结果。</summary>
    public static CliParseResult Fail(string error) => new(
        false,
        new Dictionary<string, string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        error);
}

/// <summary>CLI 参数解析。</summary>
public static class CliOptions
{
    /// <summary>
    /// 按规格解析参数。
    ///
    /// 规则：
    /// <list type="bullet">
    /// <item>选项一律写成 <c>--name</c>；<c>--name value</c> 取值，<c>--name</c> 是开关；</item>
    /// <item>未知选项、缺值、位置参数一律是**用法错误**（退出码 2）。</item>
    /// </list>
    /// </summary>
    public static CliParseResult Parse(IReadOnlyList<string> tokens, CommandSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var multiValues = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];

            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length == 2)
            {
                return CliParseResult.Fail($"无法识别的参数 '{token}'。");
            }

            var name = token[2..];

            if (spec.ValueOptions.Contains(name, StringComparer.Ordinal)
                || spec.MultiValueOptions.Contains(name, StringComparer.Ordinal))
            {
                if (i + 1 >= tokens.Count)
                {
                    return CliParseResult.Fail($"选项 '--{name}' 缺少取值。");
                }

                var value = tokens[++i];

                if (value.StartsWith("--", StringComparison.Ordinal))
                {
                    return CliParseResult.Fail($"选项 '--{name}' 缺少取值（拿到的是选项 '{value}'）。");
                }

                if (spec.MultiValueOptions.Contains(name, StringComparer.Ordinal))
                {
                    // 可重复选项：累加，不报错。
                    if (!multiValues.TryGetValue(name, out var list))
                    {
                        list = [];
                        multiValues[name] = list;
                    }

                    list.Add(value);
                    continue;
                }

                if (values.ContainsKey(name))
                {
                    return CliParseResult.Fail($"选项 '--{name}' 重复给出。");
                }

                values[name] = value;
                continue;
            }

            if (spec.FlagOptions.Contains(name, StringComparer.Ordinal))
            {
                flags.Add(name);
                continue;
            }

            return CliParseResult.Fail($"未知选项 '--{name}'。");
        }

        return new CliParseResult(true, values, flags, null)
        {
            MultiValues = multiValues.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value,
                StringComparer.Ordinal),
        };
    }
}
