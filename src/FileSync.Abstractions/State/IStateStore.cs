namespace FileSync.Abstractions.State;

/// <summary>状态记录类型。</summary>
public enum StateRecordType
{
    Unknown = 0,
    OperationStarted,
    OperationCompleted,
    OperationFailed,
    BaseEntryUpserted,
    BaseEntryRemoved,
    TombstoneRecorded,
    ConflictRecorded,
    ScanCheckpoint,
    TaskMetadata,

    // 文件操作事务状态机（v3 文件操作事务与崩溃恢复 §2）。
    // 追加在末尾以保持既有记录类型的数值不变。
    OperationPrepared,
    OperationTempCreated,
    OperationCopying,
    OperationTempFlushed,
    OperationVerified,
    OperationCommitIntent,
    OperationTargetCommitted,
    OperationBaselineUpdated,

    // 回收区协议（docs/目录同步与事务语义.md §5.2）。
    // OperationRecycled：内容已确认在回收区里（文件删除事务的提交点）。
    // OperationRecyclePlaceholderCreated：本次操作唯一的回收占位目录已建立（目录删除第一步）。
    // OperationSourceRemoved：源空目录已非递归删除（目录删除第二步）。
    // RecycleEntryPurged：保留策略清理了一个回收区条目（审计用）。
    OperationRecycled,
    OperationRecyclePlaceholderCreated,
    OperationSourceRemoved,
    RecycleEntryPurged,

    // 启动恢复器（v3 文件操作事务与崩溃恢复 §5）。
    // RecoveryResolved：恢复已把该操作收敛（补记完成 / 丢弃重试 / 停手重扫）。
    // RecoveryRequired：证据不足，必须人工恢复；恢复器禁止猜测。
    RecoveryResolved,
    RecoveryRequired,

    // 临时文件清理（v3 文件操作事务与崩溃恢复 §6；docs/任务计划.md T1.7）。
    // TemporaryFileDeleted：已证明是孤儿临时文件并删除。
    // TemporaryFileQuarantined：归属存疑，移入隔离区等人工判断（绝不直接删除）。
    TemporaryFileDeleted,
    TemporaryFileQuarantined,

    // 端点可用性与补偿对账（docs/任务计划.md T2.3）。
    // AvailabilityLost：这一轮因为端点不可达而放弃（预算用尽）。**跨轮证据**：
    //   下一轮读到它就必须强制全量扫描并继续禁止破坏性动作。
    // AvailabilityRecovered：一轮健康扫描完成，补偿对账收口（删除权限在再下一轮恢复）。
    // 这两类记录不带 OperationId，恢复器按「非操作记录」跳过，不影响 §5 七行判定。
    AvailabilityLost,
    AvailabilityRecovered,

    // 永久删除审计（docs/任务计划.md T2.3 延伸：逐侧删除策略）。
    // PermanentDeleteRecorded：即将永久删除某个条目时先落审计（路径 / 大小 / 时间 / OperationId）。
    //   「先落审计再删」是有意的：崩溃发生在删除之后时，回收区里什么都不会有，
    //   只剩这条记录能说明「这里原来有什么」。
    PermanentDeleteRecorded,

    // 周期对账（docs/任务计划.md T2.6 第一刀：何时该审计）。
    // FullAuditPerformed：这一轮做了强制全量对账（跨轮证据：下一次从这里起算）。
    // AuditDeferred：这一轮没到审计点，只推进「距上次审计已跑多少轮」。
    // 这两类记录不带 OperationId，恢复器按「非操作记录」跳过，不影响 §5 七行判定。
    FullAuditPerformed,

    // Journal 压缩（work-night-exec/CARD-G-design.md）。
    // JournalCompacted：本文件已压缩，payload 记录边界序号、源记录数与未收敛操作数。
    // 压缩后保留记录的序号会**重编号**（JournalReader 要求连续），此记录的序号是最小值。
    JournalCompacted,
    AuditDeferred,

    // 审计报告保留策略（work-night-exec/CARD-K.md）。
    // AuditReportPurged：「reports/」下一份旧报告即将被清理，**先落这条记录再删**
    //   （与 PermanentDeleteRecorded 同一纪律：删完就没证据了）。
    //   payload：被删文件名 / 理由（count 份数 / age 天数）/ 报告时间 / 长度 / 清理时刻。
    //   压缩时必须留下（见 JournalCompactor.NeverDrop）—— 丢了就等于「删了没证据」。
    AuditReportPurged,

    // 任务状态目录瘦身（待办 #31；WORKLOG §107）。
    // StateArtifactPruned：清理器删掉了状态目录里的一个**本工具自己生成**的产物
    //   （旧扫描索引 / 旧计划文件 / 扫描溢写段）。
    //   payload：绝对路径 / 种类 / 字节数 / 理由（stale-index / over-limit）/ 清理时刻。
    //   「先落这条记录再删」与永久删除审计同一纪律：删完就没证据了。
    //   压缩时必须留下（见 JournalCompactor.NeverDrop）。
    StateArtifactPruned,
}

/// <summary>
/// 追加式状态记录（v3 低内存存储 §2.2）。序列号单调递增，尾部半写可截断到最后一条完整记录。
/// </summary>
public sealed record StateRecord
{
    public required long Sequence { get; init; }

    public required StateRecordType Type { get; init; }

    public required string TaskId { get; init; }

    /// <summary>载荷字节；结构由记录类型决定。</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>CRC32C 或等效校验。</summary>
    public required uint Checksum { get; init; }

    public required DateTimeOffset WrittenAtUtc { get; init; }
}

/// <summary>快照信息。</summary>
public sealed record StateSnapshotInfo
{
    public required long Sequence { get; init; }

    public required string FilePath { get; init; }

    public required long LengthBytes { get; init; }

    public required uint Checksum { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>重放/恢复报告。</summary>
public sealed record StateRecoveryReport
{
    public required bool Healthy { get; init; }

    public required long LastCompleteSequence { get; init; }

    /// <summary>尾部被截断的字节数（半写记录）。</summary>
    public required long TruncatedBytes { get; init; }

    /// <summary>中间损坏位置；非空表示进入只读诊断模式。</summary>
    public long? CorruptAtSequence { get; init; }

    /// <summary>中间损坏的字节偏移；恢复前必须记录这个位置。</summary>
    public long? CorruptAtOffset { get; init; }

    /// <summary>中间损坏原因（供诊断展示）。</summary>
    public string? CorruptReason { get; init; }

    /// <summary>是否必须停机（中间损坏 / 序号不连续），不得继续写入。</summary>
    public bool RequiresReadOnlyDiagnosis { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = [];
}

/// <summary>
/// journal 收敛（压缩）结果。
///
/// 「收敛」= 丢弃已完成操作的过程记录，只保留未收敛操作与必须留存的证据记录。
/// </summary>
public sealed record StateCompactionResult
{
    /// <summary>实现是否支持收敛（内存态实现不支持，返回 false）。</summary>
    public bool Supported { get; init; } = true;

    /// <summary>是否真的重写了 journal（false = 没到阈值或没东西可丢）。</summary>
    public bool Performed { get; init; }

    /// <summary>收敛前的字节数。</summary>
    public long BytesBefore { get; init; }

    /// <summary>收敛后的字节数。</summary>
    public long BytesAfter { get; init; }

    /// <summary>收敛前的记录数。</summary>
    public int RecordsBefore { get; init; }

    /// <summary>收敛后的记录数。</summary>
    public int RecordsAfter { get; init; }

    /// <summary>被整组保留的未收敛操作数。</summary>
    public int UnresolvedOperations { get; init; }
}

/// <summary>
/// 状态存储契约：纯托管 Journal + Snapshot，不引入 SQLite。
/// 状态提交者串行追加；扫描器、哈希器、传输 Worker 不得直接写 Base。
/// </summary>
public interface IStateStore
{
    ValueTask InitializeAsync(CancellationToken ct);

    /// <summary>
    /// 追加一条记录。必须由单一状态提交者串行调用，不得并发写入。
    /// 实现负责分配序号并计算校验和，返回已持久化的记录。
    /// </summary>
    ValueTask<StateRecord> AppendAsync(
        StateRecordType type,
        string taskId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct);

    /// <summary>从指定序号之后重放记录。</summary>
    IAsyncEnumerable<StateRecord> ReplayAsync(long fromSequenceExclusive, CancellationToken ct);

    /// <summary>
    /// 按策略从指定序号之后重放记录。
    ///
    /// 策略只裁剪「内存里物化多少载荷」，不改变记录条数、顺序与校验结果。
    /// 默认实现忽略策略、按 <see cref="ReplayAsync(long, CancellationToken)"/> 全量返回：
    /// 不支持裁剪的状态存储（内存态实现）无需改代码。
    /// </summary>
    IAsyncEnumerable<StateRecord> ReplayAsync(
        long fromSequenceExclusive,
        JournalReplayPolicy policy,
        CancellationToken ct) =>
        ReplayAsync(fromSequenceExclusive, ct);

    ValueTask<StateSnapshotInfo> WriteSnapshotAsync(IAsyncEnumerable<StateRecord> records, CancellationToken ct);

    ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct);

    /// <summary>校验 journal 与 snapshot 一致性，并报告需要恢复的操作。</summary>
    ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct);

    /// <summary>
    /// 按阈值收敛（压缩）journal：丢弃已完成操作的过程记录，保留未收敛操作与证据记录。
    ///
    /// ### 语义约定
    ///
    /// - <paramref name="minBytes"/> &lt;= 0 或文件小于阈值 → 不做重写，只回报现状；
    /// - 收敛**不得**丢未收敛操作的证据，也不得改写已写记录的内容；
    /// - 本方法**可以抛异常**（例如 journal 中间损坏时禁止收敛）：调用方负责降级为「记诊断、跳过」。
    ///
    /// 默认实现返回 <see cref="StateCompactionResult.Supported"/> = false：
    /// 不支持收敛的状态存储（内存态实现）无需改代码。
    /// </summary>
    ValueTask<StateCompactionResult> CompactIfNeededAsync(
        string taskId,
        long minBytes,
        CancellationToken ct) =>
        new(new StateCompactionResult { Supported = false });
}
