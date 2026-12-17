using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 设置页的**纯状态**（T4.5）：排除规则的查看 / 新增 / 删除。
///
/// ### 三条纪律
///
/// <list type="number">
/// <item><b>写入一律走 Host</b>：UI 只把字符串发出去，**不自己判规则写法合不合法** ——
/// 校验在 Host 侧（那边有真正的解析器），Host 认可之后才写任务清单；</item>
/// <item><b>显示的永远是 Host 回的那份</b>：不搞「本地先显示、Host 再说不行」；</item>
/// <item><b>排除不会删除任何东西</b>：设置页改的是配置，不是数据 ——
/// 加一条规则最多让某些文件不再同步，绝不会多删一个文件（这条在引擎侧由测试钉死）。</item>
/// </list>
/// </summary>
public sealed class UiSettingsView
{
    /// <summary>当前画面。</summary>
    public UiScreen Screen { get; private set; } = UiScreen.TaskList;

    /// <summary>任务 id。</summary>
    public string? TaskId { get; private set; }

    /// <summary>任务名（显示用）。</summary>
    public string TaskName { get; private set; } = string.Empty;

    /// <summary>Host 给的设置（**唯一可信的一份**）。</summary>
    public TaskSettings? Settings { get; private set; }

    /// <summary>选中的规则下标（-1 = 没选）。</summary>
    public int SelectedRule { get; private set; }

    /// <summary>是否正在输入新规则。</summary>
    public bool Adding { get; private set; }

    /// <summary>状态行。</summary>
    public string? Status { get; private set; }

    /// <summary>错误行。</summary>
    public string? Problem { get; private set; }

    /// <summary>打开设置页。</summary>
    public void Open(string taskId, string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        Screen = UiScreen.Settings;
        TaskId = taskId;
        TaskName = taskName;
        Settings = null;
        SelectedRule = -1;
        Adding = false;
        Problem = null;
        Status = "设置：正在取…";
    }

    /// <summary>填入 Host 回的设置。</summary>
    public void ApplySettings(TaskSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        Settings = settings;
        SelectedRule = settings.ExcludeRules.Count > 0 ? 0 : -1;
        Problem = null;
        Status = $"共 {settings.ExcludeRules.Count} 条排除规则。";
    }

    /// <summary>选中一条规则（返回是否选中了）。</summary>
    public bool SelectRule(int index)
    {
        var count = Settings?.ExcludeRules.Count ?? 0;

        if (index < 0 || index >= count)
        {
            return false;
        }

        SelectedRule = index;
        return true;
    }

    /// <summary>移动选中的规则（返回是否需要发删除请求）。</summary>
    public bool MoveSelection(int delta)
    {
        var count = Settings?.ExcludeRules.Count ?? 0;

        if (count == 0)
        {
            return false;
        }

        var next = Math.Clamp(SelectedRule + delta, 0, count - 1);

        if (next == SelectedRule)
        {
            return false;
        }

        SelectedRule = next;
        return true;
    }

    /// <summary>当前选中的规则写法（没选时为 null）。</summary>
    public string? SelectedPattern()
    {
        var rules = Settings?.ExcludeRules;

        if (rules is null || SelectedRule < 0 || SelectedRule >= rules.Count)
        {
            return null;
        }

        return rules[SelectedRule];
    }

    /// <summary>进入「新增规则」输入态。</summary>
    public void BeginAdd()
    {
        Adding = true;
        Problem = null;
        Status = "输入排除规则（相对路径；* ? 通配，** 跨目录，末尾 / 表示目录前缀）；Enter 提交，Esc 取消。";
    }

    /// <summary>退出输入态（取消）。</summary>
    public void CancelAdd()
    {
        Adding = false;
        Status = "已取消新增。";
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
        Adding = false;
        Problem = null;
        Status = null;
    }
}
