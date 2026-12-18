using System.Globalization;

using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>抽屉里一行上「可点的部件」。</summary>
public enum UiDrawerControl
{
    /// <summary>这一行没有可点部件（说明行 / 分组标题 / 空白）。</summary>
    None = 0,

    /// <summary>并发数 −。</summary>
    StepDown,

    /// <summary>并发数 +。</summary>
    StepUp,

    /// <summary>数值框 / 规则文本区（点它打开输入框）。</summary>
    EditValue,

    /// <summary>冲突策略（点它循环取值）。</summary>
    Cycle,

    /// <summary>删除这一条排除规则。</summary>
    Delete,

    /// <summary>新增一条排除规则。</summary>
    Add,
}

/// <summary>抽屉里一行的种类。</summary>
public enum UiDrawerRowKind
{
    /// <summary>分组标题（不可点）。</summary>
    Heading = 0,

    /// <summary>并发数（− / 数值 / +）。</summary>
    Concurrency,

    /// <summary>冲突策略（点击循环取值）。</summary>
    ConflictPolicy,

    /// <summary>一条排除规则（文本区 + 删除按钮）。</summary>
    ExcludeRule,

    /// <summary>「＋ 新增排除规则」行。</summary>
    AddRule,

    /// <summary>只读信息（标签 + 值，不可点）。</summary>
    Info,
}

/// <summary>一行上某个可点部件的矩形。</summary>
/// <param name="Rect">矩形（客户区坐标）。</param>
/// <param name="Control">这个部件被点时做什么。</param>
public readonly record struct UiDrawerControlPlacement(UiRect Rect, UiDrawerControl Control);

/// <summary>抽屉里的一行（已按滚动偏移摆好位置）。</summary>
/// <param name="Kind">行的种类。</param>
/// <param name="Label">左侧标签（规则行 = 规则写法）。</param>
/// <param name="Value">右侧值（并发数 / 冲突策略 / 只读信息）。</param>
/// <param name="RuleIndex">排除规则下标；非规则行为 -1。</param>
/// <param name="Row">整行矩形。</param>
/// <param name="Controls">行内可点部件（可能为空）。</param>
public sealed record UiDrawerRow(
    UiDrawerRowKind Kind,
    string Label,
    string Value,
    int RuleIndex,
    UiRect Row,
    IReadOnlyList<UiDrawerControlPlacement> Controls);

/// <summary>抽屉里一次点击命中了什么。</summary>
/// <param name="RowIndex">行下标（在 <see cref="UiDrawerPanel.Place"/> 返回的列表里）。</param>
/// <param name="Kind">行的种类。</param>
/// <param name="Control">命中的部件（点在行上但不在任何部件上时是 <see cref="UiDrawerControl.None"/>）。</param>
/// <param name="RuleIndex">排除规则下标；非规则行为 -1。</param>
public readonly record struct UiDrawerHit(int RowIndex, UiDrawerRowKind Kind, UiDrawerControl Control, int RuleIndex);

/// <summary>
/// 文件双列右侧「任务配置」抽屉的几何（纯函数，无 Win32）。
///
/// ### 为什么单独一层
///
/// 抽屉里既有只读信息，也有**可点的控件**（并发数 −/+、冲突策略、排除规则增删）。
/// 与底栏按钮、文件双列工具条同一纪律：**画和点共用同一份几何**
/// （<see cref="Place"/> 出来的 <see cref="UiDrawerRow"/> 既用来画，也用来命中），
/// 于是「点在哪里得到什么」可以无窗口穷举单测，不会出现「画在这里、点在那里」。
///
/// ### 形状
///
/// <code>
/// ┌─ 任务配置 ───────────────┐
/// │ 可修改（点即保存）        │  ← Heading
/// │ 并发数        [-]  3  [+] │  ← Concurrency
/// │ 冲突策略        [KeepBoth] │  ← ConflictPolicy（点它循环）
/// │ build/              [删除] │  ← ExcludeRule
/// │ *.tmp               [删除] │
/// │ ＋ 新增排除规则            │  ← AddRule
/// │ 信息                      │  ← Heading
/// │ 同步方向            双向… │  ← Info
/// │ …                         │
/// ├───────────────────────────┤
/// │ 状态 / 说明（2 行）        │  ← 抽屉底部保留
/// └───────────────────────────┘
/// </code>
/// </summary>
public static class UiDrawerPanel
{
    /// <summary>抽屉内左右留白（DPI 96）。</summary>
    public const int PaddingPx = 10;

    /// <summary>「− / + / 删除」按钮宽（DPI 96）。</summary>
    public const int ButtonWidthPx = 34;

    /// <summary>并发数数值框宽（DPI 96）。</summary>
    public const int ValueBoxWidthPx = 44;

    /// <summary>控件之间的间距（DPI 96）。</summary>
    public const int GapPx = 4;

    /// <summary>抽屉底部给状态 / 说明留的行数（避免消息把控件挤走）。</summary>
    public const int MessageLines = 2;

    /// <summary>
    /// 抽屉的矩形：从工具条下沿到底栏上沿、贴右边。
    /// </summary>
    /// <param name="layout">文件双列布局。</param>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="actionBarTop">底栏顶边。</param>
    public static UiRect Area(UIFilePairLayout layout, int clientWidth, int actionBarTop)
    {
        var left = layout.DrawerLeft(clientWidth);
        var top = layout.ToolbarTop + layout.ToolbarHeight;

        return new UiRect(left, top, Math.Max(left, clientWidth), Math.Max(top, actionBarTop));
    }

    /// <summary>
    /// 抽屉里「可滚动行区」的矩形：标题之下、底部消息之上、左右各留内边距。
    /// </summary>
    /// <param name="area">抽屉矩形。</param>
    /// <param name="rowHeight">行高。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static UiRect Content(UiRect area, int rowHeight, int dpi)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var padding = Math.Max(4, (int)Math.Round(PaddingPx * scale));
        var top = area.Top + padding + rowHeight;
        var bottom = area.Bottom - padding - (rowHeight * MessageLines);

        if (bottom < top)
        {
            bottom = top;
        }

        var left = area.Left + padding;
        var right = Math.Max(left, area.Right - padding);

        return new UiRect(left, top, right, bottom);
    }

    /// <summary>
    /// 摆出抽屉里的全部行（按滚动偏移整体上移）。
    ///
    /// 行数只随排除规则条数增长（有界：规则由用户自己加的，通常个位数）；
    /// 绘制与命中都用这一份，超出内容区的行由调用方按矩形裁掉。
    /// </summary>
    /// <param name="content"><see cref="Content"/> 给出的行区。</param>
    /// <param name="rowHeight">行高。</param>
    /// <param name="dpi">窗口 DPI。</param>
    /// <param name="config">Host 认可的配置（null = 还没加载到）。</param>
    /// <param name="facts">只读信息（标签 + 值）。</param>
    /// <param name="scrollTop">滚动到第几行（首行下标）。</param>
    public static IReadOnlyList<UiDrawerRow> Place(
        UiRect content,
        int rowHeight,
        int dpi,
        TaskConfig? config,
        IReadOnlyList<(string Label, string Value)> facts,
        int scrollTop = 0)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var scale = Math.Max(96, dpi) / 96.0;
        var gap = Math.Max(2, (int)Math.Round(GapPx * scale));
        var buttonWidth = Math.Max(16, (int)Math.Round(ButtonWidthPx * scale));
        var valueBoxWidth = Math.Max(24, (int)Math.Round(ValueBoxWidthPx * scale));
        var rowHeightSafe = Math.Max(1, rowHeight);
        var inner = Math.Max(2, (int)Math.Round(2 * scale));

        var rows = new List<UiDrawerRow>();
        var y = content.Top - (Math.Max(0, scrollTop) * rowHeightSafe);

        UiRect NextRow()
        {
            var row = new UiRect(content.Left, y, content.Right, y + rowHeightSafe);
            y += rowHeightSafe;

            return row;
        }

        static UiRect Clip(UiRect row, int inset) => new(
            row.Left,
            row.Top + inset,
            row.Right,
            row.Bottom - inset);

        rows.Add(new UiDrawerRow(UiDrawerRowKind.Heading, "可修改（点即保存）", string.Empty, -1, NextRow(), []));

        if (config is not null)
        {
            // ── 并发数：− [数值] +
            var concurrencyRow = NextRow();
            var concurrencyTop = concurrencyRow.Top + inner;
            var concurrencyBottom = concurrencyRow.Bottom - inner;
            var plus = new UiRect(concurrencyRow.Right - buttonWidth, concurrencyTop, concurrencyRow.Right, concurrencyBottom);
            var minus = new UiRect(plus.Left - gap - buttonWidth, concurrencyTop, plus.Left - gap, concurrencyBottom);
            var valueBox = new UiRect(
                minus.Left - gap - valueBoxWidth,
                concurrencyTop,
                minus.Left - gap,
                concurrencyBottom);

            rows.Add(new UiDrawerRow(
                UiDrawerRowKind.Concurrency,
                "并发数",
                config.MaxTransferConcurrency.ToString(CultureInfo.InvariantCulture),
                -1,
                concurrencyRow,
                [
                    new UiDrawerControlPlacement(minus, UiDrawerControl.StepDown),
                    new UiDrawerControlPlacement(valueBox, UiDrawerControl.EditValue),
                    new UiDrawerControlPlacement(plus, UiDrawerControl.StepUp),
                ]));

            // ── 冲突策略：整行可点（循环取值）
            var policyRow = NextRow();

            rows.Add(new UiDrawerRow(
                UiDrawerRowKind.ConflictPolicy,
                "冲突策略",
                ConflictPolicyLabel(config.ConflictPolicy),
                -1,
                policyRow,
                [new UiDrawerControlPlacement(Clip(policyRow, inner), UiDrawerControl.Cycle)]));

            // ── 排除规则：文本区（点它编辑）+ 删除
            for (var i = 0; i < config.Exclude.Count; i++)
            {
                var ruleRow = NextRow();
                var ruleTop = ruleRow.Top + inner;
                var ruleBottom = ruleRow.Bottom - inner;
                var delete = new UiRect(ruleRow.Right - buttonWidth, ruleTop, ruleRow.Right, ruleBottom);
                var text = new UiRect(ruleRow.Left, ruleTop, delete.Left - gap, ruleBottom);

                rows.Add(new UiDrawerRow(
                    UiDrawerRowKind.ExcludeRule,
                    config.Exclude[i],
                    string.Empty,
                    i,
                    ruleRow,
                    [
                        new UiDrawerControlPlacement(text, UiDrawerControl.EditValue),
                        new UiDrawerControlPlacement(delete, UiDrawerControl.Delete),
                    ]));
            }

            // ── 新增规则
            var addRow = NextRow();

            rows.Add(new UiDrawerRow(
                UiDrawerRowKind.AddRule,
                "＋ 新增排除规则",
                string.Empty,
                -1,
                addRow,
                [new UiDrawerControlPlacement(Clip(addRow, inner), UiDrawerControl.Add)]));
        }
        else
        {
            var loadingRow = NextRow();

            rows.Add(new UiDrawerRow(
                UiDrawerRowKind.Info,
                "配置",
                "正在读取…",
                -1,
                loadingRow,
                []));
        }

        rows.Add(new UiDrawerRow(UiDrawerRowKind.Heading, "信息", string.Empty, -1, NextRow(), []));

        foreach (var (label, value) in facts)
        {
            rows.Add(new UiDrawerRow(UiDrawerRowKind.Info, label, value, -1, NextRow(), []));
        }

        return rows;
    }

    /// <summary>行区一次能看到多少行（至少 1）。</summary>
    /// <param name="content"><see cref="Content"/> 给出的行区。</param>
    /// <param name="rowHeight">行高。</param>
    public static int Capacity(UiRect content, int rowHeight) =>
        Math.Max(1, content.Height / Math.Max(1, rowHeight));

    /// <summary>把滚动值夹到「最后一屏刚好显示末行」的范围内。</summary>
    /// <param name="scrollTop">期望的滚动值。</param>
    /// <param name="rowCount">总行数。</param>
    /// <param name="capacity">一屏行数。</param>
    public static int ClampScroll(int scrollTop, int rowCount, int capacity) =>
        Math.Clamp(scrollTop, 0, Math.Max(0, rowCount - Math.Max(1, capacity)));

    /// <summary>
    /// 命中测试：点中了抽屉里哪一行的哪个部件。
    /// 点在行上但不在任何部件上返回 <see cref="UiDrawerControl.None"/>；点在行区外返回 null。
    /// </summary>
    /// <param name="rows"><see cref="Place"/> 的结果。</param>
    /// <param name="content"><see cref="Content"/> 给出的行区（用来裁掉滚出去的行）。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static UiDrawerHit? Hit(IReadOnlyList<UiDrawerRow> rows, UiRect content, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(rows);

        if (x < content.Left || x >= content.Right || y < content.Top || y >= content.Bottom)
        {
            return null;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];

            // 只命中「整行都在行区里」的行：半截被裁掉的行不响应点击
            // （否则点了看不见的那半个也会触发动作）。
            if (row.Row.Top < content.Top || row.Row.Bottom > content.Bottom)
            {
                continue;
            }

            if (y < row.Row.Top || y >= row.Row.Bottom)
            {
                continue;
            }

            foreach (var control in row.Controls)
            {
                if (control.Rect.Contains(x, y))
                {
                    return new UiDrawerHit(i, row.Kind, control.Control, row.RuleIndex);
                }
            }

            return new UiDrawerHit(i, row.Kind, UiDrawerControl.None, row.RuleIndex);
        }

        return null;
    }

    /// <summary>冲突策略的中文名（抽屉与状态文案用）。</summary>
    /// <param name="policy">策略。</param>
    public static string ConflictPolicyLabel(ConflictPolicy policy) => policy switch
    {
        ConflictPolicy.KeepBoth => "全保留（KeepBoth）",
        ConflictPolicy.PreferNewer => "较新优先（PreferNewer）",
        ConflictPolicy.PreferOlder => "较旧优先（PreferOlder）",
        ConflictPolicy.Manual => "人工处理（Manual）",
        _ => policy.ToString(),
    };
}

/// <summary>
/// 抽屉里的**配置编辑状态**（纯状态，无 Win32；待办清单 #4）。
///
/// ### 与配置页的分工
///
/// 配置页（<see cref="UiConfigView"/>）是**草稿 + 显式保存**；
/// 抽屉是**改一下立即保存**：只碰最常用的三项（并发数 / 冲突策略 / 排除规则），
/// 每次改动都构造一份完整 <see cref="TaskConfig"/> 交给 Host（<c>SaveTaskConfig</c>）校验落盘，
/// **成功后用 Host 应答里的配置覆盖本地**（不保留本地猜测）；
/// 被 Host 拒绝时**不改本地状态**（显示回到 Host 认可的那一份），只把 Host 的原话显示出来。
///
/// 所以这里没有 <c>Dirty</c>：抽屉里不存在「未保存的草稿」，
/// 也没有第二套校验 —— 并发数的整数范围、排除规则的写法全由 Host 判。
/// </summary>
public sealed class UiDrawerSettings
{
    private TaskConfig? _config;

    /// <summary>Host 认可的最新配置（null = 还没加载到）。</summary>
    public TaskConfig? Config => _config;

    /// <summary>是否已拿到配置。</summary>
    public bool Available => _config is not null;

    /// <summary>一次保存是否正在进行（进行中不许再发起，避免两份候选互相覆盖）。</summary>
    public bool Busy { get; private set; }

    /// <summary>状态行（成功 / 进行中；与 <see cref="Problem"/> 互斥）。</summary>
    public string? Status { get; private set; }

    /// <summary>问题行（Host 的拒绝原因；与 <see cref="Status"/> 互斥）。</summary>
    public string? Problem { get; private set; }

    /// <summary>清空（离开画面 / 切换任务）。</summary>
    public void Reset()
    {
        _config = null;
        Busy = false;
        Status = null;
        Problem = null;
    }

    /// <summary>载入 Host 给出的配置（读取成功）。</summary>
    /// <param name="config">配置。</param>
    public void Open(TaskConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        _config = config;
        Busy = false;
        Status = null;
        Problem = null;
    }

    /// <summary>标记一次保存开始。</summary>
    public void BeginSave()
    {
        Busy = true;
        Status = "正在保存…";
        Problem = null;
    }

    /// <summary>保存成功：以 Host 应答为准覆盖本地配置。</summary>
    /// <param name="saved">Host 落盘并回读确认后的配置。</param>
    /// <param name="message">成功提示。</param>
    public void ApplySaved(TaskConfig saved, string message)
    {
        ArgumentNullException.ThrowIfNull(saved);

        _config = saved;
        Busy = false;
        Status = message;
        Problem = null;
    }

    /// <summary>保存 / 读取失败：只显示问题，本地配置保持 Host 上次认可的那一份。</summary>
    /// <param name="message">问题说明（Host 原话）。</param>
    public void SetProblem(string message)
    {
        Busy = false;
        Problem = message;
        Status = null;
    }

    /// <summary>只给提示（没有要保存的改动时）。</summary>
    /// <param name="message">提示。</param>
    public void SetStatus(string message)
    {
        Status = message;
        Problem = null;
    }

    /// <summary>并发数加减 1 之后的配置（已经是最小值时返回 null）。</summary>
    /// <param name="delta">+1 / -1。</param>
    public TaskConfig? StepConcurrency(int delta)
    {
        if (_config is null || delta == 0)
        {
            return null;
        }

        var next = Math.Max(1, _config.MaxTransferConcurrency + delta);

        return next == _config.MaxTransferConcurrency ? null : _config with { MaxTransferConcurrency = next };
    }

    /// <summary>冲突策略循环到下一个 / 上一个之后的配置（与配置页同一顺序）。</summary>
    /// <param name="step">+1 / -1。</param>
    public TaskConfig? CycleConflictPolicy(int step)
    {
        if (_config is null || step == 0)
        {
            return null;
        }

        var forward = step > 0;
        var next = _config.ConflictPolicy switch
        {
            ConflictPolicy.KeepBoth => forward ? ConflictPolicy.PreferNewer : ConflictPolicy.Manual,
            ConflictPolicy.PreferNewer => forward ? ConflictPolicy.PreferOlder : ConflictPolicy.KeepBoth,
            ConflictPolicy.PreferOlder => forward ? ConflictPolicy.Manual : ConflictPolicy.PreferNewer,
            _ => forward ? ConflictPolicy.KeepBoth : ConflictPolicy.PreferOlder,
        };

        return _config with { ConflictPolicy = next };
    }

    /// <summary>新增一条排除规则之后的配置（空写法返回 null —— 不走 Host）。</summary>
    /// <param name="pattern">规则写法（原始文本）。</param>
    public TaskConfig? AddRule(string pattern)
    {
        if (_config is null)
        {
            return null;
        }

        var rule = (pattern ?? string.Empty).Trim();

        if (rule.Length == 0)
        {
            return null;
        }

        var excludes = new List<string>(_config.Exclude) { rule };

        return _config with { Exclude = excludes };
    }

    /// <summary>删除第 index 条排除规则之后的配置（下标非法返回 null）。</summary>
    /// <param name="index">规则下标。</param>
    public TaskConfig? RemoveRule(int index)
    {
        if (_config is null || index < 0 || index >= _config.Exclude.Count)
        {
            return null;
        }

        var excludes = new List<string>(_config.Exclude);
        excludes.RemoveAt(index);

        return _config with { Exclude = excludes };
    }

    /// <summary>改写第 index 条排除规则之后的配置（空写法 / 下标非法返回 null）。</summary>
    /// <param name="index">规则下标。</param>
    /// <param name="pattern">规则写法（原始文本）。</param>
    public TaskConfig? ReplaceRule(int index, string pattern)
    {
        if (_config is null || index < 0 || index >= _config.Exclude.Count)
        {
            return null;
        }

        var rule = (pattern ?? string.Empty).Trim();

        if (rule.Length == 0)
        {
            return null;
        }

        var excludes = new List<string>(_config.Exclude);
        excludes[index] = rule;

        return _config with { Exclude = excludes };
    }
}
