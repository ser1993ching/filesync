using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSync.Host.Ipc;

/// <summary>
/// Host 侧独有的 IPC 线上类型（<see cref="IpcRequestEnvelope"/> / <see cref="ErrorResponse"/>）
/// 的源生成上下文；与 <see cref="FileSync.Abstractions.Ipc.IpcJsonContext"/> 合起来覆盖整条协议。
/// 格式与 <see cref="FileSync.Abstractions.Ipc.IpcJsonContext"/> 完全一致（同一套选项）。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(IpcRequestEnvelope))]
[JsonSerializable(typeof(ErrorResponse))]
internal sealed partial class HostIpcJsonContext : JsonSerializerContext
{
    private static HostIpcJsonContext? s_relaxed;

    /// <summary>线上格式用的上下文：中文不转义（懒加载，理由见 <c>IpcJsonContext.Relaxed</c>）。</summary>
    public static HostIpcJsonContext Relaxed =>
        s_relaxed ??= new(new JsonSerializerOptions(Default.Options!)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
}
