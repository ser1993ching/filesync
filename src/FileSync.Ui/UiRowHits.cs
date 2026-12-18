namespace FileSync.Ui;

/// <summary>
/// 列表区行命中（任务列表 / 配置字段）：绘制与点击共用同一份几何。
///
/// ★ 坐标基准是**绘制用的列表区**（<c>DetailArea()</c>，已经扣掉顶部 26 px 标题条），
/// 不是 <c>_layout.DetailTop</c>。以前点击拿 <c>DetailTop</c> 算行号、
/// 绘制却从 <c>DetailTop + 26</c> 开始，正好差出一行多 —— 点第 2 个字段却选中了第 3 个。
/// </summary>
public static class UiRowHits
{
    /// <summary>
    /// 点在哪一条数据行上（返回 0 基的行号，不含表头偏移的页内下标；
    /// 没点中 / 点在表头 / 越界都返回 -1）。
    /// </summary>
    /// <param name="area">列表区矩形（<c>DetailArea()</c>）。</param>
    /// <param name="rowHeight">行高（DPI 缩放后）。</param>
    /// <param name="headerRows">顶部固定表头占的行数（0 = 没有表头）。</param>
    /// <param name="scrollTop">页内滚动起点。</param>
    /// <param name="count">数据条数。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static int RowAt(UiRect area, int rowHeight, int headerRows, int scrollTop, int count, int x, int y)
    {
        if (count <= 0 || rowHeight <= 0 || !area.Contains(x, y))
        {
            return -1;
        }

        var row = ((y - area.Top) / rowHeight) - Math.Max(0, headerRows);

        if (row < 0)
        {
            return -1;
        }

        var index = scrollTop + row;

        return index >= 0 && index < count ? index : -1;
    }

    /// <summary>是否点在固定表头那一行上。</summary>
    /// <param name="area">列表区矩形。</param>
    /// <param name="rowHeight">行高。</param>
    /// <param name="headerRows">表头占的行数（0 = 没有表头）。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static bool OnHeader(UiRect area, int rowHeight, int headerRows, int x, int y)
    {
        if (headerRows <= 0 || rowHeight <= 0 || !area.Contains(x, y))
        {
            return false;
        }

        return (y - area.Top) / rowHeight < headerRows;
    }
}
