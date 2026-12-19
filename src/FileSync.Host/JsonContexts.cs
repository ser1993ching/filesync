using System.Text.Json.Serialization;
using FileSync.Engine.Recovery;

namespace FileSync.Host;

/// <summary>
/// CLI 信封（<see cref="JsonEnvelope"/>）里嵌入的强类型对象（如 <see cref="RecoveryReport"/>）用的源生成上下文。
/// 命名与枚举写法与信封本身一致：camelCase、枚举写字符串。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(RecoveryReport))]
internal sealed partial class HostEnvelopeJsonContext : JsonSerializerContext;

/// <summary><c>tasks.json</c> 落盘格式（camelCase、枚举写字符串、缩进）的源生成上下文。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(TaskStoreDocument))]
internal sealed partial class TaskStoreJsonContext : JsonSerializerContext;

/// <summary>
/// 审计记录载荷（默认命名策略 = 属性名原样 PascalCase、不缩进）的源生成上下文。
/// 与既有 <c>JsonSerializer.SerializeToUtf8Bytes(匿名对象)</c> 的写法保持一致。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(AuditReportPurgedPayload))]
internal sealed partial class HostAuditJsonContext : JsonSerializerContext;
