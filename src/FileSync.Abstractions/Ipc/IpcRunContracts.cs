using FileSync.Abstractions.Tasks;

namespace FileSync.Abstractions.Ipc;

/// <summary>
/// UI 决策面可选的策略（<c>docs/UI方案-自绘低内存.md</c> §5 底栏的 1–5）。
///
/// 名称与 <c>docs/PRD.md</c> 的「首轮策略」一致（KeepBoth / PreferA / PreferB / NewOnly / Skip）。
///
/// ★ **当前引擎只实现了 <see cref="KeepBoth"/> 与 <see cref="Skip"/> 的语义**：
/// 计划器（<c>Planner.Map</c>）目前不读 <see cref="ConflictPolicy"/>，
/// 「以 A 为准 / 以 B 为准 / 只同步新增」需要先扩展判定表的语义（规范只读，不能自行改写）。
/// 因此 Host 对未实现的策略**明确拒绝**并给出可读原因，UI 如实显示 ——
/// 绝不「按下了没反应」或「假装按了 KeepBoth」。
/// </summary>
public enum IpcDecision
{
    /// <summary>全保留：冲突时两个版本都留（KeepBoth，引擎当前默认）。</summary>
    KeepBoth = 0,

    /// <summary>以 A 为准（引擎尚未实现，Host 会明确拒绝）。</summary>
    PreferA,

    /// <summary>以 B 为准（引擎尚未实现，Host 会明确拒绝）。</summary>
    PreferB,

    /// <summary>只同步新增：已有文件不覆盖（引擎尚未实现，Host 会明确拒绝）。</summary>
    NewOnly,

    /// <summary>不同步：本轮不执行任何写操作。</summary>
    Skip,
}

/// <summary>预览差异的分类（统计区与差异明细共用同一套口径）。</summary>
public enum PreviewCategory
{
    /// <summary>两侧内容相同（无需处理）。</summary>
    Same = 0,

    /// <summary>仅 A 侧有（需要复制到 B）。</summary>
    OnlyOnA,

    /// <summary>仅 B 侧有（需要复制到 A）。</summary>
    OnlyOnB,

    /// <summary>两侧都有但内容不同（需要更新一侧）。</summary>
    Different,

    /// <summary>冲突：两端都变了且内容不同（KeepBoth 语义下两个版本都保留）。</summary>
    Conflict,

    /// <summary>删除 / 不再同步（两端都删或一侧删除）。</summary>
    Delete,

    /// <summary>不可判定 / 需人工处理（扫描不完整、名称冲突、删除-修改冲突等）。</summary>
    Attention,

    /// <summary>
    /// 被排除规则排除（T4.5）。
    ///
    /// ★ 必须**如实列出来**：用户得看见「这些我跳过了」。
    /// 排除项在判定表里等价于「不存在」—— 不产生任何动作，也**不产生删除结论**。
    /// </summary>
    Excluded,
}

/// <summary>运行种类。</summary>
public enum IpcRunKind
{
    /// <summary>只读预览（首次同步的强制只读步骤）。</summary>
    Preview = 0,

    /// <summary>按决策执行同步。</summary>
    Execute,
}

/// <summary>运行阶段（UI 底栏显示的就是它）。</summary>
public enum IpcRunPhase
{
    /// <summary>已排队，尚未开始。</summary>
    Queued = 0,

    /// <summary>准备中（装配端点、打开 journal）。</summary>
    Starting,

    /// <summary>扫描中。</summary>
    Scanning,

    /// <summary>生成计划中。</summary>
    Planning,

    /// <summary>执行计划中。</summary>
    Executing,

    /// <summary>已完成。</summary>
    Completed,

    /// <summary>失败（原因在 <see cref="RunProgress.Error"/>）。</summary>
    Failed,

    /// <summary>已放弃（用户选择「不同步」或预览被取消）。</summary>
    Cancelled,
}

/// <summary>预览摘要（统计区数字全部来自这里）。</summary>
public sealed record PreviewSummary
{
    /// <summary>
    /// 观察指纹：两侧扫描内容的内容级摘要。
    ///
    /// 决策提交时必须带上它：Host 在真正执行前重新扫描并比对，
    /// 不一致就拒绝（预览已过期），避免「按旧清单执行破坏性操作」。
    /// </summary>
    public required string Fingerprint { get; init; }

    /// <summary>A 侧观察到的条目数。</summary>
    public long ScannedOnA { get; init; }

    /// <summary>B 侧观察到的条目数。</summary>
    public long ScannedOnB { get; init; }

    /// <summary>判定过的路径总数。</summary>
    public long TotalPaths { get; init; }

    /// <summary>两侧内容相同。</summary>
    public int SameCount { get; init; }

    /// <summary>仅 A 侧有。</summary>
    public int OnlyOnACount { get; init; }

    /// <summary>仅 B 侧有。</summary>
    public int OnlyOnBCount { get; init; }

    /// <summary>两侧都有但内容不同。</summary>
    public int DifferentCount { get; init; }

    /// <summary>冲突（两端都变了且内容不同）。</summary>
    public int ConflictCount { get; init; }

    /// <summary>删除 / 不再同步。</summary>
    public int DeleteCount { get; init; }

    /// <summary>不可判定 / 需人工处理。</summary>
    public int AttentionCount { get; init; }

    /// <summary>目录项数（文件的子集，单独计数便于展示）。</summary>
    public int DirectoryCount { get; init; }

    /// <summary>
    /// 被排除规则排除的项数（T4.5）。
    ///
    /// 单列一个计数（不混进「待人工」）：排除是用户主动不看的东西，
    /// 混在一起会让「有 N 项需要人工处理」这类话产生歧义。
    /// </summary>
    public int ExcludedCount { get; init; }
}

/// <summary>预览差异明细的一行（一页 ≤ 100 行，UI 只保留当前页）。</summary>
public sealed record PreviewEntry
{
    /// <summary>相对路径。</summary>
    public required string Path { get; init; }

    /// <summary>分类。</summary>
    public required PreviewCategory Category { get; init; }

    /// <summary>是否是目录。</summary>
    public bool IsDirectory { get; init; }

    /// <summary>A 侧长度（字节）；A 侧不存在时为 0。</summary>
    public long LengthA { get; init; }

    /// <summary>B 侧长度（字节）；B 侧不存在时为 0。</summary>
    public long LengthB { get; init; }

    /// <summary>A 侧修改时间。</summary>
    public DateTimeOffset? ModifiedA { get; init; }

    /// <summary>B 侧修改时间。</summary>
    public DateTimeOffset? ModifiedB { get; init; }

    /// <summary>A 侧内容摘要前缀（十六进制，8 位）。</summary>
    public string? HashA { get; init; }

    /// <summary>B 侧内容摘要前缀（十六进制，8 位）。</summary>
    public string? HashB { get; init; }
}

/// <summary>一次运行的进度快照（UI 每 0.4 秒取一次）。</summary>
public sealed record RunProgress
{
    /// <summary>运行号。</summary>
    public required string RunId { get; init; }

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>运行种类。</summary>
    public required IpcRunKind Kind { get; init; }

    /// <summary>当前阶段。</summary>
    public required IpcRunPhase Phase { get; init; }

    /// <summary>是否已结束（成功、失败或放弃）。</summary>
    public bool Finished { get; init; }

    /// <summary>已完成条目数（按阶段含义不同：计划项数 / 已执行项数）。</summary>
    public long Completed { get; init; }

    /// <summary>已知总数（0 = 未知，例如扫描阶段）。</summary>
    public long Total { get; init; }

    /// <summary>开始时间。</summary>
    public required DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>结束时间（未结束为 null）。</summary>
    public DateTimeOffset? FinishedAtUtc { get; init; }

    /// <summary>失败原因（失败时非空）。</summary>
    public string? Error { get; init; }

    /// <summary>预览摘要（预览运行完成后有值）。</summary>
    public PreviewSummary? Preview { get; init; }

    /// <summary>已执行成功 / 失败 / 跳过（执行运行结束后有值）。</summary>
    public int SucceededCount { get; init; }

    /// <summary>失败项数。</summary>
    public int FailedCount { get; init; }

    /// <summary>跳过项数。</summary>
    public int SkippedCount { get; init; }

    /// <summary>只读诊断报告（运行因权限不足失败时才有值；见 <see cref="ReadOnlyAccessReport"/>）。</summary>
    public IReadOnlyList<ReadOnlyAccessReport>? ReadOnlyAccess { get; init; }
}

/// <summary>
/// 只读诊断：某个同步根下「能够访问（列得出 / 读得到）但没有写入权限」的文件清单。
///
/// 运行因权限不足失败时由 Host 填写，UI 在失败提示之外明确告诉用户是哪些文件只读 ——
/// 而不是一句笼统的「目录不可写或权限不足」。
/// </summary>
public sealed record ReadOnlyAccessReport
{
    /// <summary>同步根所在侧（<c>"a"</c> / <c>"b"</c>）。</summary>
    public required string Side { get; init; }

    /// <summary>该侧同步根路径。</summary>
    public required string Root { get; init; }

    /// <summary>同步根能否枚举（可访问）。</summary>
    public bool RootReadable { get; init; }

    /// <summary>同步根能否创建文件（可写）。</summary>
    public bool RootWritable { get; init; }

    /// <summary>可访问但不可写的文件（最多 <c>ReadOnlyEndpointInspector.MaxListedFiles</c> 项）。</summary>
    public IReadOnlyList<ReadOnlyFileEntry> Files { get; init; } = [];

    /// <summary>是否因数量上限被截断（只列出了前若干项）。</summary>
    public bool Truncated { get; init; }
}

/// <summary>一个「能访问但没有写入权限」的文件。</summary>
public sealed record ReadOnlyFileEntry
{
    /// <summary>相对同步根的路径（<c>/</c> 分隔）。</summary>
    public required string Path { get; init; }

    /// <summary>判定为不可写的原因（可读的中文描述）。</summary>
    public required string Reason { get; init; }
}

/// <summary>请求启动一次只读预览。</summary>
public sealed record StartPreviewRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "StartPreview";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
}

/// <summary>启动预览的应答。</summary>
public sealed record StartPreviewResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "StartPreview";

    /// <summary>运行号（拿它去轮询进度与取差异页）。</summary>
    public string? RunId { get; init; }

    /// <summary>是否已受理。</summary>
    public bool Accepted { get; init; }
}

/// <summary>请求查询运行进度。</summary>
public sealed record GetRunProgressRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetRunProgress";

    /// <summary>运行号。</summary>
    public required string RunId { get; init; }
}

/// <summary>运行进度应答。</summary>
public sealed record GetRunProgressResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetRunProgress";

    /// <summary>进度快照。</summary>
    public RunProgress? Progress { get; init; }
}

/// <summary>请求取预览差异的一页。</summary>
public sealed record GetPreviewPageRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetPreviewPage";

    /// <summary>运行号。</summary>
    public required string RunId { get; init; }

    /// <summary>起始下标。</summary>
    public int Offset { get; init; }

    /// <summary>本页最多多少条。</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>预览差异页应答。</summary>
public sealed record GetPreviewPageResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetPreviewPage";

    /// <summary>本页差异。</summary>
    public PagedResult<PreviewEntry> Page { get; init; } = new()
    {
        Items = [],
        TotalCount = 0,
        Offset = 0,
        Limit = 0,
    };

    /// <summary>预览摘要（统计区数字）。</summary>
    public PreviewSummary? Summary { get; init; }
}

/// <summary>请求按决策执行同步。</summary>
public sealed record StartSyncRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "StartSync";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>预览运行的运行号（决策必须基于某次预览）。</summary>
    public required string PreviewRunId { get; init; }

    /// <summary>预览给出的观察指纹（Host 执行前重新扫描并比对）。</summary>
    public required string Fingerprint { get; init; }

    /// <summary>用户选择的策略。</summary>
    public required IpcDecision Decision { get; init; }
}

/// <summary>启动同步的应答。</summary>
public sealed record StartSyncResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "StartSync";

    /// <summary>运行号。</summary>
    public string? RunId { get; init; }

    /// <summary>是否已受理（「不同步」时为 false，且没有任何写操作）。</summary>
    public bool Accepted { get; init; }
}
