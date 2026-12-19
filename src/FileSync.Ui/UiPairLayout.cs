namespace FileSync.Ui;

/// <summary>
/// 主界面「A / B 双列 + 右侧抽屉」的几何（纯函数，无 Win32）。
///
/// ### 与 <see cref="UiLayout"/> 的关系
///
/// <see cref="UiLayout"/> 描述的是**旧**形状（左侧统计抽屉 + 右侧列表），
/// 已有 1400+ 测试与绘制代码依赖它，不动。
/// 这里描述**新**的主界面形状（WORKLOG §85），两者并存：
/// 任务列表仍用 <see cref="UiLayout"/>，文件双列用本结构。
///
/// ### 形状
///
/// <code>
/// ┌──────────────────────────────────────────────────────────┐
/// │ 工具条：任务名 · 上次同步 · 筛选框 · [详细]               │
/// ├────────────────────┬───┬─────────────────────────────────┤
/// │ A 侧               │ → │ B 侧                            │
/// │ （路径/大小/时间）  │   │ （路径/大小/时间）               │
/// ├────────────────────┴───┴─────────────────────────────────┤
/// │ 底栏：状态 + 快捷键                                       │
/// └──────────────────────────────────────────────────────────┘
/// </code>
///
/// 抽屉（详细配置）**不占**常驻宽度：默认收起，展开时从右侧覆盖在双列之上，
/// 这样「主界面显示主要信息」不会被常驻的侧栏挤窄。
///
/// ### 为什么每列再切成两半
///
/// 用户要的是「同一文件左右对齐」。所以每一行里：
/// A 侧 = 路径 + 大小 + 时间，B 侧 = 大小 + 时间。
/// 路径只在 A 侧画一次（同一行就是同一个相对路径）——
/// 画两遍是冗余，而且两列的省略号位置不同反而更难对读。
/// </summary>
public readonly record struct UIFilePairLayout(
    int ToolbarTop,
    int ToolbarHeight,
    int HeaderTop,
    int HeaderHeight,
    int RowsTop,
    int RowsHeight,
    int ColumnALeft,
    int ColumnAWidth,
    int TransferLeft,
    int TransferWidth,
    int ColumnBLeft,
    int ColumnBWidth,
    int ActionBarTop,
    int ActionBarHeight,
    int RowHeight,
    int DrawerWidth,
    bool IsCompact,
    int HelpLeft,
    int HelpWidth)
{
    /// <summary>工具条高度（DPI 96）：一行筛选控件。</summary>
    public const int ToolbarHeightPx = 36;

    /// <summary>双列表头高度（DPI 96）。</summary>
    public const int HeaderHeightPx = 24;

    /// <summary>中间传输指示带的宽度（DPI 96）：刚好放得下 <c>--&gt;</c> 三字符 + 余量。</summary>
    public const int TransferWidthPx = 48;

    /// <summary>行高（DPI 96）。</summary>
    public const int BaseRowHeightPx = 22;

    /// <summary>底栏高度（DPI 96）。</summary>
    public const int ActionBarHeightPx = 28;

    /// <summary>抽屉的期望宽度（DPI 96）。</summary>
    public const int PreferredDrawerWidthPx = 340;

    /// <summary>单列的最小宽度 —— 再窄「大小 · 时间」就挤成一团了。</summary>
    public const int MinColumnWidthPx = 140;

    /// <summary>窗口窄于它就进紧凑模式（抽屉更窄、传输带更细）。</summary>
    public const int CompactThresholdPx = 640;

    /// <summary>右侧「快捷键与操作说明」板块的期望宽度（DPI 96）。</summary>
    public const int PreferredHelpWidthPx = 260;

    /// <summary>右侧说明板块的最小宽度（DPI 96）。</summary>
    public const int MinHelpWidthPx = 180;

    /// <summary>可见的数据行数（至少 1 —— 再小的窗口也要能看见一行）。</summary>
    public int VisibleRows => Math.Max(1, RowsHeight / Math.Max(1, RowHeight));

    /// <summary>
    /// 按客户区尺寸与 DPI 算主界面布局。
    /// </summary>
    /// <param name="clientWidth">客户区宽（像素）。</param>
    /// <param name="clientHeight">客户区高（像素）。</param>
    /// <param name="dpi">窗口 DPI（96 = 100%）。</param>
    /// <param name="topOffset">顶部全局工具条占掉的高度（默认 0；窗口画双列时传 <c>UiLayout.ToolbarHeight</c>）。</param>
    public static UIFilePairLayout Compute(int clientWidth, int clientHeight, int dpi = 96, int topOffset = 0)
    {
        // DPI 缩放。低于 96 视同 96（系统里没有 72 DPI 的窗口）。
        //
        // ★ 语义统一在这里说清：参数是**绝对 DPI**（96 = 100%），不是**百分比**。
        // 历史事故（WORKLOG §81）：`UiTaskColumns.Compute` 收的是百分比（100 = 96 DPI），
        // 调用方却传了 `_dpi`（96）→ 96 &lt; 100 → 抛异常 → 逃出 WM_PAINT → 窗口纯黑。
        // 本类只认绝对 DPI；把 100 当成 100% 会得到 4% 的误差，看起来「差不多」
        // 而实际上行为不一致，所以宁可让它精确等于 96 那一档。
        var effectiveDpi = dpi == 100 ? 96 : dpi;
        var scale = Math.Max(96, effectiveDpi) / 96.0;

        var width = Math.Max(1, clientWidth);
        var height = Math.Max(1, clientHeight);
        var offset = Math.Clamp(topOffset, 0, Math.Max(0, height - 1));
        var availableHeight = Math.Max(1, height - offset);

        var toolbar = Math.Max(ToolbarHeightPx, Scaled(ToolbarHeightPx, scale));
        var header = Math.Max(HeaderHeightPx, Scaled(HeaderHeightPx, scale));
        var actionBar = Math.Max(ActionBarHeightPx, Scaled(ActionBarHeightPx, scale));
        var rowHeight = Math.Max(BaseRowHeightPx, Scaled(BaseRowHeightPx, scale));

        var compact = width < CompactThresholdPx;

        // 中间传输带：紧凑时压到 32 像素，但仍必须放得下三个 ASCII 箭头字符。
        var transfer = compact ? 32 : Math.Max(TransferWidthPx, Scaled(TransferWidthPx, scale));

        // 右侧「快捷键与操作说明」板块：宽窗口用期望宽度，紧凑模式折半。
        // 必须给两列 + 传输带留位置（每列至少 MinColumnWidthPx），极小窗口直接让位（HelpWidth = 0）。
        var preferredHelp = Math.Max(MinHelpWidthPx, Scaled(PreferredHelpWidthPx, scale));
        var desiredHelp = compact ? Math.Max(MinHelpWidthPx / 2, preferredHelp / 2) : preferredHelp;
        var maxHelp = Math.Max(0, width - ((MinColumnWidthPx * 2) + transfer));
        var helpWidth = Math.Clamp(desiredHelp, 0, maxHelp);

        // ★ 两列等宽是「左右对齐」的前提。剩余宽度先给两列，剩余不足时才让传输带负起责任
        //   —— 但传输带已经是最小值了，所以最终还是得由列来吸收（每列至少 1 像素，绝不出现负宽）。
        var bodyWidth = Math.Max(2, width - helpWidth);
        var allocatable = Math.Max(2, bodyWidth - transfer);
        var columnA = Math.Max(1, allocatable / 2);
        var columnB = Math.Max(1, allocatable - columnA);

        // 行区高度 = 总高 - 工具条 - 表头 - 底栏。三者加起来超过窗口高时，
        // 行区压到 1（而不是负数）——「窗口太小」由 IsCompact 让调用方知道，
        // 但不能让矩形变成负数，那会在 FillRect 里画到客户区外面去。
        var rowsTop = toolbar + header;
        var rowsHeight = Math.Max(1, availableHeight - rowsTop - actionBar);

        var drawerWidth = compact
            ? Math.Max(MinColumnWidthPx, Scaled(PreferredDrawerWidthPx, scale) / 2)
            : Math.Max(MinColumnWidthPx, Scaled(PreferredDrawerWidthPx, scale));

        // 抽屉是覆盖层，但不能宽到把客户区整个盖住：最多占 4/5。
        drawerWidth = Math.Min(drawerWidth, Math.Max(1, width * 4 / 5));

        return new UIFilePairLayout(
            ToolbarTop: offset,
            ToolbarHeight: toolbar,
            HeaderTop: offset + toolbar,
            HeaderHeight: header,
            RowsTop: offset + rowsTop,
            RowsHeight: rowsHeight,
            ColumnALeft: 0,
            ColumnAWidth: columnA,
            TransferLeft: columnA,
            TransferWidth: transfer,
            ColumnBLeft: columnA + transfer,
            ColumnBWidth: columnB,
            ActionBarTop: Math.Max(0, height - actionBar),
            ActionBarHeight: Math.Max(0, Math.Min(actionBar, height)),
            RowHeight: rowHeight,
            DrawerWidth: drawerWidth,
            IsCompact: compact,
            HelpLeft: columnA + transfer + columnB,
            HelpWidth: helpWidth);
    }

    /// <summary>表格区（两列 + 传输带）的右边界 —— 右侧说明板块从这里开始。</summary>
    public int BodyRight => ColumnBLeft + ColumnBWidth;

    /// <summary>抽屉展开时的左边界（从右侧覆盖）。</summary>
    public int DrawerLeft(int clientWidth) => Math.Max(0, Math.Max(1, clientWidth) - DrawerWidth);

    /// <summary>第 <paramref name="row"/> 行（0 = 第一行数据行）的顶边。</summary>
    public int RowTop(int row) => RowsTop + (Math.Max(0, row) * RowHeight);

    /// <summary>某一行的第 <paramref name="visible"/> 个可见行的下标范围检查。</summary>
    public bool IsRowVisible(int row) => row >= 0 && row < VisibleRows;

    private static int Scaled(int value, double scale) => (int)Math.Round(value * scale);
}

/// <summary>文件双列工具条上的可点控件（绘制与命中共用同一份几何）。</summary>
public enum UiPairChip
{
    /// <summary>筛选类别（点一下循环到下一个类别）。</summary>
    Category = 0,

    /// <summary>路径筛选（点一下进入输入态）。</summary>
    Filter = 1,

    /// <summary>详细配置抽屉（点一下展开 / 收起）。</summary>
    Drawer = 2,
}

/// <summary>一个工具条控件的落位（矩形 + 它是什么 + 当前显示文字）。</summary>
/// <param name="Rect">客户区像素矩形。</param>
/// <param name="Chip">控件身份。</param>
/// <param name="Label">当前显示的标签文字（会随状态变化）。</param>
public readonly record struct UiPairChipPlacement(UiRect Rect, UiPairChip Chip, string Label);

/// <summary>
/// 文件双列工具条上的三个可点控件：<c>类别</c> / <c>筛选</c> / <c>详细</c>。
///
/// ### 为什么单独建模
///
/// 工具条上的控件以前是纯文字（"详细配置：已收起"），看得见摸不着；
/// 现在它们和底栏按钮一样要**画与点共用一份几何**，所以做成纯函数。
/// 从右往左摆（详细 → 筛选 → 类别），放不下的控件直接不出现 ——
/// 宁可少一个控件，也不画出压在一起、点不准的按钮。
/// </summary>
public static class UiPairToolbar
{
    /// <summary>控件高度（DPI 96）。</summary>
    public const int ChipHeightPx = 24;

    /// <summary>控件左右内边距（DPI 96）。</summary>
    public const int ChipPaddingPx = 8;

    /// <summary>控件间距（DPI 96）。</summary>
    public const int ChipGapPx = 6;

    /// <summary>工具条右（左）边距（DPI 96）。</summary>
    public const int InsetPx = 8;

    /// <summary>
    /// 算出三个控件的落位（从右往左：详细、筛选、类别）。
    /// </summary>
    /// <param name="layout">双列布局。</param>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="dpi">窗口 DPI（绝对值，96 = 100%）。</param>
    /// <param name="category">当前筛选类别（空 / null = 全部）。</param>
    /// <param name="filterText">当前路径筛选文字（空 = 未筛选）。</param>
    /// <param name="drawerOpen">详细配置抽屉是否展开。</param>
    public static IReadOnlyList<UiPairChipPlacement> Place(
        UIFilePairLayout layout,
        int clientWidth,
        int dpi,
        string? category,
        string? filterText,
        bool drawerOpen)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var width = Math.Max(1, clientWidth);
        var padX = Math.Max(3, (int)Math.Round(ChipPaddingPx * scale));
        var gap = Math.Max(2, (int)Math.Round(ChipGapPx * scale));
        var inset = Math.Max(3, (int)Math.Round(InsetPx * scale));

        var chipHeight = Math.Min(
            Math.Max(10, (int)Math.Round(ChipHeightPx * scale)),
            Math.Max(10, layout.ToolbarHeight - Math.Max(2, (int)Math.Round(4 * scale))));

        var top = layout.ToolbarTop + Math.Max(0, (layout.ToolbarHeight - chipHeight) / 2);

        var entries = new (UiPairChip Chip, string Label)[]
        {
            (UiPairChip.Drawer, drawerOpen ? "详细：展开" : "详细：收起"),
            (UiPairChip.Filter, string.IsNullOrEmpty(filterText) ? "筛选" : $"筛选：{filterText}"),
            (UiPairChip.Category, $"类别：{(string.IsNullOrEmpty(category) ? UiFilePair.AllStates : category)}"),
        };

        var placements = new List<UiPairChipPlacement>(entries.Length);
        var cursor = width - inset;

        foreach (var (chip, label) in entries)
        {
            var chipWidth = (2 * padX) + (int)Math.Round(UiShortcuts.EstimateUnits(label) * UiCommandBar.UnitWidthPx * scale);

            if (cursor - chipWidth < inset)
            {
                // 放不下就不画（也不摆一个被切掉的假按钮）。
                continue;
            }

            placements.Add(new UiPairChipPlacement(
                new UiRect(cursor - chipWidth, top, cursor, top + chipHeight),
                chip,
                label));

            cursor -= chipWidth + gap;
        }

        return placements;
    }

    /// <summary>
    /// 工具条左侧（标题 / 上次同步）可用的右边界：最左那个控件的左边再留一个间距。
    /// 没有控件时退回右边距。
    /// </summary>
    /// <param name="placements"><see cref="Place"/> 的结果。</param>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static int ContentRight(IReadOnlyList<UiPairChipPlacement> placements, int clientWidth, int dpi)
    {
        ArgumentNullException.ThrowIfNull(placements);

        var scale = Math.Max(96, dpi) / 96.0;
        var gap = Math.Max(2, (int)Math.Round(ChipGapPx * scale));
        var inset = Math.Max(3, (int)Math.Round(InsetPx * scale));
        var right = Math.Max(1, clientWidth) - inset;

        foreach (var placement in placements)
        {
            right = Math.Min(right, placement.Rect.Left - gap);
        }

        return Math.Max(0, right);
    }

    /// <summary>命中测试：点中了哪个控件（没有则 null）。</summary>
    /// <param name="placements"><see cref="Place"/> 的结果。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static UiPairChip? Hit(IReadOnlyList<UiPairChipPlacement> placements, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(placements);

        foreach (var placement in placements)
        {
            if (placement.Rect.Contains(x, y))
            {
                return placement.Chip;
            }
        }

        return null;
    }
}

/// <summary>
/// 文件双列的鼠标命中（行 / 抽屉）—— 纯函数，可穷举断言。
///
/// 这些函数是「点到了什么」的唯一答案：窗口只用它们决定选中哪一行、
/// 是不是被抽屉挡住 —— 绘制里的行几何与这里必须一致（行高与滚动都来自
/// <see cref="UIFilePairLayout"/>）。
/// </summary>
public static class UiPairHits
{
    /// <summary>
    /// 点在双列表格区里是哪一行（**页内可见行下标**，已加滚动偏移）。
    /// 返回 -1 表示没点在任何数据行上（表头 / 说明板块 / 底栏 / 末行以下的空白）。
    /// </summary>
    /// <param name="layout">双列布局。</param>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="actionBarTop">底栏顶边（行区不得画到底栏上）。</param>
    /// <param name="scrollTop">当前滚动到的页内下标。</param>
    /// <param name="visibleCount">筛选后可见的行数。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static int RowAt(
        UIFilePairLayout layout,
        int clientWidth,
        int actionBarTop,
        int scrollTop,
        int visibleCount,
        int x,
        int y)
    {
        if (visibleCount <= 0 || x < 0 || x >= layout.BodyRight)
        {
            return -1;
        }

        var rowsBottom = Math.Min(layout.RowsTop + layout.RowsHeight, actionBarTop);

        if (y < layout.RowsTop || y >= rowsBottom)
        {
            return -1;
        }

        var row = Math.Max(0, (y - layout.RowsTop) / Math.Max(1, layout.RowHeight));
        var index = Math.Max(0, scrollTop) + row;

        return index < visibleCount ? index : -1;
    }

    /// <summary>点是否落在展开的「详细配置」抽屉上（抽屉覆盖层，点它不应选中背后的行）。</summary>
    /// <param name="layout">双列布局。</param>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="actionBarTop">底栏顶边。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static bool InDrawer(UIFilePairLayout layout, int clientWidth, int actionBarTop, int x, int y)
    {
        if (x < layout.DrawerLeft(clientWidth))
        {
            return false;
        }

        return y >= layout.ToolbarTop + layout.ToolbarHeight && y < actionBarTop;
    }
}
