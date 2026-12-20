using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>新建任务框里可选中 / 可确认的行。</summary>
public enum UiNewTaskRow
{
    /// <summary>A 端目录。</summary>
    RootA = 0,

    /// <summary>B 端目录。</summary>
    RootB = 1,

    /// <summary>「创建」按钮（键盘选中它时按 Enter 提交）。</summary>
    Create = 2,
}

/// <summary>
/// 「新建任务」快速对话框的**纯状态**（无 Win32）。
///
/// ### 为什么要有它
///
/// 精简后的配置页有 17 个字段（方向 / 冲突策略 / 删除策略 / 状态目录 / 审计 / 凭据 / 租约…），
/// 新建任务时绝大多数人只想做一件事：**选两个目录**。把 17 个字段一次性摊在面前就是
/// 「创建任务太复杂」的来源。
///
/// 这个对话框只收三个信息：
/// <list type="number">
/// <item>A 端目录（文件夹选择框，或手动输入）；</item>
/// <item>B 端目录（同上）；</item>
/// <item>任务名称 —— **由两个路径自动生成**，不需要填。</item>
/// </list>
/// 其余字段一律用产品默认值（双向 / KeepBoth / 回收区 / 并发 1 / 不启用审计），
/// 创建完成后想改高级项再进配置页。
///
/// ### 硬约束
///
/// <list type="bullet">
/// <item>业务校验仍然全在 Host（路径是否存在、是否重叠、数据目录是否重叠…）；
/// 这里只做「必填项没选」的即时提示；</item>
/// <item>不持有当前任务列表，不直接读写文件。</item>
/// </list>
/// </summary>
public sealed class UiNewTaskView
{
    /// <summary>对话框是否打开。</summary>
    public bool Active { get; private set; }

    /// <summary>A 端目录。</summary>
    public string RootA { get; private set; } = string.Empty;

    /// <summary>B 端目录。</summary>
    public string RootB { get; private set; } = string.Empty;

    /// <summary>自动生成的任务名。</summary>
    public string Name => UiTaskNaming.FromRoots(RootA, RootB);

    /// <summary>当前选中的行（↑↓ 循环）。</summary>
    public UiNewTaskRow SelectedRow { get; private set; } = UiNewTaskRow.RootA;

    /// <summary>错误行（Host 拒绝或必填提示）。</summary>
    public string? Problem { get; private set; }

    /// <summary>普通提示 / 说明。</summary>
    public string? Status { get; private set; }

    /// <summary>打开对话框（清空草稿与错误）。</summary>
    public void Open()
    {
        Active = true;
        RootA = string.Empty;
        RootB = string.Empty;
        SelectedRow = UiNewTaskRow.RootA;
        Problem = null;
        Status = "选择 A、B 两个目录，任务名称会按目录自动生成。创建后会自动同步（可在配置页关闭）。";
    }

    /// <summary>关闭对话框（内容作废）。</summary>
    public void Close()
    {
        Active = false;
        Problem = null;
        Status = null;
    }

    /// <summary>选中指定行。</summary>
    /// <param name="row">目标行。</param>
    public void Select(UiNewTaskRow row) => SelectedRow = row;

    /// <summary>上 / 下移动选中行（三行循环）。</summary>
    /// <param name="delta">-1 向上 / +1 向下。</param>
    public void Move(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var count = 3;
        var current = (int)SelectedRow;
        var next = ((current + delta) % count + count) % count;

        SelectedRow = (UiNewTaskRow)next;
    }

    /// <summary>设置某一侧的目录（选择框 / 手动输入后调用），并自动刷新任务名。</summary>
    /// <param name="row">只能传 <see cref="UiNewTaskRow.RootA"/> 或 <see cref="UiNewTaskRow.RootB"/>。</param>
    /// <param name="path">目录路径。</param>
    public void SetRoot(UiNewTaskRow row, string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var trimmed = path.Trim();

        switch (row)
        {
            case UiNewTaskRow.RootA:
                RootA = trimmed;
                break;

            case UiNewTaskRow.RootB:
                RootB = trimmed;
                break;

            default:
                return;
        }

        Problem = null;
        Status = Name.Length == 0
            ? "选择 A、B 两个目录，任务名称会按目录自动生成。"
            : $"任务名称：{Name}（自动生成）";
    }

    /// <summary>取某一侧当前路径（给文件夹选择框当初始目录）。</summary>
    /// <param name="row">行。</param>
    public string CurrentRoot(UiNewTaskRow row) => row == UiNewTaskRow.RootA ? RootA : RootB;

    /// <summary>设置错误信息（清掉普通提示）。</summary>
    /// <param name="message">错误文本。</param>
    public void SetProblem(string message)
    {
        Problem = message;
        Status = null;
    }

    /// <summary>设置普通提示（清掉错误行）。</summary>
    /// <param name="message">提示文本。</param>
    public void SetStatus(string message)
    {
        Status = message;
        Problem = null;
    }

    /// <summary>
    /// 把对话框里的内容组装成发给 Host 的配置（其余字段用产品默认值）。
    ///
    /// 这里只检查「必填项有没有选」；路径是否存在、是否重叠等由 Host 校验并回一句人话。
    /// </summary>
    /// <param name="config">组装出的配置（TaskId 为空 = 新建）。</param>
    /// <param name="error">本地缺项提示。</param>
    public bool TryBuildConfig(out TaskConfig config, out string? error)
    {
        config = new TaskConfig();
        error = null;

        var rootA = RootA.Trim();
        var rootB = RootB.Trim();

        if (rootA.Length == 0)
        {
            error = "请先选择 A 端目录。";
            return false;
        }

        if (rootB.Length == 0)
        {
            error = "请先选择 B 端目录。";
            return false;
        }

        var name = UiTaskNaming.FromRoots(rootA, rootB);

        if (name.Length == 0)
        {
            error = "无法根据目录生成任务名，请检查路径。";
            return false;
        }

        config = new TaskConfig
        {
            Name = name,
            RootA = rootA,
            RootB = rootB,

            // 自动同步默认开（#40 产品决策）：AutoSync = null 就是生效值 true。
            // 不写成显式 true：留住「用户从未选择」这个信息，
            // 与升级前老任务的语义保持一致。
        };

        return true;
    }
}
