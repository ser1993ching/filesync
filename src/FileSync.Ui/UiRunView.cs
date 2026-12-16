using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>窗口的三个画面。</summary>
public enum UiScreen
{
    /// <summary>任务列表（T4.2 的骨架画面）。</summary>
    TaskList = 0,

    /// <summary>首次同步预览（统计 + 差异明细 + 决策面）。</summary>
    Preview,

    /// <summary>运行进度（预览或执行）。</summary>
    Progress,
}

/// <summary>
/// 「一次运行」在 UI 侧的**纯状态**（T4.3）。
///
/// ### 为什么把它从窗口里抽出来
///
/// 自绘窗口的像素没法在 CI 里断言，但**状态机可以**：
/// 哪些键在哪个画面下有效、越界了要不要换页、二次确认怎么进怎么退、
/// 预览没跑完能不能提交决策 —— 这些全是能穷举断言的规则。
/// 把它们放在这里，窗口就只剩下「按矩形画」与「把按键翻译成调用」。
///
/// ### 硬约束
///
/// <list type="number">
/// <item><b>只持有一页差异</b>：<see cref="Entries"/> 是当前页，翻页就换页；</item>
/// <item><b>不自己算统计</b>：<see cref="Summary"/> 的数字全部来自 Host 的应答；</item>
/// <item><b>不自己判策略可用性</b>：能不能执行由 Host 说了算（未实现的策略 Host 会明确拒绝）。</item>
/// </list>
/// </summary>
public sealed class UiRunView
{
    /// <summary>当前画面。</summary>
    public UiScreen Screen { get; private set; } = UiScreen.TaskList;

    /// <summary>当前运行的运行号（没有运行时为 null）。</summary>
    public string? RunId { get; private set; }

    /// <summary>当前阶段。</summary>
    public IpcRunPhase Phase { get; private set; } = IpcRunPhase.Queued;

    /// <summary>运行是否已结束。</summary>
    public bool Finished => Phase is IpcRunPhase.Completed or IpcRunPhase.Failed or IpcRunPhase.Cancelled;

    /// <summary>预览摘要（Host 给的统计数字，UI 不自己数）。</summary>
    public PreviewSummary? Summary { get; private set; }

    /// <summary>当前页的差异明细。</summary>
    public IReadOnlyList<PreviewEntry> Entries { get; private set; } = [];

    /// <summary>差异总条数（Host 给的数字）。</summary>
    public int TotalEntries { get; private set; }

    /// <summary>当前页的起始下标。</summary>
    public int Offset { get; private set; }

    /// <summary>已选策略（还没选时为 null）。</summary>
    public IpcDecision? Decision { get; private set; }

    /// <summary>是否停在二次确认浮层上。</summary>
    public bool Confirming { get; private set; }

    /// <summary>状态行（一句话说明当前发生了什么）。</summary>
    public string? Status { get; private set; }

    /// <summary>错误行（出问题时显示；与状态行互斥）。</summary>
    public string? Problem { get; private set; }

    /// <summary>已执行的项数（进度画面用）。</summary>
    public long Completed { get; private set; }

    /// <summary>总数（进度画面用；0 = 未知）。</summary>
    public long Total { get; private set; }

    /// <summary>成功 / 失败 / 跳过（执行结束后有值）。</summary>
    public int SucceededCount { get; private set; }

    /// <summary>失败项数。</summary>
    public int FailedCount { get; private set; }

    /// <summary>跳过项数。</summary>
    public int SkippedCount { get; private set; }

    /// <summary>运行开始时间（进度画面算已用时）。</summary>
    public DateTimeOffset? StartedAtUtc { get; private set; }

    /// <summary>运行结束时间。</summary>
    public DateTimeOffset? FinishedAtUtc { get; private set; }

    /// <summary>
    /// 开始一次预览（从任务列表进预览画面）。
    /// </summary>
    /// <param name="runId">Host 给的运行号。</param>
    public void BeginPreview(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        RunId = runId;
        Screen = UiScreen.Preview;
        Phase = IpcRunPhase.Starting;
        Summary = null;
        Entries = [];
        TotalEntries = 0;
        Offset = 0;
        Decision = null;
        Confirming = false;
        Completed = 0;
        Total = 0;
        Problem = null;
        Status = "预览中（只读，不写任何数据）…";
    }

    /// <summary>
    /// 应用一次进度快照。
    /// </summary>
    /// <param name="progress">Host 的进度应答。</param>
    public void ApplyProgress(RunProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        RunId = progress.RunId;
        Phase = progress.Phase;
        Completed = progress.Completed;
        Total = progress.Total;
        SucceededCount = progress.SucceededCount;
        FailedCount = progress.FailedCount;
        SkippedCount = progress.SkippedCount;
        StartedAtUtc = progress.StartedAtUtc;
        FinishedAtUtc = progress.FinishedAtUtc;

        if (progress.Preview is not null)
        {
            Summary = progress.Preview;
        }

        if (progress.Error is { Length: > 0 } error)
        {
            Problem = error;
            Status = null;
        }
        else if (progress.Phase == IpcRunPhase.Completed)
        {
            Status = Screen == UiScreen.Preview
                ? "预览完成：请选择策略后按 Enter 提交。"
                : "执行完成。";
        }
    }

    /// <summary>
    /// 应用预览差异页（Host 给的一页 + 摘要）。
    /// </summary>
    /// <param name="summary">预览摘要。</param>
    /// <param name="entries">本页差异。</param>
    /// <param name="total">差异总条数。</param>
    /// <param name="offset">本页起始下标。</param>
    public void ApplyPreviewPage(PreviewSummary summary, IReadOnlyList<PreviewEntry> entries, int total, int offset)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(entries);

        Summary = summary;
        Entries = entries;
        TotalEntries = total;
        Offset = Math.Max(0, offset);
    }

    /// <summary>
    /// 选择策略（1–5）。
    /// </summary>
    /// <remarks>
    /// **这里不判断策略能不能执行** —— 那是 Host 的事（未实现的策略 Host 会明确拒绝，
    /// UI 如实显示那句话）。UI 若自己先拦一道，用户就永远看不到「为什么不行」。
    /// </remarks>
    public void SelectDecision(IpcDecision decision)
    {
        Decision = decision;
        Problem = null;
        Status = "已选「" + DecisionText(decision) + "」；按 Enter 确认。";
    }

    /// <summary>
    /// 进入二次确认（Enter）。
    /// </summary>
    /// <returns>能不能进入（没选策略、预览没跑完、已经在确认层时返回 false）。</returns>
    public bool BeginConfirm()
    {
        if (Screen != UiScreen.Preview || Decision is not { } decision)
        {
            Status = "先按 1–5 选一个策略，再按 Enter 确认。";
            return false;
        }

        if (Summary is null)
        {
            Status = "预览还没完成，不能提交决策。";
            return false;
        }

        Confirming = true;
        Status = "将按「" + DecisionText(decision) + "」执行本轮；按 Y 确认，按 N 取消。";
        return true;
    }

    /// <summary>取消二次确认（Esc / N）。</summary>
    public void CancelConfirm()
    {
        if (!Confirming)
        {
            return;
        }

        Confirming = false;
        Status = "已取消提交；仍停在预览画面。";
    }

    /// <summary>
    /// 确认提交（Y）—— 返回是否真的提交。
    /// </summary>
    public bool ConfirmSubmit()
    {
        if (!Confirming || Decision is null)
        {
            return false;
        }

        Confirming = false;
        return true;
    }

    /// <summary>切换到进度画面（执行开始）。</summary>
    public void BeginExecute(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        RunId = runId;
        Screen = UiScreen.Progress;
        Phase = IpcRunPhase.Starting;
        Problem = null;
        Status = "执行中…";
    }

    /// <summary>记一条错误（Host 拒绝了请求，或通信失败）。</summary>
    public void Fail(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Problem = message;
        Status = null;
        Confirming = false;
    }

    /// <summary>
    /// 记一条提示（不是错误）。
    ///
    /// 用于「已按不同步放弃本轮」这类**正常结果**：它们必须留在屏幕上给用户看，
    /// 不能因为切回任务列表就被清掉。
    /// </summary>
    public void Notify(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Status = message;
        Problem = null;
    }

    /// <summary>回到任务列表。</summary>
    public void BackToTasks()
    {
        Screen = UiScreen.TaskList;
        Confirming = false;
        Problem = null;
        Decision = null;
    }

    /// <summary>策略的中文名。</summary>
    public static string DecisionText(IpcDecision decision) => decision switch
    {
        IpcDecision.KeepBoth => "全保留",
        IpcDecision.PreferA => "以 A 为准",
        IpcDecision.PreferB => "以 B 为准",
        IpcDecision.NewOnly => "只同步新增",
        IpcDecision.Skip => "不同步",
        _ => "未知策略",
    };

    /// <summary>分类的中文名（差异明细与统计区共用）。</summary>
    public static string CategoryText(PreviewCategory category) => category switch
    {
        PreviewCategory.Same => "相同",
        PreviewCategory.OnlyOnA => "仅A",
        PreviewCategory.OnlyOnB => "仅B",
        PreviewCategory.Different => "不同",
        PreviewCategory.Conflict => "冲突",
        PreviewCategory.Delete => "删除",
        PreviewCategory.Attention => "待人工",
        _ => "未知",
    };
}
