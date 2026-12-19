using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSync.Abstractions.Ipc;

/// <summary>
/// IPC 契约的 System.Text.Json **源生成上下文**（NativeAOT：不依赖反射式序列化）。
///
/// 线上格式与迁移前的手写 <c>JsonSerializerOptions</c> 逐字段一致：
/// camelCase 命名、枚举写字符串、不缩进、null 字段照常写出（<see cref="JsonIgnoreCondition.Never"/>）。
///
/// 为什么要有 <see cref="Relaxed"/>：<c>JsonSourceGenerationOptions</c> 里没有 Encoder 这一项，
/// 而线上格式要求「中文不转义」（<see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>）。
/// 做法是从源生成默认选项拷一份、只改 Encoder —— 命名策略等仍取自生成时的设置。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ListTasksRequest))]
[JsonSerializable(typeof(ListTasksResponse))]
[JsonSerializable(typeof(GetTaskStatusRequest))]
[JsonSerializable(typeof(GetTaskStatusResponse))]
[JsonSerializable(typeof(ShutdownRequest))]
[JsonSerializable(typeof(ShutdownResponse))]
[JsonSerializable(typeof(TaskStateChangedEvent))]
[JsonSerializable(typeof(StartPreviewRequest))]
[JsonSerializable(typeof(StartPreviewResponse))]
[JsonSerializable(typeof(GetRunProgressRequest))]
[JsonSerializable(typeof(GetRunProgressResponse))]
[JsonSerializable(typeof(GetPreviewPageRequest))]
[JsonSerializable(typeof(GetPreviewPageResponse))]
[JsonSerializable(typeof(StartSyncRequest))]
[JsonSerializable(typeof(StartSyncResponse))]
[JsonSerializable(typeof(ListRecycleRequest))]
[JsonSerializable(typeof(ListRecycleResponse))]
[JsonSerializable(typeof(GetRecycleEntryRequest))]
[JsonSerializable(typeof(GetRecycleEntryResponse))]
[JsonSerializable(typeof(RestoreRecycleEntryRequest))]
[JsonSerializable(typeof(RestoreRecycleEntryResponse))]
[JsonSerializable(typeof(GetTaskConfigRequest))]
[JsonSerializable(typeof(GetTaskConfigResponse))]
[JsonSerializable(typeof(SaveTaskConfigRequest))]
[JsonSerializable(typeof(SaveTaskConfigResponse))]
[JsonSerializable(typeof(DeleteTaskRequest))]
[JsonSerializable(typeof(DeleteTaskResponse))]
[JsonSerializable(typeof(ListConflictsRequest))]
[JsonSerializable(typeof(ListConflictsResponse))]
[JsonSerializable(typeof(GetRecoveryRequest))]
[JsonSerializable(typeof(GetRecoveryResponse))]
[JsonSerializable(typeof(RunRecoveryRequest))]
[JsonSerializable(typeof(RunRecoveryResponse))]
[JsonSerializable(typeof(ListLogsRequest))]
[JsonSerializable(typeof(ListLogsResponse))]
[JsonSerializable(typeof(GetLogTailRequest))]
[JsonSerializable(typeof(GetLogTailResponse))]
[JsonSerializable(typeof(ListCompletedItemsRequest))]
[JsonSerializable(typeof(ListCompletedItemsResponse))]
[JsonSerializable(typeof(GetTaskSettingsRequest))]
[JsonSerializable(typeof(GetTaskSettingsResponse))]
[JsonSerializable(typeof(AddExcludeRuleRequest))]
[JsonSerializable(typeof(AddExcludeRuleResponse))]
[JsonSerializable(typeof(RemoveExcludeRuleRequest))]
[JsonSerializable(typeof(RemoveExcludeRuleResponse))]
public sealed partial class IpcJsonContext : JsonSerializerContext
{
    private static IpcJsonContext? s_relaxed;

    /// <summary>
    /// 线上格式用的上下文：**中文不转义**（与既有 golden 断言一致）。
    ///
    /// 懒加载而不是静态字段初始化：<c>Default</c> 由生成的静态构造器创建，
    /// 写在同一个类里的静态字段初始化器可能先于它执行（实测会 NRE）。
    /// </summary>
    public static IpcJsonContext Relaxed =>
        s_relaxed ??= new(new JsonSerializerOptions(Default.Options!)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
}
