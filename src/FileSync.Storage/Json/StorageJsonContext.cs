using System.Text.Json.Serialization;
using FileSync.Abstractions.Leases;
using FileSync.Storage.Cleanup;
using FileSync.Storage.Index;
using FileSync.Storage.Journal;
using FileSync.Storage.Leases;
using FileSync.Storage.Quarantine;
using FileSync.Storage.Snapshots;

namespace FileSync.Storage;

/// <summary>
/// Storage 落盘 JSON 的源生成上下文（**默认 PascalCase 命名**、不缩进）：
/// 扫描 checkpoint、journal 快照记录、压缩头载荷。
/// 命名策略与迁移前的 <c>new JsonSerializerOptions()</c> 完全一致，字节格式不变。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(ScanCheckpointData))]
[JsonSerializable(typeof(JournalStateStore.SnapshotRecord))]
[JsonSerializable(typeof(JournalCompactor.CompactedHeaderPayload))]
[JsonSerializable(typeof(StateArtifactPruner.StateArtifactPrunedPayload))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;

/// <summary>Storage 落盘 JSON（缩进变体）：状态清单与隔离区记录。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(StateManifest))]
[JsonSerializable(typeof(QuarantineRecord))]
internal sealed partial class StorageIndentedJsonContext : JsonSerializerContext;

/// <summary>
/// 租约文件 JSON（camelCase、枚举写字符串、缩进，并注册 <see cref="LeaseIdJsonConverter"/>）。
/// 自定义转换器只挂在本上下文里，<see cref="LeaseId"/> 契约本身不动。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    Converters = new[] { typeof(LeaseIdJsonConverter) })]
[JsonSerializable(typeof(TaskLease))]
internal sealed partial class LeaseJsonContext : JsonSerializerContext;
