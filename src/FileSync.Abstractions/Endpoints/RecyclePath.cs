using System.Globalization;
using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 回收区路径（相对回收根）：<c>&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;</c>。
///
/// 布局（`docs/任务计划.md` T1.5）：回收区位于**任务数据目录**内（与端点同卷、同端点），
/// 而不是放在同步 root 里 —— 放在同步 root 里会被同步到对端，也会污染用户的目录视图。
///
/// 三段式布局的用意：
/// 1. <c>yyyyMMdd</c>：按天分桶，保留策略可以按天清理；
/// 2. <c>OperationId</c>：一次操作一个目录，不同操作不会互相覆盖；
/// 3. <c>原名</c>：保留原始文件名，人工回溯时一眼能认出来。
///
/// 回收区路径与端点内的相对路径是**两个不同命名空间**：端点根下的相对路径由
/// <see cref="RelativePath"/> 表达，回收区路径由本类型表达，不得混用。
/// </summary>
public readonly struct RecyclePath : IEquatable<RecyclePath>
{
    private RecyclePath(string dateBucket, string operationId, string originalName, string value)
    {
        DateBucket = dateBucket;
        OperationId = operationId;
        OriginalName = originalName;
        Value = value;
    }

    /// <summary>日期分桶（yyyyMMdd，UTC 日期）。</summary>
    public string DateBucket { get; }

    /// <summary>操作编号；回收区里的每个条目都能追溯到一次操作。</summary>
    public string OperationId { get; }

    /// <summary>原始文件名（或目录名）。</summary>
    public string OriginalName { get; }

    /// <summary>相对回收根的路径文本（用 <c>/</c> 分隔）。</summary>
    public string Value { get; }

    public static RecyclePath Create(string dateBucket, string operationId, string originalName)
    {
        if (!TryCreate(dateBucket, operationId, originalName, out var path, out var error))
        {
            throw new ArgumentException($"非法回收区路径：{error}", nameof(dateBucket));
        }

        return path;
    }

    /// <summary>按「日期 + 操作 + 原名」构造回收区路径。</summary>
    public static RecyclePath ForOperation(DateTimeOffset timestampUtc, string operationId, string originalName)
    {
        var bucket = timestampUtc.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return Create(bucket, operationId, originalName);
    }

    /// <summary>解析回收区路径文本。</summary>
    public static RecyclePath Parse(string value)
    {
        if (!TryParse(value, out var path))
        {
            throw new ArgumentException($"非法回收区路径：{value}", nameof(value));
        }

        return path;
    }

    /// <summary>解析回收区路径文本；失败返回 false。</summary>
    public static bool TryParse(string? value, out RecyclePath path)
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

    /// <summary>校验并构造回收区路径；失败返回 false 并给出原因。</summary>
    public static bool TryCreate(
        string? dateBucket,
        string? operationId,
        string? originalName,
        out RecyclePath path,
        out string error)
    {
        path = default;
        error = string.Empty;

        if (string.IsNullOrEmpty(dateBucket) || dateBucket.Length != 8 || !IsAllDigits(dateBucket))
        {
            error = $"日期分桶必须是 8 位数字：{dateBucket}";
            return false;
        }

        if (string.IsNullOrEmpty(operationId))
        {
            error = $"操作编号为空：{operationId}";
            return false;
        }

        // 操作编号的合法性由 TemporaryFileNaming 统一定义（与临时文件命名、隔离区同一处口径）：
        // 操作编号会落进临时文件名、隔离区目录名与回收区目录名，三处规则必须一致。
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

        // 原名必须是**单级**名字：不能带分隔符，否则回收区路径会被撑成多级。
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

        path = new RecyclePath(dateBucket, operationId, originalName, $"{dateBucket}/{operationId}/{originalName}");
        return true;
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

    public bool Equals(RecyclePath other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is RecyclePath other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    public override string ToString() => Value;

    public static bool operator ==(RecyclePath left, RecyclePath right) => left.Equals(right);

    public static bool operator !=(RecyclePath left, RecyclePath right) => !left.Equals(right);
}
