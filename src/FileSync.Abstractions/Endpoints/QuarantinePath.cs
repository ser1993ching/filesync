using System.Globalization;
using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 隔离区路径（相对隔离根）：<c>&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;</c>。
///
/// 隔离区用于「不能确认归属、但又不能直接删除」的临时文件
/// （docs/v3-文件操作事务与崩溃恢复.md §6）：
/// 宁可移到隔离区等人工判断，也绝不能直接删掉可能还有用的文件。
///
/// 布局与回收区同构（日期桶 / 操作 / 原名），但**语义不同**：
/// 回收区里放的是「已确认删除的旧版本」，隔离区里放的是「归属存疑的临时文件」。
/// </summary>
public readonly struct QuarantinePath : IEquatable<QuarantinePath>
{
    private QuarantinePath(string dateBucket, string operationId, string originalName, string value)
    {
        DateBucket = dateBucket;
        OperationId = operationId;
        OriginalName = originalName;
        Value = value;
    }

    /// <summary>日期桶（yyyyMMdd，UTC 日期）。</summary>
    public string DateBucket { get; }

    /// <summary>操作编号；隔离区里的每个条目都能追溯到一次操作。</summary>
    public string OperationId { get; }

    /// <summary>原始文件名。</summary>
    public string OriginalName { get; }

    /// <summary>相对隔离根的路径文本（用 <c>/</c> 分隔）。</summary>
    public string Value { get; }

    /// <summary>按「日期 + 操作 + 原名」构造隔离区路径。</summary>
    public static QuarantinePath ForOperation(DateTimeOffset timestampUtc, string operationId, string originalName)
    {
        var bucket = timestampUtc.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return Create(bucket, operationId, originalName);
    }

    /// <summary>构造隔离区路径；参数非法时抛异常。</summary>
    public static QuarantinePath Create(string dateBucket, string operationId, string originalName)
    {
        if (!TryCreate(dateBucket, operationId, originalName, out var path, out var error))
        {
            throw new ArgumentException($"非法隔离区路径：{error}", nameof(dateBucket));
        }

        return path;
    }

    /// <summary>校验并构造隔离区路径；失败返回 false 并给出原因。</summary>
    public static bool TryCreate(
        string? dateBucket,
        string? operationId,
        string? originalName,
        out QuarantinePath path,
        out string error)
    {
        path = default;
        error = string.Empty;

        if (string.IsNullOrEmpty(dateBucket) || dateBucket.Length != 8 || !IsAllDigits(dateBucket))
        {
            error = $"日期桶必须是 8 位数字：{dateBucket}";
            return false;
        }

        if (string.IsNullOrEmpty(operationId))
        {
            error = $"操作编号为空：{operationId}";
            return false;
        }

        // 操作编号的合法性由 TemporaryFileNaming 统一定义（与临时文件命名同一处口径）：
        // 操作编号会同时落进临时文件名、隔离区目录名与回收区目录名，三处规则必须一致。
        if (!TemporaryFileNaming.IsValidOperationId(operationId))
        {
            error = $"操作编号非法（长度不超过 {TemporaryFileNaming.MaxOperationIdLength}，且只能包含字母、数字、'-'、'_'）：{operationId}";
            return false;
        }

        if (string.IsNullOrEmpty(originalName))
        {
            error = "原名不能为空";
            return false;
        }

        if (originalName.Contains('/') || originalName.Contains('\\'))
        {
            error = $"原名不得包含路径分隔符：{originalName}";
            return false;
        }

        var validation = PathValidator.ValidateSegment(originalName);
        if (!validation.IsValid)
        {
            error = $"原名非法：{validation.Error} {validation.Detail}";
            return false;
        }

        path = new QuarantinePath(dateBucket, operationId, originalName, $"{dateBucket}/{operationId}/{originalName}");
        return true;
    }

    /// <summary>解析隔离区路径文本；失败返回 false。</summary>
    public static bool TryParse(string? value, out QuarantinePath path)
    {
        path = default;

        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var parts = value.Split('/');
        if (parts.Length != 3)
        {
            return false;
        }

        return TryCreate(parts[0], parts[1], parts[2], out path, out _);
    }

    private static bool IsAllDigits(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    public bool Equals(QuarantinePath other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is QuarantinePath other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    public override string ToString() => Value;

    public static bool operator ==(QuarantinePath left, QuarantinePath right) => left.Equals(right);

    public static bool operator !=(QuarantinePath left, QuarantinePath right) => !left.Equals(right);
}
