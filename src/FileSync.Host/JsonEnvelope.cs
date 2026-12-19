using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace FileSync.Host;

/// <summary>
/// CLI 的 JSON 输出契约。
///
/// 规则（golden 断言依赖这套规则）：
/// <list type="bullet">
/// <item>顶层字段固定且顺序固定：<c>schemaVersion</c> / <c>command</c> / <c>outcome</c> /
/// <c>exitCode</c> / <c>result</c> / <c>error</c> / <c>diagnostics</c>；</item>
/// <item><c>result</c> 里只放**稳定字段**：同输入跑两次必须逐字节一致；</item>
/// <item>时间戳、耗时、临时绝对路径这类易变内容一律进 <c>diagnostics</c>
/// （golden 断言忽略 <c>diagnostics</c>）；</item>
/// <item>枚举写成字符串，字段名 camelCase，中文不转义。</item>
/// </list>
/// </summary>
public static class JsonEnvelope
{
    /// <summary>输出契约版本。字段语义变化时 +1。</summary>
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>构造成功信封。</summary>
    public static string Success(string command, JsonObject? result = null, JsonObject? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);

        var envelope = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["command"] = command,
            ["outcome"] = "ok",
            ["exitCode"] = ExitCodes.Success,
            ["result"] = result ?? new JsonObject(),
            ["error"] = null,
            ["diagnostics"] = diagnostics ?? new JsonObject(),
        };

        return envelope.ToJsonString(Options);
    }

    /// <summary>构造失败信封。</summary>
    public static string Failure(
        string command,
        int exitCode,
        string errorCode,
        string message,
        JsonObject? result = null,
        JsonObject? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        ArgumentException.ThrowIfNullOrEmpty(errorCode);

        var envelope = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["command"] = command,
            ["outcome"] = "error",
            ["exitCode"] = exitCode,
            ["result"] = result,
            ["error"] = new JsonObject
            {
                ["code"] = errorCode,
                ["message"] = message,
            },
            ["diagnostics"] = diagnostics ?? new JsonObject(),
        };

        return envelope.ToJsonString(Options);
    }

    /// <summary>
    /// 把强类型对象转成 JSON 对象节点（用于拼装稳定字段）。
    ///
    /// 必须传源生成的 <see cref="JsonTypeInfo{T}"/>：NativeAOT 下反射式序列化被禁用
    /// （<c>SerializeToNode(object, options)</c> 会直接抛「Reflection-based serialization has been disabled」）。
    /// </summary>
    public static JsonObject ToObject<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(typeInfo);

        return JsonSerializer.SerializeToNode(value, typeInfo) as JsonObject
               ?? throw new InvalidOperationException($"对象无法序列化为 JSON 对象：{typeof(T).Name}");
    }

    /// <summary>把字符串序列转成 JSON 数组节点。</summary>
    public static JsonArray ToArray(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var array = new JsonArray();

        foreach (var value in values)
        {
            // 不能写 array.Add(string)：泛型 Add<T> 内部走序列化器造 JsonValue，AOT 下告警且不可用。
            array.AddValue(value);
        }

        return array;
    }
}
