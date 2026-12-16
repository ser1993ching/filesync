using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>预览跑完之后要去的中心。</summary>
public enum CenterTarget
{
    /// <summary>不去（停在预览画面）。</summary>
    None = 0,

    /// <summary>冲突中心（冲突来自那一轮的判定结果）。</summary>
    Conflicts,
}

/// <summary>
/// 三个中心的**纯状态**：冲突中心 / 恢复中心 / 日志（T4.4）。
///
/// ### 与 T4.3 的 <see cref="UiRunView"/> 的分工
///
/// <list type="bullet">
/// <item><see cref="UiRunView"/> 管「一次运行」（预览 → 决策 → 进度）；</item>
/// <item>本类管「三个中心」的页面数据（冲突页、恢复页、日志页）。</item>
/// </list>
///
/// 两者共享同一个 <see cref="UiScreen"/> 枚举与同一份二次确认状态（<see cref="UiConfirm"/>）。
///
/// ### 硬约束
///
/// <list type="number">
/// <item><b>只留一页</b>：冲突与恢复条目都是分页拿的，翻页就换页；</item>
/// <item><b>不自己算</b>：统计数字、策略说明、结论全部来自 Host 的应答；</item>
/// <item><b>不暗示不存在的策略</b>：冲突中心展示的是「当前策略下实际会怎么做」，
/// 策略说明由 Host 给（引擎只实现了 KeepBoth，Host 会明说）。</item>
/// </list>
/// </summary>
public sealed class UiCenterView
{
    /// <summary>当前画面。</summary>
    public UiScreen Screen { get; private set; } = UiScreen.TaskList;

    /// <summary>当前中心的任务 id。</summary>
    public string? TaskId { get; private set; }

    /// <summary>当前中心的任务名（只用来显示）。</summary>
    public string TaskName { get; private set; } = string.Empty;

    /// <summary>冲突页条目（**当前页**）。</summary>
    public IReadOnlyList<ConflictEntry> Conflicts { get; private set; } = [];

    /// <summary>冲突总数。</summary>
    public int ConflictTotal { get; private set; }

    /// <summary>冲突页起始下标。</summary>
    public int ConflictOffset { get; private set; }

    /// <summary>当前策略说明（Host 给的）。</summary>
    public ConflictPolicyInfo? Policy { get; private set; }

    /// <summary>恢复页条目（**当前页**）。</summary>
    public IReadOnlyList<RecoveryEntry> Recoveries { get; private set; } = [];

    /// <summary>恢复条目总数。</summary>
    public int RecoveryTotal { get; private set; }

    /// <summary>恢复页起始下标。</summary>
    public int RecoveryOffset { get; private set; }

    /// <summary>恢复中心摘要。</summary>
    public RecoverySummary? RecoverySummary { get; private set; }

    /// <summary>最近一次「立即恢复」的报告。</summary>
    public RecoveryRunReport? LastRecoveryReport { get; private set; }

    /// <summary>日志文件列表。</summary>
    public IReadOnlyList<LogFileInfo> LogFiles { get; private set; } = [];

    /// <summary>当前选中的日志文件下标（-1 = 没选）。</summary>
    public int LogFileIndex { get; private set; } = -1;

    /// <summary>当前日志文件的尾部若干行。</summary>
    public IReadOnlyList<string> LogLines { get; private set; } = [];

    /// <summary>日志内容的显示起点（向下滚）。</summary>
    public int LogLineOffset { get; private set; }

    /// <summary>状态行。</summary>
    public string? Status { get; private set; }

    /// <summary>错误行（与状态行互斥）。</summary>
    public string? Problem { get; private set; }

    /// <summary>进入冲突中心（数据随后由 Host 应答填进来）。</summary>
    public void OpenConflicts(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        Screen = UiScreen.ConflictCenter;
        TaskId = taskId;
        TaskName = taskName;
        Conflicts = [];
        ConflictTotal = 0;
        ConflictOffset = 0;
        Policy = null;
        Problem = null;
        Status = "冲突中心：正在取冲突列表…";
    }

    /// <summary>只打开冲突中心画面（不填数据；用于「没有可用预览」的情形）。</summary>
    public void OpenConflictShell()
    {
        Screen = UiScreen.ConflictCenter;
        Problem = "没有可用的预览运行，请先按 Enter 跑一次预览。";
        Status = null;
    }

    /// <summary>填入冲突页。</summary>
    public void ApplyConflicts(
        IReadOnlyList<ConflictEntry> entries,
        int total,
        int offset,
        ConflictPolicyInfo? policy)
    {
        ArgumentNullException.ThrowIfNull(entries);

        Conflicts = entries;
        ConflictTotal = total;
        ConflictOffset = Math.Max(0, offset);
        Policy = policy;
        Problem = null;
        Status = total == 0
            ? "当前策略下没有需要人工处理的冲突。"
            : $"共 {total} 处冲突；下面是「当前策略下实际会怎么做」。";
    }

    /// <summary>进入恢复中心。</summary>
    public void OpenRecovery(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        Screen = UiScreen.RecoveryCenter;
        TaskId = taskId;
        TaskName = taskName;
        Recoveries = [];
        RecoveryTotal = 0;
        RecoveryOffset = 0;
        RecoverySummary = null;
        Problem = null;
        Status = "恢复中心：正在取未完成操作…";
    }

    /// <summary>填入恢复页。</summary>
    public void ApplyRecovery(
        IReadOnlyList<RecoveryEntry> entries,
        int total,
        int offset,
        RecoverySummary? summary)
    {
        ArgumentNullException.ThrowIfNull(entries);

        Recoveries = entries;
        RecoveryTotal = total;
        RecoveryOffset = Math.Max(0, offset);
        RecoverySummary = summary;
        Problem = null;
        Status = summary?.Note;
    }

    /// <summary>记一次「立即恢复」的结果。</summary>
    public void ApplyRecoveryReport(RecoveryRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        LastRecoveryReport = report;
        Problem = report.ManualCount > 0 || !report.JournalHealthy ? report.Message : null;
        Status = report.Message;
    }

    /// <summary>进入日志画面。</summary>
    public void OpenLogs(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        Screen = UiScreen.LogView;
        TaskId = taskId;
        TaskName = taskName;
        LogFiles = [];
        LogFileIndex = -1;
        LogLines = [];
        LogLineOffset = 0;
        Problem = null;
        Status = "日志：正在列文件…";
    }

    /// <summary>填入日志文件列表。</summary>
    public void ApplyLogFiles(IReadOnlyList<LogFileInfo> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        LogFiles = files;
        LogFileIndex = files.Count > 0 ? 0 : -1;
        LogLines = [];
        LogLineOffset = 0;
        Problem = null;
        Status = files.Count == 0 ? "这个任务还没有日志文件。" : $"共 {files.Count} 个日志文件。";
    }

    /// <summary>填入日志尾部。</summary>
    public void ApplyLogLines(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        LogLines = lines;
        LogLineOffset = 0;
        Problem = null;
        Status = lines.Count == 0 ? "（空文件）" : $"尾部 {lines.Count} 行。";
    }

    /// <summary>选中某个日志文件（返回是否选中了）。</summary>
    public bool SelectLogFile(int index)
    {
        if (index < 0 || index >= LogFiles.Count)
        {
            return false;
        }

        LogFileIndex = index;
        return true;
    }

    /// <summary>移动日志文件选中项（返回是否需要重新取尾部）。</summary>
    public bool MoveLogFile(int delta)
    {
        if (LogFiles.Count == 0)
        {
            return false;
        }

        var next = Math.Clamp(LogFileIndex + delta, 0, LogFiles.Count - 1);

        if (next == LogFileIndex)
        {
            return false;
        }

        LogFileIndex = next;
        LogLines = [];
        LogLineOffset = 0;

        return true;
    }

    /// <summary>滚动日志内容（返回可显示的行数）。</summary>
    public int ScrollLogLines(int delta, int visibleRows)
    {
        if (LogLines.Count == 0)
        {
            return 0;
        }

        var max = Math.Max(0, LogLines.Count - Math.Max(1, visibleRows));
        LogLineOffset = Math.Clamp(LogLineOffset + delta, 0, max);

        return Math.Min(Math.Max(1, visibleRows), LogLines.Count - LogLineOffset);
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
