using System.Text.Json;
using FileSync.Abstractions.State;

namespace FileSync.Engine.Audit;

/// <summary>
/// 审计状态的**跨轮证据**（T2.6 第一刀）。
///
/// 为什么落 journal 而不是任务 metadata：
/// <list type="number">
/// <item>这是**引擎级**的运行事实（哪一轮审计过），不是用户配置 ——
/// 放进任务定义会让「任务」与「运行历史」混在一起；</item>
/// <item>引擎每轮本来就要重放一遍 journal 读补偿对账状态（T2.3），
/// 审计状态走同一条路，不引入新的数量级，也不新增存储概念；</item>
/// <item>journal 是追加式的：崩溃时最多丢「最后一轮没记上」，
/// 代价是「下一轮还会审计一次」，而不是「状态被写坏」。</item>
/// </list>
///
/// 记录类型（<see cref="StateRecordType.FullAuditPerformed"/> / <see cref="StateRecordType.AuditDeferred"/>）
/// 不带 OperationId：恢复器按「非操作记录」跳过，不影响 v3 §5 的七行判定。
/// </summary>
public static class AuditMarker
{
    /// <summary>读出当前审计状态（重放整本 journal，取最后一条相关记录）。</summary>
    public static async Task<AuditState> ReadStateAsync(IStateStore journal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);

        var state = AuditState.Never;

        // 审计只关心两种记录的载荷（2026-12-25 内存优化）：
        // 整本重放时不再为其它上万条记录物化载荷。
        var policy = JournalReplayPolicy.PayloadTypes(
            [StateRecordType.FullAuditPerformed, StateRecordType.AuditDeferred],
            materializeTaskId: false);

        await foreach (var record in journal.ReplayAsync(0, policy, ct).ConfigureAwait(false))
        {
            switch (record.Type)
            {
                case StateRecordType.FullAuditPerformed:
                    {
                        var payload = Deserialize(record);
                        if (payload is not null)
                        {
                            // 审计完成：轮次归零，从这一刻重新算。
                            state = new AuditState { LastAuditUtc = payload.At, RunsSinceLastAudit = 0 };
                        }

                        break;
                    }

                case StateRecordType.AuditDeferred:
                    {
                        var payload = Deserialize(record);
                        if (payload is not null)
                        {
                            // 没到审计点：只推进轮次计数。
                            state = state with { RunsSinceLastAudit = payload.Runs };
                        }

                        break;
                    }
            }
        }

        return state;
    }

    /// <summary>记录「这一轮做了强制全量对账」。</summary>
    public static ValueTask MarkAuditPerformedAsync(
        IStateStore journal,
        string taskId,
        DateTimeOffset at,
        int runsBefore,
        string reason,
        CancellationToken ct) =>
        AppendAsync(
            journal,
            StateRecordType.FullAuditPerformed,
            taskId,
            new AuditPayload(at, runsBefore, reason),
            ct);

    /// <summary>记录「这一轮没到审计点」。</summary>
    public static ValueTask MarkDeferredAsync(
        IStateStore journal,
        string taskId,
        DateTimeOffset at,
        int runs,
        CancellationToken ct) =>
        AppendAsync(
            journal,
            StateRecordType.AuditDeferred,
            taskId,
            new AuditPayload(at, runs, null),
            ct);

    private static async ValueTask AppendAsync(
        IStateStore journal,
        StateRecordType type,
        string taskId,
        AuditPayload payload,
        CancellationToken ct) =>
        await journal
            .AppendAsync(type, taskId, JsonSerializer.SerializeToUtf8Bytes(payload, EngineJsonContext.Default.AuditPayload), ct)
            .ConfigureAwait(false);

    private static AuditPayload? Deserialize(StateRecord record)
    {
        try
        {
            return JsonSerializer.Deserialize(record.Payload.Span, EngineJsonContext.Default.AuditPayload);
        }
        catch (JsonException)
        {
            // 载荷坏掉不能带崩整轮：审计状态只是「什么时候查一次」的提示，
            // 读不出来就当「状态未知」（→ 从未审计过 → 本轮审计一次），绝不猜。
            return null;
        }
    }

    /// <summary>标记载荷（审计用：什么时候、隔了几轮、为什么）。</summary>
    internal sealed record AuditPayload(DateTimeOffset At, int Runs, string? Reason);
}
