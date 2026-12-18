using System.Globalization;

using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>任务列表的列。</summary>
public enum UiTaskColumn
{
    /// <summary>任务名称（唯一永不超过宽的列）。</summary>
    Name = 0,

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
    /// <summary>方向列宽（96 DPI 基准）。</summary>
    public const int DirectionWidthPx = 72;

    /// <summary>状态列宽（96 DPI 基准）。要放得下「● 恢复中」三个字。</summary>
    public const int StateWidthPx = 78;

    /// <summary>数字列宽（96 DPI 基准）。</summary>
    public const int NumericWidthPx = 48;

    /// <summary>上次扫描列宽（96 DPI 基准）。要放得下「12-18 13:20」。</summary>
    public const int ScannedWidthPx = 104;

    /// <summary>名称列的最小宽度。再窄就说明窗口太窄了。</summary>
    public const int NameMinWidthPx = 150;

    /// <summary>列表区左右内边距（96 DPI 基准）。</summary>
    public const int PaddingPx = 10;

    /// <summary>列与列之间的间隔（96 DPI 基准）。</summary>
    public const int GapPx = 8;

    /// <summary>
    /// 窄到放不下时，**按这个顺序丢列**。
    ///
    /// ★ 名称列永不在这个列表里 —— 任务名是这个列表里最重要的信息。
    /// </summary>
    private static readonly UiTaskColumn[] DropOrder =
    [
        UiTaskColumn.Scanned,
        UiTaskColumn.Recovery,
        UiTaskColumn.Conflicts,
        UiTaskColumn.State,
        UiTaskColumn.Direction,
    ];

    /// <summary>列宽（96 DPI 基准）。</summary>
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
            var fixedWidth = 0;

            foreach (var column in new[] { UiTaskColumn.Direction, UiTaskColumn.State, UiTaskColumn.Conflicts, UiTaskColumn.Recovery, UiTaskColumn.Scanned })
            {
                if (!dropped.Contains(column))
                {
                    fixedWidth += Scaled(WidthOf(column));
                }
            }

            var gaps = Scaled(GapPx) * (5 - dropped.Count);
            var nameWidth = availableWidth - fixedWidth - gaps;

            if (nameWidth >= Scaled(NameMinWidthPx) || dropped.Count >= DropOrder.Length)
            {
                return Build(availableWidth, dropped, Scaled, scale);
            }

            // 还是太窄：按 DropOrder 丢下一列。
            var next = DropOrder[dropped.Count];

            dropped.Add(next);
        }
    }

    /// <summary>按最终保留的列算出每列的左右边界。</summary>
    private static UiTaskColumns Build(int availableWidth, HashSet<UiTaskColumn> dropped, Func<int, int> scaled, double scale)
    {
        _ = scale;

        var order = new[]
        {
            UiTaskColumn.Name,
            UiTaskColumn.Direction,
            UiTaskColumn.State,
            UiTaskColumn.Conflicts,
            UiTaskColumn.Recovery,
            UiTaskColumn.Scanned,
        };

        var specs = new List<UiTaskColumnSpec>(order.Length);
        var left = scaled(PaddingPx);

        // 先算固定列的总宽，名称列拿剩下的。
        var fixedWidth = 0;

        foreach (var column in order)
        {
            if (column == UiTaskColumn.Name || dropped.Contains(column))
            {
                continue;
            }

            fixedWidth += scaled(WidthOf(column));
        }

        var gaps = scaled(GapPx) * (order.Length - 1 - dropped.Count);
        var nameWidth = Math.Max(0, availableWidth - fixedWidth - gaps - scaled(PaddingPx) * 2);

        foreach (var column in order)
        {
            int width;

            if (column == UiTaskColumn.Name)
            {
                width = nameWidth;
            }
            else if (dropped.Contains(column))
            {
                continue;
            }
            else
            {
                width = scaled(WidthOf(column));
            }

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
