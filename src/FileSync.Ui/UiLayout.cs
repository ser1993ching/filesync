using System.Globalization;

namespace FileSync.Ui;

/// <summary>
/// 键盘动作（窗口只做「按键 → 动作」的翻译，动作的语义在这里）。
///
/// 这是 T4.2「全键盘可达」的可验证部分：有窗口的话人可以按一遍，
/// 没窗口的机器上（CI / 无桌面会话）这条翻译表仍然可以被穷举断言。
/// </summary>
public enum UiAction
{
    /// <summary>没有绑定 / 不值得处理的键。</summary>
    None = 0,

    /// <summary>选中项上移一行。</summary>
    MoveUp,

    /// <summary>选中项下移一行。</summary>
    MoveDown,

    /// <summary>上一页（PgUp）。</summary>
    PageUp,

    /// <summary>下一页（PgDn）。</summary>
    PageDown,

    /// <summary>跳到列表首行（Home）。</summary>
    Home,

    /// <summary>跳到列表末行（End）。</summary>
    End,

    /// <summary>切换焦点区（Tab）：两侧抽屉轮流（统计区 / 明细区 / 底栏）。</summary>
    FocusNext,

    /// <summary>反向切换焦点区（Shift+Tab）。</summary>
    FocusPrevious,

    /// <summary>请求重新取当前页（F5）。</summary>
    Refresh,

    /// <summary>显示帮助（F1）。</summary>
    Help,

    /// <summary>确认（Enter）：预览画面里是「提交决策」，任务列表里是「打开预览」。</summary>
    Confirm,

    /// <summary>选策略 1（全保留）。</summary>
    Select1,

    /// <summary>选策略 2（以 A 为准）。</summary>
    Select2,

    /// <summary>选策略 3（以 B 为准）。</summary>
    Select3,

    /// <summary>选策略 4（只同步新增）。</summary>
    Select4,

    /// <summary>选策略 5（不同步）。</summary>
    Select5,

    /// <summary>确认层里的「是」（Y）。</summary>
    Yes,

    /// <summary>确认层里的「否」（N）。</summary>
    No,

    /// <summary>打开冲突中心（C）。</summary>
    OpenConflicts,

    /// <summary>打开恢复中心（R）。</summary>
    OpenRecovery,

    /// <summary>打开日志（L）。</summary>
    OpenLogs,

    /// <summary>打开设置（S）。</summary>
    OpenSettings,

    /// <summary>新增一条排除规则（A）。</summary>
    AddRule,

    /// <summary>删除选中的排除规则（Delete）。</summary>
    RemoveRule,
    /// <summary>打开回收区（T）。</summary>
    OpenRecycle,

    /// <summary>关闭帮助 / 取消当前层（Esc）。</summary>
    Escape,

    /// <summary>退出（Alt+F4 / Esc 无层时）。</summary>
    Quit,
}

/// <summary>窗口的三区 + 底栏（<c>docs/UI方案-自绘低内存.md</c> §5）。</summary>
public enum UiRegion
{
    /// <summary>左侧「统计 + 明细报告」抽屉。</summary>
    Summary = 0,

    /// <summary>右侧差异 / 任务明细列表（虚拟滚动，只渲染可见行）。</summary>
    Detail = 1,

    /// <summary>底部动作栏（1–5 选择、Enter 确认）。</summary>
    ActionBar = 2,
}

/// <summary>
/// 三区 + 底栏的**布局计算**（纯函数，无 Win32）。
///
/// 为什么不把布局写进 <c>WM_PAINT</c>：
/// <list type="number">
/// <item>布局是「给定窗口尺寸算出每块矩形」的函数，本身可穷举测试（包括极小窗口、
/// 高 DPI 放大后的窄窗口这些现实里会出事的边界）；</item>
/// <item>画的时候只负责「按矩形画」，两件事分开以后 OpenGL/GDI 细节不会污染几何逻辑。</item>
/// </list>
///
/// 布局形状（与规范 §5 的 ASCII 图一致）：
/// <code>
/// ┌──────────────────────────────────────────────┐
/// │ 标题栏（非客户区，不参与布局）                │
/// ├────────────┬─────────────────────────────────┤
/// │ 统计        │ 明细列表                         │
/// │ (抽屉)      │ （虚拟滚动）                     │
/// │            ├─────────────────────────────────┤
/// │            │ 选中项详情                       │
/// ├────────────┴─────────────────────────────────┤
/// │ 底栏：动作 + 快捷键提示                        │
/// └──────────────────────────────────────────────┘
/// </code>
/// </summary>
public readonly record struct UiLayout(
    int ClientWidth,
    int ClientHeight,
    int SummaryLeft,
    int SummaryTop,
    int SummaryWidth,
    int SummaryHeight,
    int DetailLeft,
    int DetailTop,
    int DetailWidth,
    int DetailHeight,
    int DetailInfoTop,
    int DetailInfoHeight,
    int ActionBarTop,
    int ActionBarHeight,
    int RowHeight,
    bool IsCompact)
{
    /// <summary>底栏高度（固定）。</summary>
    public const int ActionBarHeightPx = 72;

    /// <summary>统计抽屉的期望宽度。</summary>
    public const int PreferredSummaryWidthPx = 260;

    /// <summary>统计抽屉的最小宽度 —— 再窄中文统计标签就放不下了。</summary>
    public const int MinSummaryWidthPx = 160;

    /// <summary>明细区的最小宽度。</summary>
    public const int MinDetailWidthPx = 240;

    /// <summary>行高（DPI 96 下）；高 DPI 由调用方按比例放大。</summary>
    public const int BaseRowHeightPx = 22;

    /// <summary>窗口宽度低于它就切成「紧凑模式」（抽屉收窄、详情区压扁）。</summary>
    public const int CompactThresholdPx = 720;

    /// <summary>可见行数（列表区高度 / 行高，至少 1）。</summary>
    public int VisibleRows => Math.Max(1, DetailHeight / Math.Max(1, RowHeight));

    /// <summary>一页取多少条：可见行数（虚拟滚动只取能看见的行）。</summary>
    public int PageSize => VisibleRows;

    /// <summary>
    /// 按客户区尺寸与 DPI 算布局。
    /// </summary>
    /// <param name="clientWidth">客户区宽（像素）。</param>
    /// <param name="clientHeight">客户区高（像素）。</param>
    /// <param name="dpi">窗口 DPI（96 = 100%）。</param>
    public static UiLayout Compute(int clientWidth, int clientHeight, int dpi = 96)
    {
        // DPI 缩放：120 = 125%，144 = 150%。低于 96 视同 96（系统里没有 72 DPI 的窗口）。
        var scale = Math.Max(96, dpi) / 96.0;

        var width = Math.Max(1, clientWidth);
        var height = Math.Max(1, clientHeight);

        var rowHeight = Math.Max(BaseRowHeightPx, (int)Math.Round(BaseRowHeightPx * scale));
        var actionBar = Math.Max(ActionBarHeightPx, (int)Math.Round(ActionBarHeightPx * scale));

        var compact = width < CompactThresholdPx;
        var preferredSummary = Math.Max(MinSummaryWidthPx, (int)Math.Round(PreferredSummaryWidthPx * scale));

        // 抽屉宽度：优先用期望值，但必须给明细区留够 MinDetailWidthPx。
        // 窗口太窄时抽屉先让路（紧凑模式直接砍一半），绝不让明细区宽度变成 0。
        var summaryWidth = compact
            ? Math.Max(MinSummaryWidthPx, preferredSummary / 2)
            : preferredSummary;

        var maxSummary = width - MinDetailWidthPx;

        if (maxSummary < MinSummaryWidthPx)
        {
            // 窗口窄到连「最小抽屉 + 最小明细」都放不下：抽屉压成 1/3，明细拿剩下的。
            summaryWidth = Math.Max(1, width / 3);
            maxSummary = summaryWidth;
        }

        summaryWidth = Math.Clamp(summaryWidth, 1, Math.Max(1, maxSummary));

        var detailWidth = Math.Max(1, width - summaryWidth);

        var bodyHeight = Math.Max(1, height - actionBar);

        // 详情区（右下）高度：紧凑模式下压到 1/4，正常模式 1/3 ——
        // 它显示选中项的两侧 mtime/size，三行文字就够。
        var infoHeight = Math.Clamp(
            (int)Math.Round(bodyHeight * (compact ? 0.25 : 0.32)),
            Math.Max(rowHeight * 3, 48),
            Math.Max(rowHeight * 3, bodyHeight / 2));

        var detailHeight = Math.Max(1, bodyHeight - infoHeight);

        return new UiLayout(
            ClientWidth: width,
            ClientHeight: height,
            SummaryLeft: 0,
            SummaryTop: 0,
            SummaryWidth: summaryWidth,
            SummaryHeight: bodyHeight,
            DetailLeft: summaryWidth,
            DetailTop: 0,
            DetailWidth: detailWidth,
            DetailHeight: detailHeight,
            DetailInfoTop: detailHeight,
            DetailInfoHeight: Math.Max(0, bodyHeight - detailHeight),
            ActionBarTop: bodyHeight,
            ActionBarHeight: Math.Max(0, height - bodyHeight),
            RowHeight: rowHeight,
            IsCompact: compact);
    }
}

/// <summary>
/// 选中行与滚动的纯逻辑：只处理「第几行 / 第几页」，不碰任何 GDI。
///
/// 虚拟滚动的核心是「UI 永远只有一页」。所以这里的模型是：
/// <list type="bullet">
/// <item><see cref="PageOffset"/>：当前页第一条在 Host 侧全量序列里的位置；</item>
/// <item><see cref="SelectedIndex"/>：选中项在**当前页内**的下标；</item>
/// <item>越过页边界时 <see cref="NeedsPageReload"/> 置真 —— 由窗口去重新取页，
/// 而不是靠预取下一块数据（预取就是「持有更多清单」）。</item>
/// </list>
/// </summary>
public sealed class UiSelection
{
    /// <summary>当前页在全量里的起始下标。</summary>
    public int PageOffset { get; private set; }

    /// <summary>选中项在当前页内的下标；-1 = 没选中（页是空的）。</summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <summary>当前页的条目数。</summary>
    public int PageCount { get; private set; }

    /// <summary>Host 侧总数（只用来卡边界，不持有数据）。</summary>
    public int TotalCount { get; private set; }

    /// <summary>是否需要重新取页（越过页边界了）。</summary>
    public bool NeedsPageReload { get; private set; }

    /// <summary>选中项在全量里的绝对下标（-1 = 没选中）。</summary>
    public int AbsoluteIndex => SelectedIndex < 0 ? -1 : PageOffset + SelectedIndex;

    /// <summary>下一次换页后该选**页尾**而不是页首。
    ///
    /// 用户按 ↑ 越过页边界想要的是「接着往上走一行」——
    /// 上一页的页首在绝对值上可能离原来那行很远（例如一页 30 行），
    /// 选上一页的页尾才是「正好接上」。窗口换完页后用 <see cref="LoadFollowing"/> 兑现它。
    /// </summary>
    private bool _tail;

    /// <summary>最近一次越界的方向（-1 上翻 / +1 下翻 / 0 无）。</summary>
    private int _direction;

    /// <summary>用新取回的一页重置状态。</summary>
    /// <param name="offset">这一页的起始下标。</param>
    /// <param name="count">这一页的条目数。</param>
    /// <param name="total">Host 侧总数。</param>
    /// <param name="keepAbsolute">尽量保持的绝对下标（-1 = 选第一行）。</param>
    /// <remarks>
    /// 只清「要不要再换页」，**不清**「换到哪一头」：<c>_tail</c> 是
    /// <see cref="LoadFollowing"/> 的输入，旧版连它一起清掉，导致换页接续永远选页首。
    /// </remarks>
    public void Load(int offset, int count, int total, int keepAbsolute = -1)
    {
        PageOffset = Math.Max(0, offset);
        PageCount = Math.Max(0, count);
        TotalCount = Math.Max(0, total);
        NeedsPageReload = false;

        if (PageCount == 0)
        {
            SelectedIndex = -1;
            return;
        }

        if (keepAbsolute >= PageOffset && keepAbsolute < PageOffset + PageCount)
        {
            SelectedIndex = keepAbsolute - PageOffset;
        }
        else
        {
            SelectedIndex = 0;
        }
    }

    /// <summary>
    /// 移动选中项。越过页边界时**不**自动换页，只把 <see cref="NeedsPageReload"/> 置真
    /// （换页要发 IPC，那是窗口的事）。
    /// </summary>
    public void Move(int delta)
    {
        if (PageCount == 0)
        {
            return;
        }

        NeedsPageReload = false;

        if (SelectedIndex < 0)
        {
            SelectedIndex = 0;
            return;
        }

        var next = SelectedIndex + delta;

        if (next < 0)
        {
            if (PageOffset == 0)
            {
                SelectedIndex = 0;
                return;
            }

            NeedsPageReload = true;
            _tail = true;
            _direction = -1;
            return;
        }

        if (next >= PageCount)
        {
            if (PageOffset + PageCount >= TotalCount)
            {
                SelectedIndex = PageCount - 1;
                return;
            }

            NeedsPageReload = true;
            _tail = false;
            _direction = 1;
            return;
        }

        SelectedIndex = next;
    }

    /// <summary>相对当前页的哪一头要换页（-1 = 上一页，+1 = 下一页，0 = 不用换）。</summary>
    public int ReloadDirection => NeedsPageReload ? _direction : 0;

    /// <summary>清掉「需要换页」的标记（窗口换完页后调用）。</summary>
    public void ClearReloadRequest() => NeedsPageReload = false;

    /// <summary>
    /// 换完页后的收尾：按上一次越界方向选页首或页尾。
    ///
    /// 窗口拿到新一页后调 <see cref="Load"/> 再用这个方法对一下 ——
    /// 「↓ 到底了」应该是下一页的第一行，「↑ 到头了」应该是上一页的最后一行。
    /// </summary>
    public void LoadFollowing()
    {
        if (PageCount == 0)
        {
            SelectedIndex = -1;
            return;
        }

        SelectedIndex = _tail ? PageCount - 1 : 0;
    }

    /// <summary>「第 x / 共 n 项」的行号文本。</summary>
    public string PositionText
    {
        get
        {
            if (TotalCount == 0)
            {
                return "0 项";
            }

            var current = AbsoluteIndex < 0 ? 0 : AbsoluteIndex + 1;

            return string.Create(CultureInfo.InvariantCulture, $"{current} / {TotalCount}");
        }
    }
}

/// <summary>
/// 按键翻译：虚拟键码 → <see cref="UiAction"/>。
///
/// 规范 §4/§5 要求「纯键盘可达」：↑↓ 移动、PgUp/PgDn、Tab 切区、1–5 选择、Enter 确认、Esc 退出。
/// 选择与确认在 T4.3 才接（现在没有决策面），所以这里先把**导航面**完整钉住。
/// </summary>
public static class UiKeyMap
{
    /// <summary>VK_UP</summary>
    public const int VkUp = 0x26;

    /// <summary>VK_DOWN</summary>
    public const int VkDown = 0x28;

    /// <summary>VK_HOME</summary>
    public const int VkHome = 0x24;

    /// <summary>VK_END</summary>
    public const int VkEnd = 0x23;

    /// <summary>VK_PRIOR（PageUp）</summary>
    public const int VkPageUp = 0x21;

    /// <summary>VK_NEXT（PageDown）</summary>
    public const int VkPageDown = 0x22;

    /// <summary>VK_TAB</summary>
    public const int VkTab = 0x09;

    /// <summary>VK_ESCAPE</summary>
    public const int VkEscape = 0x1B;

    /// <summary>VK_F1</summary>
    public const int VkF1 = 0x70;

    /// <summary>VK_F5</summary>
    public const int VkF5 = 0x74;

    /// <summary>VK_RETURN</summary>
    public const int VkReturn = 0x0D;

    /// <summary>字符 '1'</summary>
    public const int Vk1 = 0x31;

    /// <summary>字符 '2'</summary>
    public const int Vk2 = 0x32;

    /// <summary>字符 '3'</summary>
    public const int Vk3 = 0x33;

    /// <summary>字符 '4'</summary>
    public const int Vk4 = 0x34;

    /// <summary>字符 '5'</summary>
    public const int Vk5 = 0x35;

    /// <summary>字符 'Y'</summary>
    public const int VkY = 0x59;

    /// <summary>字符 'N'</summary>
    public const int VkN = 0x4E;

    /// <summary>字符 'C'</summary>
    public const int VkC = 0x43;

    /// <summary>字符 'R'</summary>
    public const int VkR = 0x52;

    /// <summary>字符 'L'</summary>
    public const int VkL = 0x4C;

    /// <summary>字符 'S'</summary>
    public const int VkS = 0x53;

    /// <summary>字符 'A'</summary>
    public const int VkA = 0x41;

    /// <summary>VK_DELETE</summary>
    public const int VkDelete = 0x2E;

    /// <summary>VK_BACK</summary>
    public const int VkBack = 0x08;
    /// <summary>字符 'T'（回收区 Trash）</summary>
    public const int VkT = 0x54;

    /// <summary>把按键翻译成动作。</summary>
    /// <param name="virtualKey">虚拟键码。</param>
    /// <param name="shift">Shift 是否按下（Shift+Tab 反向切区）。</param>
    public static UiAction Translate(int virtualKey, bool shift = false) => virtualKey switch
    {
        VkUp => UiAction.MoveUp,
        VkDown => UiAction.MoveDown,
        VkPageUp => UiAction.PageUp,
        VkPageDown => UiAction.PageDown,
        VkHome => UiAction.Home,
        VkEnd => UiAction.End,
        VkTab => shift ? UiAction.FocusPrevious : UiAction.FocusNext,
        VkF1 => UiAction.Help,
        VkF5 => UiAction.Refresh,
        VkReturn => UiAction.Confirm,
        Vk1 => UiAction.Select1,
        Vk2 => UiAction.Select2,
        Vk3 => UiAction.Select3,
        Vk4 => UiAction.Select4,
        Vk5 => UiAction.Select5,
        VkY => UiAction.Yes,
        VkN => UiAction.No,
        VkC => UiAction.OpenConflicts,
        VkR => UiAction.OpenRecovery,
        VkL => UiAction.OpenLogs,
        VkS => UiAction.OpenSettings,
        VkA => UiAction.AddRule,
        VkDelete => UiAction.RemoveRule,
        VkT => UiAction.OpenRecycle,
        VkEscape => UiAction.Escape,
        _ => UiAction.None,
    };

    /// <summary>
    /// 切区顺序：统计 → 明细 → 底栏 → 统计。反向则倒着走。
    /// </summary>
    public static UiRegion NextRegion(UiRegion current, bool backwards = false)
    {
        var order = new[] { UiRegion.Summary, UiRegion.Detail, UiRegion.ActionBar };
        var index = Array.IndexOf(order, current);

        if (index < 0)
        {
            return UiRegion.Summary;
        }

        var step = backwards ? order.Length - 1 : 1;

        return order[(index + step) % order.Length];
    }
}
