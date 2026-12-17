using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>日志画面的两种模式。</summary>
public enum UiLogMode
{
    /// <summary>任务的日志文件尾部（monitor / audit 等）。</summary>
    Logs = 0,

    /// <summary>已完成操作（journal 的 OperationCompleted 记录）。</summary>
    Completed,
}

/// <summary>
/// 日志与完成项画面的**纯状态**（无 Win32）。
///
/// 精简后的 UI 只展示「配置的日志 / 完成项」：
/// <list type="number">
/// <item><b>日志</b>：左侧列出任务日志文件，右侧显示选中文件的尾部（Host 只给尾部，有界）；</item>
/// <item><b>完成项</b>：Host 只给最近 N 条 <see cref="CompletedItem"/>（新 → 旧），不攒全量清单；</item>
/// <item><b>只读</b>：本画面没有任何写操作。</item>
/// </list>
/// </summary>
public sealed class UiLogView
{
    /// <summary>当前画面（打开日志后是 <see cref="UiScreen.LogView"/>）。</summary>
    public UiScreen Screen { get; private set; } = UiScreen.TaskList;

    /// <summary>任务 id。</summary>
    public string? TaskId { get; private set; }

    /// <summary>任务名（只用来显示）。</summary>
    public string TaskName { get; private set; } = string.Empty;

    /// <summary>当前模式。</summary>
    public UiLogMode Mode { get; private set; } = UiLogMode.Logs;

    /// <summary>日志文件列表。</summary>
    public IReadOnlyList<LogFileInfo> LogFiles { get; private set; } = [];

    /// <summary>当前选中的日志文件下标（-1 = 没选）。</summary>
    public int LogFileIndex { get; private set; } = -1;

    /// <summary>当前选中的日志文件。</summary>
    public LogFileInfo? SelectedLogFile =>
        LogFileIndex >= 0 && LogFileIndex < LogFiles.Count ? LogFiles[LogFileIndex] : null;

    /// <summary>当前日志文件尾部若干行（从旧到新）。</summary>
    public IReadOnlyList<string> LogLines { get; private set; } = [];

    /// <summary>日志行的显示起点（向下滚）。</summary>
    public int LogLineOffset { get; private set; }

    /// <summary>最近完成项（新 → 旧，最多 Host 给的上限）。</summary>
    public IReadOnlyList<CompletedItem> CompletedItems { get; private set; } = [];

    /// <summary>journal 里完成项总数（数字，不是清单）。</summary>
    public int CompletedTotal { get; private set; }

    /// <summary>完成项列表是否被 limit 截断。</summary>
    public bool CompletedTruncated { get; private set; }

    /// <summary>完成项列表的显示起点。</summary>
    public int CompletedOffset { get; private set; }

    /// <summary>状态行。</summary>
    public string? Status { get; private set; }

    /// <summary>错误行（与状态行互斥）。</summary>
    public string? Problem { get; private set; }

    /// <summary>进入日志与完成项画面（数据随后由 Host 应答填进来）。</summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="taskName">任务名。</param>
    public void Open(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        Screen = UiScreen.LogView;
        TaskId = taskId;
        TaskName = taskName ?? string.Empty;
        Mode = UiLogMode.Logs;
        LogFiles = [];
        LogFileIndex = -1;
        LogLines = [];
        LogLineOffset = 0;
        CompletedItems = [];
        CompletedTotal = 0;
        CompletedTruncated = false;
        CompletedOffset = 0;
        Problem = null;
        Status = "正在读取日志文件列表…";
    }

    /// <summary>返回任务列表。</summary>
    public void Close()
    {
        Screen = UiScreen.TaskList;
        Problem = null;
    }

    /// <summary>在日志与完成项之间切换。</summary>
    public UiLogMode ToggleMode()
    {
        Mode = Mode == UiLogMode.Logs ? UiLogMode.Completed : UiLogMode.Logs;
        Problem = null;
        Status = Mode == UiLogMode.Logs
            ? "日志：↑↓ 选文件，PgUp/PgDn 滚动，F5 刷新，C 切到完成项，Esc 返回。"
            : "完成项：↑↓ / PgUp / PgDn 滚动，F5 刷新，C 切回日志，Esc 返回。";
        return Mode;
    }

    /// <summary>填入日志文件列表（默认选第一个）。</summary>
    public void ApplyLogFiles(IReadOnlyList<LogFileInfo> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        LogFiles = files;
        LogFileIndex = files.Count > 0 ? 0 : -1;
        LogLines = [];
        LogLineOffset = 0;
        Problem = null;
        Status = files.Count == 0
            ? "这个任务还没有日志文件（先跑一次 monitor serve 或 audit）。"
            : $"共 {files.Count} 个日志文件；↑↓ 选文件，PgUp/PgDn 滚动。";
    }

    /// <summary>填入选中日志文件的尾部。</summary>
    public void ApplyLogTail(string fileName, IReadOnlyList<string> lines, bool truncated, int totalLines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        for (var i = 0; i < LogFiles.Count; i++)
        {
            if (string.Equals(LogFiles[i].Name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                LogFileIndex = i;
                break;
            }
        }

        LogLines = lines;
        LogLineOffset = 0;
        Problem = null;
        Status = lines.Count == 0
            ? $"日志文件「{fileName}」是空的。"
            : truncated
                ? $"日志「{fileName}」尾部 {lines.Count} 行（文件共 {totalLines} 行，只显示尾部）。"
                : $"日志「{fileName}」共 {lines.Count} 行。";
    }

    /// <summary>填入最近完成项。</summary>
    public void ApplyCompleted(
        IReadOnlyList<CompletedItem> items,
        int totalCount,
        bool truncated,
        string? note)
    {
        ArgumentNullException.ThrowIfNull(items);

        CompletedItems = items;
        CompletedTotal = totalCount;
        CompletedTruncated = truncated;
        CompletedOffset = 0;
        Problem = null;
        Status = note ?? (items.Count == 0
            ? "还没有完成项。"
            : $"最近完成 {items.Count} 项 / 共 {totalCount} 项。");
    }

    /// <summary>设置错误信息（清掉状态行）。</summary>
    public void SetProblem(string message)
    {
        Problem = message;
        Status = null;
    }

    /// <summary>选中指定下标的日志文件（越界返回 false）。</summary>
    public bool SelectLogFile(int index)
    {
        if (index < 0 || index >= LogFiles.Count)
        {
            return false;
        }

        if (index == LogFileIndex)
        {
            return false;
        }

        LogFileIndex = index;
        LogLines = [];
        LogLineOffset = 0;
        return true;
    }

    /// <summary>上下切换选中的日志文件（不越界）。</summary>
    public bool MoveLogFile(int delta)
    {
        if (LogFiles.Count == 0)
        {
            return false;
        }

        var next = LogFileIndex < 0 ? 0 : Math.Clamp(LogFileIndex + delta, 0, LogFiles.Count - 1);

        if (next == LogFileIndex)
        {
            return false;
        }

        LogFileIndex = next;
        LogLines = [];
        LogLineOffset = 0;
        return true;
    }

    /// <summary>滚动日志行（按可见行数）。</summary>
    public bool ScrollLogLines(int delta, int pageSize)
    {
        if (LogLines.Count == 0)
        {
            return false;
        }

        var step = delta * Math.Max(1, pageSize);
        var next = Math.Clamp(LogLineOffset + step, 0, Math.Max(0, LogLines.Count - 1));

        if (next == LogLineOffset)
        {
            return false;
        }

        LogLineOffset = next;
        return true;
    }

    /// <summary>滚动完成项（按可见行数）。</summary>
    public bool ScrollCompleted(int delta, int pageSize)
    {
        if (CompletedItems.Count == 0)
        {
            return false;
        }

        var step = delta * Math.Max(1, pageSize);
        var next = Math.Clamp(CompletedOffset + step, 0, Math.Max(0, CompletedItems.Count - 1));

        if (next == CompletedOffset)
        {
            return false;
        }

        CompletedOffset = next;
        return true;
    }
}
