using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.State;

namespace FileSync.Engine.Availability;

/// <summary>
/// 端点可用性的**跨轮证据**（T2.3「恢复后补偿对账」，F04/F05）。
///
/// 为什么需要跨轮：进程内的 <see cref="EndpointAvailabilityTracker"/> 只能护住「这一轮」。
/// 真正危险的形态是**下一轮** —— 链路恢复了、扫描「完整」了，于是删除判定被放行，
/// 而服务端数据可能还没回来（实验五：恢复瞬间的错误码仍是 53）。
///
/// 所以断线这件事必须落进 journal：
/// <list type="number">
/// <item>这一轮因不可达而放弃 → 记 <see cref="StateRecordType.AvailabilityLost"/>；</item>
/// <item>下一轮读到它 → **强制全量扫描**（不信任任何 checkpoint/已完成子树）并**继续禁止删除**；</item>
/// <item>该轮健康跑完 → 记 <see cref="StateRecordType.AvailabilityRecovered"/> 收口；</item>
/// <item>**删除权限在再下一轮才恢复**：那一轮的删除判定建立在「刚恢复」的观察上，
/// 多等一轮的代价远小于一次伪删除。</item>
/// </list>
///
/// 记录不带 OperationId —— 恢复器把它当「非操作记录」跳过，不影响规范 §5 的七行判定。
/// 读取成本说明：每轮起始重放一次整本 journal。恢复器本来每轮也要整本重放，
/// 所以这**不引入新的数量级**；journal 压缩/快照是后续任务，到那时这里改成读快照。
/// </summary>
internal static class CompensationMarker
{
    /// <summary>是否有一笔待收口的可用性丢失（= 上一轮或更早因不可达而放弃过）。</summary>
    public static async Task<bool> IsPendingAsync(IStateStore journal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);

        var pending = false;

        // 只看记录类型，不看载荷（2026-12-25 内存优化）：整本重放不必物化载荷。
        await foreach (var record in journal.ReplayAsync(0, JournalReplayPolicy.ValidateOnly, ct).ConfigureAwait(false))
        {
            switch (record.Type)
            {
                case StateRecordType.AvailabilityLost:
                    pending = true;
                    break;
                case StateRecordType.AvailabilityRecovered:
                    pending = false;
                    break;
            }
        }

        return pending;
    }

    /// <summary>记录「这一轮因端点不可达而放弃」。</summary>
    public static ValueTask MarkLostAsync(
        IStateStore journal,
        string taskId,
        string side,
        EndpointErrorKind kind,
        DateTimeOffset at,
        CancellationToken ct) =>
        AppendAsync(
            journal,
            StateRecordType.AvailabilityLost,
            taskId,
            new MarkerPayload(side, kind.ToString(), at),
            ct);

    /// <summary>记录「补偿对账已收口（一轮健康扫描完成）」。</summary>
    public static ValueTask MarkRecoveredAsync(
        IStateStore journal,
        string taskId,
        DateTimeOffset at,
        CancellationToken ct) =>
        AppendAsync(
            journal,
            StateRecordType.AvailabilityRecovered,
            taskId,
            new MarkerPayload(null, null, at),
            ct);

    private static async ValueTask AppendAsync(
        IStateStore journal,
        StateRecordType type,
        string taskId,
        MarkerPayload payload,
        CancellationToken ct) =>
        await journal
            .AppendAsync(type, taskId, JsonSerializer.SerializeToUtf8Bytes(payload, EngineJsonContext.Default.MarkerPayload), ct)
            .ConfigureAwait(false);

    /// <summary>标记载荷（审计用：哪一侧、什么错误、什么时候）。</summary>
    internal sealed record MarkerPayload(string? Side, string? Kind, DateTimeOffset At);
}
