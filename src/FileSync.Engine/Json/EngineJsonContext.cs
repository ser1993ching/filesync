using System.Text.Json.Serialization;
using FileSync.Engine.Audit;
using FileSync.Engine.Availability;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Plan;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;

namespace FileSync.Engine;

/// <summary>
/// Engine 写入 journal 的各类载荷（**默认 PascalCase 命名**、不缩进）的源生成上下文。
/// 与迁移前的 <c>new JsonSerializerOptions { WriteIndented = false }</c> 字节格式一致。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(RecoveryJournalPayload))]
[JsonSerializable(typeof(RecoveryOperationPayload))]
[JsonSerializable(typeof(RecoveryOperationIdPayload))]
[JsonSerializable(typeof(AuditMarker.AuditPayload))]
[JsonSerializable(typeof(CompensationMarker.MarkerPayload))]
[JsonSerializable(typeof(TemporaryFileCleanupPayload))]
[JsonSerializable(typeof(OperationJournalPayload))]
[JsonSerializable(typeof(Executor.RecycleCleanupPayload))]
[JsonSerializable(typeof(Executor.PermanentDeleteAuditPayload))]
internal sealed partial class EngineJsonContext : JsonSerializerContext;

/// <summary>永久失败台账文件（缩进变体，默认命名）。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PermanentFailureLedgerFile))]
internal sealed partial class EngineIndentedJsonContext : JsonSerializerContext;

/// <summary>脏标记文件（camelCase 落盘、读取大小写不敏感）。</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DirtyFlag.FlagPayload))]
internal sealed partial class DirtyFlagJsonContext : JsonSerializerContext;
