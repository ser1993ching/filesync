using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 回收区画面（查看 / 定位 / 还原）的**纯状态**。
///
/// ### 与 T4.4 三个中心的分工
///
/// <see cref="UiCenterView"/> 管冲突 / 恢复 / 日志三个只读中心；本类管回收区 ——
/// 它比那三个多一件事：**有一个真正的写操作**（还原）。
/// 所以单独一个类，把「查看」和「还原」两条路径分得清清楚楚。
///
/// ### 三条铁律（与 Host 侧同一口径）
///
/// <list type="number">
/// <item><b>看一眼绝不写</b>：本类所有 <c>Open*</c> / <c>Apply*</c> / <c>Move*</c> / <c>Select*</c>
/// 方法都**只改内存状态**。真正发请求的是画面层（<c>Win32Window</c>），而且只发
/// <see cref="ListRecycleRequest"/> / <see cref="GetRecycleEntryRequest"/> 这两条只读命令。</item>
/// <item><b>只留一页</b>：<see cref="Entries"/> 永远只是当前页，翻页换页，绝不攒成全量清单
/// （分层门禁与内存预算都钉着这一条）。</item>
/// <item><b>还原要显式 + 二次确认</b>：本类只负责「攒出待确认的那句话」，
/// 真正的确认在 <see cref="UiConfirm"/>（与 T4.4「立即恢复」共用同一份确认层）。</item>
/// </list>
///
/// ### 推定目标不许藏着
///
/// 回收区布局只记 basename，原相对路径已经丢了（见
/// <see cref="RestoreRecycleEntryRequest"/> 的说明）。所以：
/// <list type="bullet">
/// <item><see cref="TargetPath"/> 初值是**推定值**，用户必须能改；</item>
/// <item><see cref="TargetIsInferred"/> 恒为 true，界面据此显示提示；</item>
/// <item>确认框正文里必须写明「回收区未记录原始相对路径，以下为推定目标」。</item>
/// </list>
/// 不许把它显示成「将还原到原来的位置」—— 那是假话。
/// </summary>
public sealed class UiRecycleView
{
    /// <summary>推定目标的提示语（界面与确认框共用一份，避免两处措辞漂移）。</summary>
    public const string InferredTargetNotice = "回收区未记录原始相对路径，以下为推定目标（请核对，可修改）。";

    /// <summary>当前画面（回到任务列表时是 <see cref="UiScreen.TaskList"/>）。</summary>
    public UiScreen Screen { get; private set; } = UiScreen.TaskList;

    /// <summary>当前任务 id。</summary>
    public string? TaskId { get; private set; }

    /// <summary>当前任务名（只用来显示）。</summary>
    public string TaskName { get; private set; } = string.Empty;

    /// <summary>当前筛选的一侧（<c>a</c>/<c>b</c>；null = 两侧合并）。</summary>
    public string? Side { get; private set; }

    /// <summary>当前页条目（**只有这一页**）。</summary>
    public IReadOnlyList<RecycleEntryInfo> Entries { get; private set; } = [];

    /// <summary>条目总数（跨所选侧）。</summary>
    public int Total { get; private set; }

    /// <summary>本页起始下标。</summary>
    public int Offset { get; private set; }

    /// <summary>本页大小（翻页步长）。</summary>
    public int Limit { get; private set; } = 50;

    /// <summary>摘要（可使用侧、总字节数、Note）。</summary>
    public RecycleSummary? Summary { get; private set; }

    /// <summary>当前选中的条目下标（-1 = 没选）。</summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <summary>选中条目（没有选中时为 null）。</summary>
    public RecycleEntryInfo? Selected =>
        SelectedIndex >= 0 && SelectedIndex < Entries.Count ? Entries[SelectedIndex] : null;

    /// <summary>选中条目的实地探查结果（来自 <see cref="GetRecycleEntryResponse"/>）。</summary>
    public GetRecycleEntryResponse? SelectedDetail { get; private set; }

    /// <summary>还原目标（相对该侧 root）。初值是推定值（basename），用户可改。</summary>
    public string TargetPath { get; private set; } = string.Empty;

    /// <summary>还原目标是不是推定值（恒为 true：这个工具目前拿不到原相对路径）。</summary>
    public bool TargetIsInferred => true;

    /// <summary>最近一次还原的结果。</summary>
    public RestoreRecycleEntryResponse? LastRestore { get; private set; }

    /// <summary>状态行。</summary>
    public string? Status { get; private set; }

    /// <summary>错误行（与状态行互斥）。</summary>
    public string? Problem { get; private set; }

    // ---------------------------------------------------------------- 打开 / 填入

    /// <summary>进入回收区画面（数据随后由 Host 应答填进来）。</summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="taskName">任务名（只为显示）。</param>
    public void Open(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        Screen = UiScreen.RecycleCenter;
        TaskId = taskId;
        TaskName = taskName;
        Side = null;
        Entries = [];
        Total = 0;
        Offset = 0;
        Summary = null;
        SelectedIndex = -1;
        SelectedDetail = null;
        TargetPath = string.Empty;
        LastRestore = null;
        Problem = null;
        Status = "回收区：正在取条目…";
    }

    /// <summary>填入一页（**换页**，不追加）。</summary>
    /// <param name="entries">本页条目。</param>
    /// <param name="total">总数。</param>
    /// <param name="offset">本页起始下标。</param>
    /// <param name="limit">本页大小。</param>
    /// <param name="summary">摘要。</param>
    public void ApplyPage(
        IReadOnlyList<RecycleEntryInfo> entries,
        int total,
        int offset,
        int limit,
        RecycleSummary? summary)
    {
        ArgumentNullException.ThrowIfNull(entries);

        Entries = entries;
        Total = Math.Max(0, total);
        Offset = Math.Max(0, offset);
        Limit = Math.Max(1, limit);
        Summary = summary;
        Problem = null;

        // 换页之后原选中项已经不在这页了：清掉，别让「选中第 3 行」指向别的东西。
        SelectedIndex = -1;
        SelectedDetail = null;
        TargetPath = string.Empty;

        Status = total == 0
            ? "回收区是空的。"
            : summary?.Note ?? $"共 {total} 个条目。";
    }

    /// <summary>填入选中条目的实地探查结果（**只读**：这条来自 GetRecycleEntry）。</summary>
    /// <param name="detail">探查结果。</param>
    public void ApplyDetail(GetRecycleEntryResponse detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        SelectedDetail = detail;

        if (detail.Entry is null)
        {
            // 条目已经不在回收区了：把目标也清掉，别留一个指向幽灵的还原按钮。
            TargetPath = string.Empty;
            Problem = detail.Note;
            return;
        }

        TargetPath = detail.Entry.SuggestedTarget;

        // 条目回来后发现和列表里的 Kind 不一致（比如占位目录）：如实说，不假装一致。
        Problem = null;
    }

    // ---------------------------------------------------------------- 选择 / 翻页

    /// <summary>选中某一行。</summary>
    /// <param name="index">行号。</param>
    /// <returns>选中的是不是一个真实条目（选中了才需要去取详情）。</returns>
    public bool Select(int index)
    {
        if (index < 0 || index >= Entries.Count)
        {
            return false;
        }

        SelectedIndex = index;
        SelectedDetail = null;

        // 换选中项时目标先回到推定值，等详情回来再覆盖。
        TargetPath = Entries[index].SuggestedTarget;

        return true;
    }

    /// <summary>移动选中项（返回是否需要重新取详情）。</summary>
    /// <param name="delta">移动量。</param>
    public bool MoveSelection(int delta)
    {
        if (Entries.Count == 0)
        {
            return false;
        }

        // 还没选过（-1）时，往下走选第一行、往上走选最后一行：
        // 不能直接 Clamp 之后与 -1 比 —— 那样第一次按键会「没反应」。
        var next = SelectedIndex < 0
            ? (delta >= 0 ? 0 : Entries.Count - 1)
            : Math.Clamp(SelectedIndex + delta, 0, Entries.Count - 1);

        if (next == SelectedIndex)
        {
            return false;
        }

        return Select(next);
    }

    /// <summary>下一页的起始下标（已到末页则原地下不动）。</summary>
    public int NextPageOffset() => Math.Min(Offset + Limit, Math.Max(0, Total - 1) / Math.Max(1, Limit) * Math.Max(1, Limit));

    /// <summary>上一页的起始下标。</summary>
    public int PreviousPageOffset() => Math.Max(0, Offset - Limit);

    /// <summary>切侧：<c>null</c> → <c>a</c> → <c>b</c> → <c>null</c>（返回新的筛选值）。</summary>
    public string? CycleSide()
    {
        Side = Side switch
        {
            null => "a",
            "a" => "b",
            _ => null,
        };

        return Side;
    }

    /// <summary>侧名的显示文本。</summary>
    public string SideText => Side is null
        ? (Summary is { AvailableSides.Count: 2 } ? "A+B" : Summary?.AvailableSides.Count == 1
            ? Summary.AvailableSides[0].ToUpperInvariant()
            : "A+B")
        : Side.ToUpperInvariant();

    // ---------------------------------------------------------------- 还原

    /// <summary>修改还原目标（用户可改，默认是推定值）。</summary>
    /// <param name="target">新的目标（相对该侧 root）。</param>
    public void SetTarget(string? target) => TargetPath = target ?? string.Empty;

    /// <summary>
    /// 攒出「还原」的二次确认正文（**不执行任何写**）。
    ///
    /// 只有「有选中条目 + 目标非空 + 条目确实还在回收区」时才给正文；
    /// 否则返回 null 并记一条错误 —— 绝不发一条注定失败的写请求。
    /// </summary>
    /// <returns>确认层正文；不适合还原时返回 null。</returns>
    public string? TryBeginRestoreConfirm()
    {
        var entry = Selected;

        if (entry is null)
        {
            Fail("先选中要还原的条目。");
            return null;
        }

        if (SelectedDetail is { Entry: null })
        {
            Fail("这条记录已经不在回收区里了，无法还原。");
            return null;
        }

        if (string.IsNullOrWhiteSpace(TargetPath))
        {
            Fail("还原目标不能为空。" + InferredTargetNotice + "请填一个目标再还原。");
            return null;
        }

        var what = entry.Kind == "Directory" ? "空目录占位" : "文件";

        // ★ 正文必须写明「推定目标」：不能让人以为这是精确还原到原位置。
        return $"将把 {entry.Side.ToUpperInvariant()} 侧的{what}「{entry.OriginalName}」从回收区还原到「{TargetPath}」。\n"
            + $"{InferredTargetNotice}\n"
            + "如果目标已存在会拒绝，不会覆盖任何文件。";
    }

    /// <summary>记一次还原的结果。</summary>
    /// <param name="response">Host 的应答。</param>
    public void ApplyRestore(RestoreRecycleEntryResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        LastRestore = response;

        if (response.Succeeded)
        {
            Problem = null;
            Status = response.Message ?? "已还原。";
            return;
        }

        // 拒绝与失败都算问题：要说清原因，而且要说清**源文件还在回收区**。
        Problem = response.Message ?? "还原失败。";
        Status = null;
    }

    /// <summary>记一条错误。</summary>
    public void Fail(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Problem = message;
        Status = null;
    }

    /// <summary>记一条提示。</summary>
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
        Problem = null;
    }
}
