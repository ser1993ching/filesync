namespace FileSync.Abstractions.State;

/// <summary>
/// journal 重放时的「载荷物化」策略。
///
/// ### 为什么需要（2026-12-25 内存优化）
///
/// 启动序列会把 journal **整本重放 4 次**（健康检查、恢复索引、审计标记、补偿标记），
/// 每条记录都要走「body 拷贝 → payload 再拷贝 → JSON 反序列化」。
/// 实测：1.2 万条记录的 journal，单次整本重放约 13.7 MB 分配，4 次就是 55 MB 白扔的内存。
///
/// 实际上多数消费方只看**记录类型**，或者只看少数几种类型的载荷。
/// 策略让这些消费方不必为用不到的载荷付出物化成本。
///
/// ### 口径
///
/// 策略只影响「内存里物化多少内容」，**不影响**读取顺序、记录条数、序号连续性校验与 CRC 校验：
/// 被策略跳过的载荷一律为空，读到的记录类型与序号完全一致。
/// 因此它不会改变任何恢复判定结果。
/// </summary>
public sealed record JournalReplayPolicy
{
    /// <summary>默认策略：任务号与载荷全部物化（与优化前行为一致）。</summary>
    public static JournalReplayPolicy All { get; } = new();

    /// <summary>
    /// 只校验不物化：任务号与载荷都为空。
    /// 用于 journal 健康检查（只看记录类型与校验和是否合法）。
    /// </summary>
    public static JournalReplayPolicy ValidateOnly { get; } = new()
    {
        MaterializeTaskId = false,
        MaterializePayload = false,
    };

    /// <summary>是否物化任务号。</summary>
    public bool MaterializeTaskId { get; init; } = true;

    /// <summary>是否物化载荷。</summary>
    public bool MaterializePayload { get; init; } = true;

    /// <summary>
    /// 载荷类型过滤：非 null 时，只有该委托返回 <c>true</c> 的记录类型才物化载荷；
    /// 其余记录的载荷为空。
    /// </summary>
    public Func<StateRecordType, bool>? PayloadTypeFilter { get; init; }

    /// <summary>
    /// 构造「只物化指定类型载荷」的策略（其余记录只带类型与序号）。
    /// </summary>
    /// <param name="types">需要载荷的记录类型。</param>
    /// <param name="materializeTaskId">是否物化任务号（不需要就置 false，省一次字符串分配）。</param>
    public static JournalReplayPolicy PayloadTypes(IEnumerable<StateRecordType> types, bool materializeTaskId = true)
    {
        ArgumentNullException.ThrowIfNull(types);

        var set = new HashSet<StateRecordType>(types);
        return new JournalReplayPolicy
        {
            MaterializeTaskId = materializeTaskId,
            PayloadTypeFilter = set.Contains,
        };
    }
}
