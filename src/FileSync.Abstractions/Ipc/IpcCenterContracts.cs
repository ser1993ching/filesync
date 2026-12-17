namespace FileSync.Abstractions.Ipc;

/// <summary>
/// 冲突中心 / 恢复中心 / 日志的契约（T4.4）。
///
/// ### 三者共同的红线
///
/// <list type="number">
/// <item><b>只读</b>：这三个中心**只展示**，不替用户改基线、不删文件、不还原数据；
/// 唯一带写操作的命令是 <see cref="RunRecoveryRequest"/>，而它跑的是与 CLI <c>recover</c>
/// <b>同一段</b>恢复代码（引擎负责全部不变量）。</item>
/// <item><b>分页</b>：冲突、恢复条目都分页返回；UI 永远只拿一页。</item>
/// <item><b>说真话</b>：冲突中心展示的是**当前策略下实际会怎么做**，
/// 不是「理论上可以怎么做」——引擎只实现了 KeepBoth，其余策略无语义，
/// 中心里必须写明这一点，而不是摆一排按不动的按钮。</item>
/// </list>
/// </summary>

/// <summary>一条冲突（两侧内容不同且都改过）。</summary>
public sealed record ConflictEntry
{
    /// <summary>相对路径。</summary>
    public required string Path { get; init; }

    /// <summary>A 侧长度（字节）。</summary>
    public long LengthA { get; init; }

    /// <summary>B 侧长度（字节）。</summary>
    public long LengthB { get; init; }

    /// <summary>A 侧内容摘要前缀。</summary>
    public string? HashA { get; init; }

    /// <summary>B 侧内容摘要前缀。</summary>
    public string? HashB { get; init; }

    /// <summary>A 侧修改时间。</summary>
    public DateTimeOffset? ModifiedA { get; init; }

    /// <summary>B 侧修改时间。</summary>
    public DateTimeOffset? ModifiedB { get; init; }

    /// <summary>冲突落点侧（a / b）。</summary>
    public required string TargetSide { get; init; }

    /// <summary>
    /// 旧版本会被改名成的**冲突副本文件名**（KeepBoth 语义下真实使用的那个名字）。
    ///
    /// 给具体名字而不是「会保留一份副本」：用户要能自己去找那个文件。
    /// </summary>
    public required string ConflictCopyName { get; init; }

    /// <summary>当前策略下**实际会怎么做**（一句人话）。</summary>
    public required string ActualAction { get; init; }
}

/// <summary>当前冲突策略的说明（冲突中心的抬头）。</summary>
public sealed record ConflictPolicyInfo
{
    /// <summary>策略名（如「全保留（KeepBoth）」）。</summary>
    public required string Name { get; init; }

    /// <summary>该策略在引擎里是否真的可用。</summary>
    public required bool Available { get; init; }

    /// <summary>可用时的说明；不可用时写清「为什么不可用」。</summary>
    public required string Note { get; init; }
}

/// <summary>请求列出冲突。</summary>
public sealed record ListConflictsRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "ListConflicts";

    /// <summary>预览运行的运行号（冲突来自那一轮的判定结果）。</summary>
    public required string RunId { get; init; }

    /// <summary>起始下标。</summary>
    public int Offset { get; init; }

    /// <summary>本页最多多少条。</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>冲突列表应答。</summary>
public sealed record ListConflictsResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "ListConflicts";

    /// <summary>本页冲突。</summary>
    public PagedResult<ConflictEntry> Page { get; init; } = new()
    {
        Items = [],
        TotalCount = 0,
        Offset = 0,
        Limit = 0,
    };

    /// <summary>当前策略说明。</summary>
    public ConflictPolicyInfo? Policy { get; init; }
}

/// <summary>一条未完成的操作（崩溃留下的半截操作）。</summary>
public sealed record RecoveryEntry
{
    /// <summary>操作编号（与回收区路径、临时文件名一致）。</summary>
    public required string OperationId { get; init; }

    /// <summary>相对路径（目标路径）。</summary>
    public required string Path { get; init; }

    /// <summary>目标侧（a / b）。</summary>
    public required string Side { get; init; }

    /// <summary>动作类型（Copy / DeleteToRecycle / CreateDirectory …）。</summary>
    public required string Action { get; init; }

    /// <summary>journal 里最后一条记录类型（人话）。</summary>
    public required string LastRecord { get; init; }

    /// <summary>临时文件路径（journal 里有记录时）。</summary>
    public string? TempPath { get; init; }

    /// <summary>回收位置（journal 里有记录时）。</summary>
    public string? RecyclePath { get; init; }

    /// <summary>冲突副本路径（KeepBoth 的旧版本落点）。</summary>
    public string? AlternateTargetPath { get; init; }

    /// <summary>一句话说明这条操作现在是什么状态。</summary>
    public required string Note { get; init; }
}

/// <summary>恢复中心的摘要。</summary>
public sealed record RecoverySummary
{
    /// <summary>未完成的操作数。</summary>
    public int PendingCount { get; init; }

    /// <summary>载荷不可读、无法归属到具体操作的记录数（证据不足，需人工）。</summary>
    public int UnreadableRecordCount { get; init; }

    /// <summary>隔离区里的条目数（归属存疑，等人工判断）。</summary>
    public int QuarantineCount { get; init; }

    /// <summary>一行说明。</summary>
    public required string Note { get; init; }
}

/// <summary>请求查看恢复中心。</summary>
public sealed record GetRecoveryRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetRecovery";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>起始下标。</summary>
    public int Offset { get; init; }

    /// <summary>本页最多多少条。</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>恢复中心应答。</summary>
public sealed record GetRecoveryResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetRecovery";

    /// <summary>本页未完成操作。</summary>
    public PagedResult<RecoveryEntry> Page { get; init; } = new()
    {
        Items = [],
        TotalCount = 0,
        Offset = 0,
        Limit = 0,
    };

    /// <summary>摘要。</summary>
    public RecoverySummary? Summary { get; init; }
}

/// <summary>请求立即执行一次恢复（**唯一的写操作**，需用户确认）。</summary>
public sealed record RunRecoveryRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "RunRecovery";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
}

/// <summary>一次恢复的结果。</summary>
public sealed record RecoveryRunReport
{
    /// <summary>journal 是否健康。</summary>
    public required bool JournalHealthy { get; init; }

    /// <summary>未完成操作数（判定前）。</summary>
    public required int PendingCount { get; init; }

    /// <summary>已收敛的操作数。</summary>
    public required int ResolvedCount { get; init; }

    /// <summary>可重试（需重新执行 / 重扫）的操作数。</summary>
    public required int RetryableCount { get; init; }

    /// <summary>需人工恢复的操作数。</summary>
    public required int ManualCount { get; init; }

    /// <summary>是否推进了基线。</summary>
    public required bool BaseAdvanced { get; init; }

    /// <summary>逐项结果（**有界**：最多若干条，防止一次应答变成全量清单）。</summary>
    public IReadOnlyList<RecoveryEntry> Outcomes { get; init; } = [];

    /// <summary>诊断信息。</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>一句结论。</summary>
    public required string Message { get; init; }
}

/// <summary>立即恢复的应答。</summary>
public sealed record RunRecoveryResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "RunRecovery";

    /// <summary>恢复报告。</summary>
    public RecoveryRunReport? Report { get; init; }
}

/// <summary>一个日志文件。</summary>
public sealed record LogFileInfo
{
    /// <summary>文件名（**只是文件名**，不含目录；Host 会校验它落在任务的日志目录内）。</summary>
    public required string Name { get; init; }

    /// <summary>长度（字节）。</summary>
    public long LengthBytes { get; init; }

    /// <summary>最后修改时间。</summary>
    public DateTimeOffset LastWriteTimeUtc { get; init; }
}

/// <summary>请求列出任务日志。</summary>
public sealed record ListLogsRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "ListLogs";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
}

/// <summary>任务日志列表应答。</summary>
public sealed record ListLogsResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "ListLogs";

    /// <summary>日志文件（按最后修改时间倒序）。</summary>
    public IReadOnlyList<LogFileInfo> Files { get; init; } = [];
}

/// <summary>请求读日志尾部。</summary>
public sealed record GetLogTailRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetLogTail";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>日志文件名（只是文件名，不含目录）。</summary>
    public required string FileName { get; init; }

    /// <summary>要读多少行（尾部）。</summary>
    public int Lines { get; init; } = 200;
}

/// <summary>日志尾部应答。</summary>
public sealed record GetLogTailResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetLogTail";

    /// <summary>文件名。</summary>
    public string? FileName { get; init; }

    /// <summary>尾部若干行（**从旧到新**）。</summary>
    public IReadOnlyList<string> Lines { get; init; } = [];

    /// <summary>本次返回的行数（文件更长时被截断，见 <see cref="Truncated"/>）。</summary>
    public int TotalLines { get; init; }

    /// <summary>文件比返回的行数更长（说明这是尾部，不是全文）。</summary>
    public bool Truncated { get; init; }
}

/// <summary>一条已完成的操作（来自 journal 的 <c>OperationCompleted</c> 记录）。</summary>
public sealed record CompletedItem
{
    /// <summary>操作编号。</summary>
    public required string OperationId { get; init; }

    /// <summary>相对路径。</summary>
    public required string Path { get; init; }

    /// <summary>执行侧（a / b）。</summary>
    public required string Side { get; init; }

    /// <summary>动作类型（Copy / DeleteToRecycle / CreateDirectory …）。</summary>
    public required string Action { get; init; }

    /// <summary>完成时间（journal 记录的写入时间，UTC）。</summary>
    public required DateTimeOffset CompletedAtUtc { get; init; }
}

/// <summary>请求列出最近完成的操作（**只读**，有界）。</summary>
public sealed record ListCompletedItemsRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "ListCompletedItems";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>最多返回多少条（最近的优先；上限 500）。</summary>
    public int Limit { get; init; } = 100;
}

/// <summary>最近完成项列表应答。</summary>
public sealed record ListCompletedItemsResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "ListCompletedItems";

    /// <summary>最近完成的操作（**新 → 旧**，最多 limit 条）。</summary>
    public IReadOnlyList<CompletedItem> Items { get; init; } = [];

    /// <summary>journal 里 <c>OperationCompleted</c> 记录的总数（数字，不是清单）。</summary>
    public int TotalCount { get; init; }

    /// <summary>因为 limit 截断（只返回最近的一部分）。</summary>
    public bool Truncated { get; init; }

    /// <summary>一行说明。</summary>
    public string? Note { get; init; }
}
