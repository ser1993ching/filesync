namespace FileSync.Abstractions.Paths;

/// <summary>
/// 端点内的相对路径。内部统一使用 '/' 分隔符，但保留原始文件名大小写与字符。
/// 构造时已完成规范化与防路径穿越校验（v3 NAS 适配层 §5）。
/// </summary>
public readonly struct RelativePath : IEquatable<RelativePath>, IComparable<RelativePath>
{
    public const char Separator = '/';

    private readonly string? _value;

    private RelativePath(string value) => _value = value;

    /// <summary>根目录本身（空路径）。</summary>
    public static RelativePath Root { get; } = new(string.Empty);

    public bool IsRoot => string.IsNullOrEmpty(_value);

    /// <summary>规范化后的相对路径，根目录为 ""。</summary>
    public string Value => _value ?? string.Empty;

    /// <summary>
    /// 路径段数。
    ///
    /// 直接数分隔符，不做 <c>Split</c> —— 旧实现每次调用都要分配一个数组加每段一个字符串，
    /// 而它在按路径逐条判定时被反复调用（见 <c>ExcludeRuleSet.Matches</c>）。
    /// </summary>
    public int SegmentCount
    {
        get
        {
            var value = _value;
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            var count = 1;
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == Separator)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public static bool TryCreate(string raw, out RelativePath path)
    {
        path = default;
        var validation = PathValidator.ValidateRelative(raw);
        if (!validation.IsValid)
        {
            return false;
        }

        path = new RelativePath(raw.Replace('\\', Separator));
        return true;
    }

    public static RelativePath Parse(string raw)
    {
        if (!TryCreate(raw, out var path))
        {
            var validation = PathValidator.ValidateRelative(raw);
            throw new ArgumentException($"非法相对路径 '{raw}': {validation.Error} {validation.Detail}", nameof(raw));
        }

        return path;
    }

    public static RelativePath FromSegments(IEnumerable<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return Parse(string.Join(Separator, segments));
    }

    /// <summary>返回父路径；根目录的父路径仍是根目录。</summary>
    public RelativePath Parent
    {
        get
        {
            if (IsRoot)
            {
                return Root;
            }

            var index = Value.LastIndexOf(Separator);
            return index < 0 ? Root : new RelativePath(Value[..index]);
        }
    }

    /// <summary>最后一个路径片段；根目录返回空串。</summary>
    public string Name
    {
        get
        {
            if (IsRoot)
            {
                return string.Empty;
            }

            var index = Value.LastIndexOf(Separator);
            return index < 0 ? Value : Value[(index + 1)..];
        }
    }

    public RelativePath Combine(string segment)
    {
        ArgumentException.ThrowIfNullOrEmpty(segment);
        var validation = PathValidator.ValidateSegment(segment);
        if (!validation.IsValid)
        {
            throw new ArgumentException($"非法路径片段 '{segment}': {validation.Error} {validation.Detail}", nameof(segment));
        }

        var combined = IsRoot ? segment : $"{Value}{Separator}{segment}";
        return Parse(combined);
    }

    public RelativePath Combine(RelativePath child)
    {
        if (child.IsRoot)
        {
            return this;
        }

        return Parse(IsRoot ? child.Value : $"{Value}{Separator}{child.Value}");
    }

    public string[] Segments => IsRoot ? [] : Value.Split(Separator);

    public bool IsUnder(RelativePath ancestor)
    {
        if (ancestor.IsRoot)
        {
            return true;
        }

        if (IsRoot)
        {
            return false;
        }

        return Value.StartsWith(ancestor.Value + Separator, StringComparison.Ordinal);
    }

    public override string ToString() => Value;

    public bool Equals(RelativePath other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is RelativePath other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    public int CompareTo(RelativePath other) => string.CompareOrdinal(Value, other.Value);

    public static bool operator ==(RelativePath left, RelativePath right) => left.Equals(right);

    public static bool operator !=(RelativePath left, RelativePath right) => !left.Equals(right);
}
