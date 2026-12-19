using System.Text.Json.Nodes;

namespace FileSync.Host;

/// <summary>
/// NativeAOT 友好的 <see cref="JsonArray"/> 追加方法。
///
/// 为什么不用 <c>array.Add(value)</c>：泛型 <c>JsonArray.Add&lt;T&gt;</c> 被标注了
/// RequiresDynamicCode / RequiresUnreferencedCode（内部要经序列化器把任意值转成 JsonValue），
/// NativeAOT 下直接告警、运行时也可能失效。这里显式造 <see cref="JsonValue"/>，
/// 再走非泛型的 <c>Add(JsonNode?)</c> 重载。
/// </summary>
internal static class JsonArrayAdditions
{
    public static void AddValue(this JsonArray array, string? value) =>
        array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, int value) =>
        array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddNode(this JsonArray array, JsonNode? node) =>
        array.Add(node);
}
