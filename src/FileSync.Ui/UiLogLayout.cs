namespace FileSync.Ui;

/// <summary>
/// 日志页左侧面板的几何：顶部两个可点标签页（日志文件 / 完成项）+ 下方内容区。
///
/// 和 <see cref="UiPairToolbar"/> 一样是**纯函数**：绘制与命中用同一份结果，
/// 可以无窗口穷举单测，不会出现「看到的位置点不到」。
/// </summary>
/// <param name="Area">整个左侧面板矩形（<c>SummaryArea()</c>）。</param>
/// <param name="LogsTab">「日志文件」标签页。</param>
/// <param name="CompletedTab">「完成项」标签页。</param>
/// <param name="Content">标签页下方的内容区（日志文件列表 / 完成项说明）。</param>
/// <param name="RowHeight">内容区行高（DPI 缩放后）。</param>
/// <param name="VisibleRows">内容区能放下的完整行数（≥ 0）。</param>
public readonly record struct UiLogPanelLayout(
    UiRect Area,
    UiRect LogsTab,
    UiRect CompletedTab,
    UiRect Content,
    int RowHeight,
    int VisibleRows);

/// <summary>日志页左侧面板的排布与命中（共用的唯一一份几何）。</summary>
public static class UiLogPanel
{
    /// <summary>标签页高度（DPI 96）。</summary>
    public const int TabHeightPx = 26;

    /// <summary>两个标签页之间的间隙（DPI 96）。</summary>
    public const int TabGapPx = 4;

    /// <summary>面板左右边距（DPI 96）。</summary>
    public const int InsetPx = 8;

    /// <summary>标签页与内容区之间的间隙（DPI 96）。</summary>
    public const int ContentGapPx = 6;

    /// <summary>按面板矩形、行高与 DPI 算出标签页与内容区。</summary>
    /// <param name="area">左侧面板矩形。</param>
    /// <param name="rowHeight">行高（DPI 缩放后）。</param>
    /// <param name="dpi">窗口 DPI（绝对值，96 = 100%）。</param>
    public static UiLogPanelLayout Compute(UiRect area, int rowHeight, int dpi)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var inset = Math.Max(4, (int)Math.Round(InsetPx * scale));
        var gap = Math.Max(2, (int)Math.Round(TabGapPx * scale));
        var contentGap = Math.Max(2, (int)Math.Round(ContentGapPx * scale));

        var innerLeft = area.Left + inset;
        var innerRight = Math.Max(innerLeft, area.Right - inset);

        // 标签页高度不越过面板；面板高度不够时也不画成负高。
        var tabHeight = Math.Min(Math.Max(12, (int)Math.Round(TabHeightPx * scale)), Math.Max(0, area.Height));
        var tabWidth = Math.Max(0, (innerRight - innerLeft - gap) / 2);

        var logsTab = new UiRect(
            innerLeft,
            area.Top,
            innerLeft + tabWidth,
            area.Top + tabHeight);

        var completedLeft = innerLeft + tabWidth + gap;
        var completedTab = new UiRect(
            completedLeft,
            area.Top,
            Math.Min(innerRight, completedLeft + tabWidth),
            area.Top + tabHeight);

        var contentTop = Math.Min(area.Bottom, area.Top + tabHeight + contentGap);
        var content = new UiRect(innerLeft, contentTop, innerRight, area.Bottom);

        var row = Math.Max(1, rowHeight);
        var visibleRows = content.Height <= 0 ? 0 : content.Height / row;

        return new UiLogPanelLayout(area, logsTab, completedTab, content, row, visibleRows);
    }

    /// <summary>命中测试：点在哪个标签页上（都没点中返回 null）。</summary>
    /// <param name="layout">面板几何。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static UiLogMode? HitTab(UiLogPanelLayout layout, int x, int y)
    {
        if (layout.LogsTab.Contains(x, y))
        {
            return UiLogMode.Logs;
        }

        if (layout.CompletedTab.Contains(x, y))
        {
            return UiLogMode.Completed;
        }

        return null;
    }

    /// <summary>
    /// 命中测试：点在日志文件列表的哪一项上（返回文件下标；没点中返回 -1）。
    /// 只判内容区，不会把标签页或面板外的点击算成文件行。
    /// </summary>
    /// <param name="layout">面板几何。</param>
    /// <param name="scrollTop">列表的页内滚动起点。</param>
    /// <param name="count">文件总数。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static int FileRowAt(UiLogPanelLayout layout, int scrollTop, int count, int x, int y)
    {
        if (count <= 0 || !layout.Content.Contains(x, y) || layout.RowHeight <= 0)
        {
            return -1;
        }

        var row = (y - layout.Content.Top) / layout.RowHeight;

        if (row < 0 || row >= layout.VisibleRows)
        {
            return -1;
        }

        var index = scrollTop + row;

        return index >= 0 && index < count ? index : -1;
    }
}
