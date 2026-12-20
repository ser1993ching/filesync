using System.Globalization;

namespace FileSync.Ui;

/// <summary>
/// 键盘动作（窗口只做「按键 → 动作」的翻译，动作的语义在这里）。
///
/// 这是「全键盘可达」的可验证部分：有窗口的话人可以按一遍，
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

    /// <summary>切换焦点区（Tab）：统计区 / 明细区 / 底栏轮流。</summary>
    FocusNext,

    /// <summary>反向切换焦点区（Shift+Tab）。</summary>
    FocusPrevious,

    /// <summary>请求重新取当前页 / 当前配置 / 日志（F5）。</summary>
    Refresh,

    /// <summary>显示帮助（F1）。</summary>
    Help,

    /// <summary>确认（Enter）：打开配置 / 编辑当前字段 / 循环枚举值。</summary>
    Confirm,

    /// <summary>立即执行一次同步（任务列表 Ctrl+Enter / 双击同效）。</summary>
    SyncNow,

    /// <summary>确认层里的「是」（Y）。</summary>
    Yes,

    /// <summary>确认层里的「否」（N）。</summary>
    No,

    /// <summary>打开日志 / 完成项（L）。</summary>
    OpenLogs,

    /// <summary>在日志与完成项之间切换（C）。</summary>
    ToggleCompleted,

    /// <summary>打开配置详情（E）。</summary>
    OpenConfig,

    /// <summary>新建任务配置（N）。</summary>
    NewTask,

    /// <summary>保存配置（S）。</summary>
    SaveConfig,

    /// <summary>删除当前任务配置（D）。</summary>
    DeleteTask,

    /// <summary>新增一条排除规则（A）。</summary>
    AddRule,

    /// <summary>删除选中的排除规则（Delete）。</summary>
    RemoveRule,

    /// <summary>文件双列：切换「隐藏已排除」（Space）。</summary>
    ToggleHideExcluded,

    /// <summary>文件双列：筛选类别向前切换（←）。</summary>
    CategoryPrevious,

    /// <summary>文件双列：筛选类别向后切换（→）。</summary>
    CategoryNext,

    /// <summary>文件双列：进入路径筛选输入态（F）；点工具条筛选控件或底栏「筛选」也走这里。</summary>
    EditFilter,

    /// <summary>关闭帮助 / 取消当前层 / 返回上一层（Esc）。</summary>
    Escape,

    /// <summary>退出（Alt+F4 / 任务列表无层时按 Esc）。</summary>
    Quit,
}

/// <summary>窗口的三区 + 底栏（<c>docs/UI方案-自绘低内存.md</c> §5）。</summary>
public enum UiRegion
{
    /// <summary>左侧「统计 / 概要」抽屉。</summary>
    Summary = 0,

    /// <summary>右侧列表（任务 / 配置字段 / 日志与完成项；虚拟滚动，只渲染可见行）。</summary>
    Detail = 1,

    /// <summary>底部动作栏（快捷键提示 + 状态 / 错误）。</summary>
    ActionBar = 2,
}

/// <summary>
/// 三区 + 底栏的**布局计算**（纯函数，无 Win32）。
///
/// 为什么不把布局写进 <c>WM_PAINT</c>：
/// <list type="number">
/// <item>布局是「给定窗口尺寸算出每块矩形」的函数，本身可穷举测试（包括极小窗口、
/// 高 DPI 放大后的窄窗口这些现实里会出事的边界）；</item>
/// <item>画的时候只负责「按矩形画」，两件事分开以后 GDI 细节不会污染几何逻辑。</item>
/// </list>
///
/// 布局形状（与规范 §5 的 ASCII 图一致）：
/// <code>
/// ┌──────────────────────────────────────────────┐
/// │ 标题栏（非客户区，不参与布局）                │
/// ├──────────────────────────────────────────────┤
/// │ 标题行 + 操作按钮（顶部工具条）                 │
/// ├────────────┬─────────────────────────────────┤
/// │ 概要        │ 列表 / 配置字段 / 日志            │
/// │ (抽屉)      │ （虚拟滚动）                     │
/// │            ├─────────────────────────────────┤
/// │            │ 选中项详情 / 当前字段说明          │
/// ├────────────┴─────────────────────────────────┤
/// │ 状态行：状态 / 错误（不再放按钮）                 │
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
    bool IsCompact,
    int HelpLeft,
    int HelpWidth,
    int ToolbarTop,
    int ToolbarHeight)
{
    /// <summary>
    /// 顶部工具条高度（固定，DPI 96）：上面一行标题 + 下面一行操作按钮。
    ///
    /// 操作按钮从底栏搬到顶部（底栏只留状态行）—— 按钮紧贴内容上方，
    /// 视线和鼠标不用每次跨到窗口最下面。
    /// </summary>
    public const int ToolbarHeightPx = 56;

    /// <summary>底部状态行高度（固定，DPI 96）：只显示状态 / 错误，不再放按钮。</summary>
    public const int ActionBarHeightPx = 30;

    /// <summary>右侧「快捷键与操作说明」板块的期望宽度。</summary>
    public const int PreferredHelpWidthPx = 260;

    /// <summary>右侧说明板块的最小宽度（再窄说明文字就放不下）。</summary>
    public const int MinHelpWidthPx = 180;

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

    /// <summary>
    /// 任务列表的**数据行**数：算上表头占的一行。
    ///
    /// ★ 表头固定在列表区顶部，不随内容滚动，所以它真的吃掉了一行的高度。
    /// 列表区窄到只放得下一行时不画表头（否则一条任务都看不见，
    /// 那种情况下任务更重要），此时与 <see cref="VisibleRows"/> 相等。
    /// 调用方必须先问 <see cref="HasTaskListHeader"/> 再决定用哪个。
    /// </summary>
    public int TaskDataRows => HasTaskListHeader ? Math.Max(1, VisibleRows - 1) : VisibleRows;

    /// <summary>任务列表要不要画表头（至少两行高度才画）。</summary>
    public bool HasTaskListHeader => VisibleRows >= 2;

    /// <summary>一页取多少条：可见行数（虚拟滚动只取能看见的行）。</summary>
    public int PageSize => VisibleRows;

    /// <summary>顶部工具条整块矩形（标题行 + 按钮行）。</summary>
    public UiRect ToolbarArea => new(0, ToolbarTop, ClientWidth, ToolbarTop + ToolbarHeight);

    /// <summary>
    /// 操作按钮的落位区域：工具条里除标题行之外的那一行。
    /// 绘制与命中共用这一份矩形（<see cref="UiCommandBar.Place"/>）。
    /// </summary>
    public UiRect CommandBarArea => new(
        0,
        ToolbarTop + Math.Min(RowHeight, ToolbarHeight),
        ClientWidth,
        ToolbarTop + ToolbarHeight);

    /// <summary>
    /// 按客户区尺寸与 DPI 算布局。
    /// </summary>
    /// <param name="clientWidth">客户区宽（像素）。</param>
    /// <param name="clientHeight">客户区高（像素）。</param>
    /// <param name="dpi">窗口 DPI（96 = 100%）。</param>
    /// <param name="showHelpPanel">
    /// 是否给右侧「快捷键与操作说明」板块留宽度。
    ///
    /// ★ **默认 false，所有画面都不留**：用户明确要求「这个 UI 都不需要这个右边侧栏，
    /// 有了主页面帮助页面就足够了」（F1 帮助浮层已有全表）。
    /// 留着的参数只为测试能断言「即使打开也不会画到负宽度」，生产路径一律传 false。
    /// </param>
    public static UiLayout Compute(int clientWidth, int clientHeight, int dpi = 96, bool showHelpPanel = false)
    {
        // DPI 缩放：120 = 125%，144 = 150%。低于 96 视同 96（系统里没有 72 DPI 的窗口）。
        var scale = Math.Max(96, dpi) / 96.0;

        var width = Math.Max(1, clientWidth);
        var height = Math.Max(1, clientHeight);

        var rowHeight = Math.Max(BaseRowHeightPx, (int)Math.Round(BaseRowHeightPx * scale));
        var preferredToolbar = Math.Max(ToolbarHeightPx, (int)Math.Round(ToolbarHeightPx * scale));
        var preferredStatus = Math.Max(ActionBarHeightPx, (int)Math.Round(ActionBarHeightPx * scale));

        // 极端小窗口：顶栏 / 状态行让位，绝不让正文高度变成 0 或负数。
        var actionBar = Math.Min(preferredStatus, Math.Max(0, height - 1));
        var toolbar = Math.Min(preferredToolbar, Math.Max(0, height - actionBar - 1));
        var bodyTop = toolbar;

        var compact = width < CompactThresholdPx;
        var preferredSummary = Math.Max(MinSummaryWidthPx, (int)Math.Round(PreferredSummaryWidthPx * scale));

        // 抽屉宽度：优先用期望值，但必须给明细区留够 MinDetailWidthPx。
        // 窗口太窄时抽屉先让路（紧凑模式直接砍一半），绝不让明细区宽度变成 0。
        var summaryWidth = compact
            ? Math.Max(MinSummaryWidthPx, preferredSummary / 2)
            : preferredSummary;

        var maxSummary = width - MinDetailWidthPx;

        // 右侧「快捷键与操作说明」板块：宽窗口用期望宽度，紧凑模式折半（但不少于最小宽度）。
        // 必须给明细区留够 MinDetailWidthPx（宽窗口）/ 至少 1px（极窄窗口）。
        var preferredHelp = Math.Max(MinHelpWidthPx, (int)Math.Round(PreferredHelpWidthPx * scale));
        var desiredHelp = compact ? Math.Max(MinHelpWidthPx / 2, preferredHelp / 2) : preferredHelp;

        // 极窄窗口：抽屉先让路（原有逻辑），说明板块再让路 —— 绝不让明细区变成 0。
        if (maxSummary < MinSummaryWidthPx)
        {
            summaryWidth = Math.Max(1, width / 3);
            maxSummary = summaryWidth;
        }

        summaryWidth = Math.Clamp(summaryWidth, 1, Math.Max(1, maxSummary));

        var remainingAfterSummary = Math.Max(0, width - summaryWidth);
        var detailFloor = Math.Min(MinDetailWidthPx, Math.Max(1, remainingAfterSummary / 2));
        var maxHelp = Math.Max(0, remainingAfterSummary - Math.Max(1, detailFloor));
        var helpWidth = showHelpPanel ? Math.Clamp(desiredHelp, 0, maxHelp) : 0;

        // ★ 说明板块宽度为 0 时明细区吃掉全部剩余宽度：不能把 width 算少了再把差额留成黑边。
        var detailWidth = Math.Max(1, width - summaryWidth - helpWidth);


        var bodyHeight = Math.Max(1, height - toolbar - actionBar);

        // 详情区（右下）高度：紧凑模式下压到 1/4，正常模式 1/3。
        var infoHeight = Math.Clamp(
            (int)Math.Round(bodyHeight * (compact ? 0.25 : 0.32)),
            Math.Max(rowHeight * 3, 48),
            Math.Max(rowHeight * 3, bodyHeight / 2));

        var detailHeight = Math.Max(1, bodyHeight - infoHeight);

        return new UiLayout(
            ClientWidth: width,
            ClientHeight: height,
            SummaryLeft: 0,
            SummaryTop: bodyTop,
            SummaryWidth: summaryWidth,
            SummaryHeight: bodyHeight,
            DetailLeft: summaryWidth,
            DetailTop: bodyTop,
            DetailWidth: detailWidth,
            DetailHeight: detailHeight,
            DetailInfoTop: bodyTop + detailHeight,
            DetailInfoHeight: Math.Max(0, bodyHeight - detailHeight),
            ActionBarTop: bodyTop + bodyHeight,
            ActionBarHeight: Math.Max(0, height - (bodyTop + bodyHeight)),
            RowHeight: rowHeight,
            IsCompact: compact,
            HelpLeft: summaryWidth + detailWidth,
            HelpWidth: helpWidth,
            ToolbarTop: 0,
            ToolbarHeight: toolbar);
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

    /// <summary>下一次换页后该选**页尾**而不是页首。</summary>
    private bool _tail;

    /// <summary>最近一次越界的方向（-1 上翻 / +1 下翻 / 0 无）。</summary>
    private int _direction;

    /// <summary>用新取回的一页重置状态。</summary>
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

    /// <summary>移动选中项；越过页边界时只置 <see cref="NeedsPageReload"/>。</summary>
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

    /// <summary>换完页后的收尾：按上一次越界方向选页首或页尾。</summary>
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
/// 纯键盘可达：↑↓ 移动、PgUp/PgDn、Tab 切区、Enter 确认/编辑、Esc 返回、F1 帮助、F5 刷新。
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

    /// <summary>字符 'Y'</summary>
    public const int VkY = 0x59;

    /// <summary>字符 'N'</summary>
    public const int VkN = 0x4E;

    /// <summary>字符 'C'</summary>
    public const int VkC = 0x43;

    /// <summary>字符 'L'</summary>
    public const int VkL = 0x4C;

    /// <summary>字符 'S'</summary>
    public const int VkS = 0x53;

    /// <summary>字符 'A'</summary>
    public const int VkA = 0x41;

    /// <summary>字符 'E'</summary>
    public const int VkE = 0x45;

    /// <summary>字符 'D'</summary>
    public const int VkD = 0x44;

    /// <summary>字符 'F' —— 文件双列画面里进入筛选输入态（WORKLOG §85）。</summary>
    public const int VkF = 0x46;

    /// <summary>VK_SPACE —— 文件双列画面里切换「隐藏已排除」。</summary>
    public const int VkSpace = 0x20;

    /// <summary>VK_LEFT —— 文件双列画面里筛选下拉框向前循环。</summary>
    public const int VkLeft = 0x25;

    /// <summary>VK_RIGHT —— 文件双列画面里筛选下拉框向后循环。</summary>
    public const int VkRight = 0x27;

    /// <summary>VK_DELETE</summary>
    public const int VkDelete = 0x2E;

    /// <summary>VK_BACK</summary>
    public const int VkBack = 0x08;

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
        VkY => UiAction.Yes,
        VkN => UiAction.NewTask,
        VkC => UiAction.ToggleCompleted,
        VkL => UiAction.OpenLogs,
        VkE => UiAction.OpenConfig,
        VkS => UiAction.SaveConfig,
        VkD => UiAction.DeleteTask,
        VkA => UiAction.AddRule,
        VkDelete => UiAction.RemoveRule,
        VkSpace => UiAction.ToggleHideExcluded,
        VkLeft => UiAction.CategoryPrevious,
        VkRight => UiAction.CategoryNext,
        VkF => UiAction.EditFilter,
        VkEscape => UiAction.Escape,
        _ => UiAction.None,
    };

    /// <summary>
    /// 二次确认层独占键盘时的翻译（Y 确认 / N 取消 / Esc 取消）。
    /// 确认层与主画面共用同一批物理键，所以单独给一张小表，避免「N 在主画面是新建、在确认层是取消」的歧义。
    /// </summary>
    /// <param name="virtualKey">虚拟键码。</param>
    public static UiAction TranslateConfirm(int virtualKey) => virtualKey switch
    {
        VkY => UiAction.Yes,
        VkN or VkEscape => UiAction.No,
        _ => UiAction.None,
    };

    /// <summary>切区顺序：统计 → 明细 → 底栏 → 统计。反向则倒着走。</summary>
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
