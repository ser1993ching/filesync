using System.Globalization;

using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>任务列表的列。</summary>
public enum UiTaskColumn
{
    /// <summary>任务名称。</summary>
    Name = 0,

    /// <summary>A 端同步目录（users 要求与 B 拆成两列）。</summary>
    RootA,

    /// <summary>B 端同步目录。</summary>
    RootB,

    /// <summary>同步方向。</summary>
    Direction,

    /// <summary>运行状态。</summary>
    State,

    /// <summary>待处理冲突数。</summary>
    Conflicts,

    /// <summary>待恢复项数。</summary>
    Recovery,

    /// <summary>上次完整扫描时间。</summary>
    Scanned,
}

/// <summary>一列在列表区里的位置（相对列表区左边界）。</summary>
/// <param name="Column">列种类。</param>
/// <param name="Left">列左边界（相对列表区左边界；绘制时先 <see cref="UiTaskColumns.Shift"/> 到客户区坐标）。</param>
/// <param name="Right">列右边界（相对列表区左边界）。</param>
/// <param name="RightAligned">内容是否右对齐（数字列右对齐才好扫读）。</param>
public readonly record struct UiTaskColumnSpec(
    UiTaskColumn Column,
    int Left,
    int Right,
    bool RightAligned);

/// <summary>
/// 任务列表的**列布局**（纯函数，无 Win32）。
///
/// ### 为什么要有这个
///
/// 之前一行任务是这么画的：
/// <code>
/// ui-check-task   [双向]   空闲   冲突 0   恢复 0
/// </code>
/// —— 用三个空格拼出来的<b>散文串</b>。列不对齐、不能扫读、超长就糊成一团。
///
/// 专业做法是**真表格**：固定列、固定列宽、数字右对齐、表头固定在顶部。
/// 但列宽必须随窗口宽度与 DPI 变化，所以单独抽成纯函数：
/// 这样「窄窗口下先丢哪一列」这类规则可以<b>离线穷举断言</b>，
/// 不用起窗口、不用截图。
/// </summary>
public sealed record UiTaskColumns(IReadOnlyList<UiTaskColumnSpec> Specs)
{
    /// <summary>方向列宽（96 DPI 基准）。要放得下「A→B」三字符。</summary>
    public const int DirectionWidthPx = 56;

    /// <summary>状态列宽（96 DPI 基准）。要放得下「● 恢复中」三个字。</summary>
    public const int StateWidthPx = 78;

    /// <summary>数字列宽（96 DPI 基准）。</summary>
    public const int NumericWidthPx = 42;

    /// <summary>上次扫描列宽（96 DPI 基准）。要放得下「12-18 13:20」。</summary>
    public const int ScannedWidthPx = 96;

    /// <summary>名称列的最小宽度。再窄就说明窗口太窄了。</summary>
    public const int NameMinWidthPx = 120;

    /// <summary>
    /// 目录列（<see cref="UiTaskColumn.RootA"/> / <see cref="UiTaskColumn.RootB"/>）的最小宽度。
    ///
    /// ★ 用户要求「名称显示的宽度足够，尽量不截断」，所以目录列按**剩余宽度**等分，
    /// 不做「固定窄列 + 省略号」那一套；只有窗口真窄到放不下时才按 <see cref="DropOrder"/> 让它们先走。
    /// </summary>
    public const int RootMinWidthPx = 140;

    /// <summary>列表区左右内边距（96 DPI 基准）。</summary>
    public const int PaddingPx = 10;

    /// <summary>列与列之间的间隔（96 DPI 基准）。</summary>
    public const int GapPx = 8;

    /// <summary>
    /// 窄到放不下时，**按这个顺序丢列**（先丢最不重要的）。
    ///
    /// ★ 名称列永不在这个列表里 —— 任务名是这个列表里最重要的信息。
    /// ★ 目录列排在最后两位：用户明确要「尽量不截断路径」，所以宁可先丢状态 / 方向，
    ///   也不先丢路径；真窄到没救才砍目录列。
    /// </summary>
    private static readonly UiTaskColumn[] DropOrder =
    [
        UiTaskColumn.Scanned,
        UiTaskColumn.Recovery,
        UiTaskColumn.Conflicts,
        UiTaskColumn.State,
        UiTaskColumn.Direction,
        UiTaskColumn.RootB,
        UiTaskColumn.RootA,
    ];

    /// <summary>有固定宽度的列（从宽到窄时按这些宽度扣）。目录列吃剩余宽度，不在这里。</summary>
    private static readonly UiTaskColumn[] FixedColumns =
    [
        UiTaskColumn.Direction,
        UiTaskColumn.State,
        UiTaskColumn.Conflicts,
        UiTaskColumn.Recovery,
        UiTaskColumn.Scanned,
    ];

    /// <summary>标题顺序（也是绘制顺序）。</summary>
    private static readonly UiTaskColumn[] ColumnOrder =
    [
        UiTaskColumn.Name,
        UiTaskColumn.RootA,
        UiTaskColumn.RootB,
        UiTaskColumn.Direction,
        UiTaskColumn.State,
        UiTaskColumn.Conflicts,
        UiTaskColumn.Recovery,
        UiTaskColumn.Scanned,
    ];

    /// <summary>列宽（96 DPI 基准）。目录列吃剩余宽度，这里返回 0。</summary>
    private static int WidthOf(UiTaskColumn column) => column switch
    {
        UiTaskColumn.Direction => DirectionWidthPx,
        UiTaskColumn.State => StateWidthPx,
        UiTaskColumn.Conflicts => NumericWidthPx,
        UiTaskColumn.Recovery => NumericWidthPx,
        UiTaskColumn.Scanned => ScannedWidthPx,
        _ => 0,
    };

    /// <summary>
    /// 名称列宽占总剩余宽度的比例（剩下给 A / B 两列等分）。
    ///
    /// 任务名通常比路径短得多；把大头让给路径，路径才「尽量不截断」。
    /// </summary>
    private const double NameShareOfRemainder = 0.34;

    /// <summary>
    /// 按可用宽度算列布局。
    /// </summary>
    /// <param name="availableWidth">列表区可用宽度（客户区像素，已扣内边距更稳）。</param>
    /// <param name="scalePercent">DPI 缩放百分比（100 = 96 DPI）。</param>
    /// <returns>列布局。</returns>
    public static UiTaskColumns Compute(int availableWidth, int scalePercent = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableWidth);
        ArgumentOutOfRangeException.ThrowIfLessThan(scalePercent, 100);

        var scale = scalePercent / 100.0;

        int Scaled(int px) => (int)Math.Round(px * scale);

        var dropped = new HashSet<UiTaskColumn>();

        while (true)
        {
            var remainder = RemainderAfterFixed(availableWidth, dropped, Scaled);
            var hasRootA = !dropped.Contains(UiTaskColumn.RootA);
            var hasRootB = !dropped.Contains(UiTaskColumn.RootB);

            var (nameWidth, rootWidth) = SplitRemainder(remainder, hasRootA, hasRootB);

            var nameOk = nameWidth >= Scaled(NameMinWidthPx);
            var rootOk = !hasRootA || rootWidth >= Scaled(RootMinWidthPx);

            // ★ 已经不能再丢了（dropOrder 用完）就停 —— 否则 dropped.Count 会越界，
            //   而且把名称列也“丢”掉会让部门永远没有列可画（真机上就是全空表）。
            if (nameOk && rootOk)
            {
                return Build(availableWidth, dropped, Scaled);
            }

            if (dropped.Count >= DropOrder.Length)
            {
                // 窗口真的窄到没救：保留名称列，其他列全丢，名称拿全部宽度。
                return Build(availableWidth, dropped, Scaled);
            }

            dropped.Add(DropOrder[dropped.Count]);
        }
    }

    /// <summary>
    /// 把剩余宽度分给「名称 / 目录」：名称占 <see cref="NameShareOfRemainder"/>，
    /// 剩下的按目录列数量平分。
    ///
    /// 单独抽出来是因为 <see cref="Compute"/> 的循环与 <see cref="Build"/> 必须用**同一套算法**，
    /// 否则“判够不够”与“真画多宽”会不一致（一个边界会让两处结果差 1px，表头与数据列错位）。
    /// </summary>
    private static (int NameWidth, int RootWidth) SplitRemainder(int remainder, bool hasRootA, bool hasRootB)
    {
        var nameShare = hasRootB ? NameShareOfRemainder : hasRootA ? 0.46 : 1.0;
        var nameWidth = (int)Math.Round(Math.Max(0, remainder) * nameShare);
        var rootWidth = hasRootB
            ? (Math.Max(0, remainder) - nameWidth) / 2
            : hasRootA ? Math.Max(0, remainder) - nameWidth : int.MaxValue;

        return (nameWidth, rootWidth);
    }

    /// <summary>扣掉固定列与间隔之后，留给「名称 + 目录」的宽度。</summary>
    private static int RemainderAfterFixed(int availableWidth, HashSet<UiTaskColumn> dropped, Func<int, int> scaled)
    {
        var fixedWidth = 0;

        foreach (var column in FixedColumns)
        {
            if (!dropped.Contains(column))
            {
                fixedWidth += scaled(WidthOf(column));
            }
        }

        var live = 0;

        foreach (var column in ColumnOrder)
        {
            if (!dropped.Contains(column))
            {
                live++;
            }
        }

        var gaps = scaled(GapPx) * Math.Max(0, live - 1);

        return Math.Max(0, availableWidth - fixedWidth - gaps - (scaled(PaddingPx) * 2));
    }

    /// <summary>按最终保留的列算出每列的左右边界。</summary>
    private static UiTaskColumns Build(int availableWidth, HashSet<UiTaskColumn> dropped, Func<int, int> scaled)
    {
        var remainder = RemainderAfterFixed(availableWidth, dropped, scaled);

        var hasRootA = !dropped.Contains(UiTaskColumn.RootA);
        var hasRootB = !dropped.Contains(UiTaskColumn.RootB);

        var (nameWidth, _) = SplitRemainder(remainder, hasRootA, hasRootB);

        int rootAWidth = 0;
        int rootBWidth = 0;

        if (hasRootB)
        {
            rootAWidth = (Math.Max(0, remainder) - nameWidth) / 2;
            rootBWidth = Math.Max(0, remainder) - nameWidth - rootAWidth;
        }
        else if (hasRootA)
        {
            rootAWidth = Math.Max(0, remainder) - nameWidth;
        }

        var specs = new List<UiTaskColumnSpec>(ColumnOrder.Length);
        var left = scaled(PaddingPx);

        foreach (var column in ColumnOrder)
        {
            if (dropped.Contains(column))
            {
                continue;
            }

            var width = column switch
            {
                UiTaskColumn.Name => Math.Max(0, nameWidth),
                UiTaskColumn.RootA => Math.Max(0, rootAWidth),
                UiTaskColumn.RootB => Math.Max(0, rootBWidth),
                _ => scaled(WidthOf(column)),
            };

            specs.Add(new UiTaskColumnSpec(
                column,
                left,
                left + width,
                column is UiTaskColumn.Conflicts or UiTaskColumn.Recovery));

            left += width + scaled(GapPx);
        }

        return new UiTaskColumns(specs);
    }

    /// <summary>
    /// 把整套列坐标平移到客户区（加上列表区左边界）。
    ///
    /// ★ <see cref="Compute"/> 返回的是**相对列表区**的坐标：绘制与点击必须用同一个原点。
    /// 真机事故（WORKLOG §92）：绘制表头/行时直接用了相对坐标，而点击命中和选中底色
    /// 用的是 <c>DetailArea.Left</c> —— 表格画到左侧概要栏上、点可见行选不中。
    /// 所有绘制路径都必须先调本方法，再使用返回的 <see cref="UiTaskColumnSpec.Left"/>。
    /// </summary>
    /// <param name="deltaX">列表区左边界的客户区 x 坐标。</param>
    /// <returns>平移后的列布局。</returns>
    public UiTaskColumns Shift(int deltaX)
    {
        if (deltaX == 0)
        {
            return this;
        }

        var shifted = new List<UiTaskColumnSpec>(Specs.Count);

        foreach (var spec in Specs)
        {
            shifted.Add(spec with { Left = spec.Left + deltaX, Right = spec.Right + deltaX });
        }

        return new UiTaskColumns(shifted);
    }

    /// <summary>取某一列的规格；该列不存在（被丢弃）时返回 null。</summary>
    /// <param name="column">列种类。</param>
    /// <returns>列规格，或 null。</returns>
    public UiTaskColumnSpec? Find(UiTaskColumn column)
    {
        foreach (var spec in Specs)
        {
            if (spec.Column == column)
            {
                return spec;
            }
        }

        return null;
    }

    /// <summary>这一列在不在（没被丢弃）。</summary>
    /// <param name="column">列种类。</param>
    /// <returns>在则 true。</returns>
    public bool Has(UiTaskColumn column) => Find(column) is not null;

    /// <summary>列的显示名（表头用）。</summary>
    /// <param name="column">列种类。</param>
    /// <returns>表头文字。</returns>
    public static string HeaderOf(UiTaskColumn column) => column switch
    {
        UiTaskColumn.Name => "名称",
        UiTaskColumn.RootA => "文件夹 A",
        UiTaskColumn.RootB => "文件夹 B",
        UiTaskColumn.Direction => "方向",
        UiTaskColumn.State => "状态",
        UiTaskColumn.Conflicts => "冲突",
        UiTaskColumn.Recovery => "恢复",
        UiTaskColumn.Scanned => "上次扫描",
        _ => "",
    };

    /// <summary>
    /// 取一条任务在某一列里的**文字**。
    ///
    /// 状态列**不带色点** —— 色点由绘制层单独画（见 <see cref="StateBadge"/>），
    /// 因为色点要按状态上色，而一段文字只能有一个颜色。
    /// </summary>
    /// <param name="column">列种类。</param>
    /// <param name="task">任务摘要。</param>
    /// <returns>该列要画的文字。</returns>
    public static string CellText(UiTaskColumn column, TaskSummary task)
    {
        ArgumentNullException.ThrowIfNull(task);

        return column switch
        {
            UiTaskColumn.Name => task.Name,
            UiTaskColumn.RootA => RootText(task.RootA),
            UiTaskColumn.RootB => RootText(task.RootB),
            UiTaskColumn.Direction => DirectionText(task.Direction),
            UiTaskColumn.State => StateText(task.State),
            UiTaskColumn.Conflicts => task.PendingConflicts.ToString(CultureInfo.InvariantCulture),
            UiTaskColumn.Recovery => task.PendingRecoveryItems.ToString(CultureInfo.InvariantCulture),

            // 固定宽度列：统一 MM-dd HH:mm，不随区域设置变（列宽是按这个格式算的）。
            UiTaskColumn.Scanned => task.LastCompleteScanAtUtc is { } scan
                ? scan.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "—",
            _ => "",
        };
    }

    /// <summary>
    /// 目录列的文字：原样显示，**不做缩短**（用户要「尽量不截断名称」）；
    /// 太长时由绘制层的 <c>DT_PATH_ELLIPSIS</c> 在**路径分隔符处**截断，
    /// 比从句尾直接切掉半拉文件名好读得多。
    /// </summary>
    /// <param name="root">目录路径。</param>
    /// <returns>要画的文字。</returns>
    public static string RootText(string root) => string.IsNullOrWhiteSpace(root) ? "—" : root;

    /// <summary>
    /// 这一列是否按**路径**方式截断（在分隔符处省略，保留末尾文件名）。
    /// 目录列用 <see cref="RootText"/> 的同源规则，绘制层据此选 <c>DT_PATH_ELLIPSIS</c>。
    /// </summary>
    /// <param name="column">列种类。</param>
    /// <returns>是路径列则 true。</returns>
    public static bool IsPathColumn(UiTaskColumn column) =>
        column is UiTaskColumn.RootA or UiTaskColumn.RootB;

    /// <summary>
    /// 状态色点：一个字 + 一个颜色。
    ///
    /// ★ **颜色不是唯一线索**：进行中用实心 <c>●</c>、空闲/暂停用空心 <c>○</c>，
    /// 色觉障碍用户也能从字形区分「在忙」和「闲着」。文字列本身也在，所以是三重线索。
    /// </summary>
    /// <param name="state">运行状态。</param>
    /// <param name="color">色点的颜色。</param>
    /// <returns>色点字形与颜色，用不到色点时返回 null。</returns>
    public static (char Glyph, uint Color)? StateBadge(TaskRunState state) => state switch
    {
        // 在干活：品牌橙（填充色，不是文字色）。
        TaskRunState.Starting or TaskRunState.Scanning
            or TaskRunState.Planning or TaskRunState.Executing => ('●', UiTheme.Accent),

        // 恢复中：深琥珀，与橙在三种色觉下都可区分（见 WORKLOG §80.3）。
        TaskRunState.Recovering => ('●', UiTheme.Warning),

        // 失败：红。
        TaskRunState.Failed => ('●', UiTheme.Danger),

        // 空闲 / 暂停：空心灰点 —— 「没在动」。
        TaskRunState.Idle or TaskRunState.Paused => ('○', UiTheme.Muted),
        _ => null,
    };

    /// <summary>同步方向的人话（与详情区口径一致）。</summary>
    /// <param name="direction">方向。</param>
    /// <returns>显示文字。</returns>
    public static string DirectionText(SyncDirection direction) => direction switch
    {
        SyncDirection.OneWayToB => "A→B",
        SyncDirection.OneWayToA => "B→A",
        _ => "双向",
    };

    /// <summary>运行状态的人话（与详情区口径一致）。</summary>
    /// <param name="state">状态。</param>
    /// <returns>显示文字。</returns>
    public static string StateText(TaskRunState state) => state switch
    {
        TaskRunState.Idle => "空闲",
        TaskRunState.Starting => "启动中",
        TaskRunState.Scanning => "扫描中",
        TaskRunState.Planning => "计划中",
        TaskRunState.Executing => "执行中",
        TaskRunState.Recovering => "恢复中",
        TaskRunState.Paused => "已暂停",
        TaskRunState.Failed => "失败",
        _ => "未知",
    };

    /// <summary>
    /// 选中行左侧强调条的宽度（96 DPI 基准；0 表示不画）。
    ///
    /// 抽成常量是因为它要算进名称列的左偏移 —— 否则强调条会压在任务名上。
    /// </summary>
    public const int SelectionBarWidthPx = 3;
}
