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
    public static UIFilePairLayout Compute(int clientWidth, int clientHeight, int dpi = 96)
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
        var rowsHeight = Math.Max(1, height - rowsTop - actionBar);

        var drawerWidth = compact
            ? Math.Max(MinColumnWidthPx, Scaled(PreferredDrawerWidthPx, scale) / 2)
            : Math.Max(MinColumnWidthPx, Scaled(PreferredDrawerWidthPx, scale));

        // 抽屉是覆盖层，但不能宽到把客户区整个盖住：最多占 4/5。
        drawerWidth = Math.Min(drawerWidth, Math.Max(1, width * 4 / 5));

        return new UIFilePairLayout(
            ToolbarTop: 0,
            ToolbarHeight: toolbar,
            HeaderTop: toolbar,
            HeaderHeight: header,
            RowsTop: rowsTop,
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
