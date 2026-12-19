namespace FileSync.Ui;

/// <summary>「新建任务」对话框里的可点区域。</summary>
public enum UiNewTaskHit
{
    /// <summary>没点中可交互区域。</summary>
    None = 0,

    /// <summary>A 端目录行（点击打开文件夹选择框）。</summary>
    RowA,

    /// <summary>B 端目录行（点击打开文件夹选择框）。</summary>
    RowB,

    /// <summary>「创建」按钮。</summary>
    Primary,

    /// <summary>「取消」按钮。</summary>
    Secondary,
}

/// <summary>「新建任务」对话框的几何（画和点共用同一份）。</summary>
public readonly record struct UiNewTaskGeometry(
    UiRect Area,
    UiRect Header,
    UiRect RowA,
    UiRect RowB,
    UiRect RowName,
    UiRect BrowseA,
    UiRect BrowseB,
    UiRect Message,
    UiRect Primary,
    UiRect Secondary,
    int RowHeight);

/// <summary>
/// 「新建任务」对话框的纯几何（无 Win32，可穷举测试）。
///
/// 和 <see cref="UiOverlays"/> 一样：绘制与鼠标命中必须用同一份矩形，
/// 否则会出现「看到的位置点不到」。
/// </summary>
public static class UiNewTaskLayout
{
    /// <summary>对话框最大宽（DPI 96）。</summary>
    public const int MaxWidthPx = 620;

    /// <summary>对话框最大高（DPI 96）。</summary>
    public const int MaxHeightPx = 330;

    /// <summary>左右内边距（DPI 96）。</summary>
    public const int InsetPx = 16;

    /// <summary>「浏览…」按钮宽（DPI 96）。</summary>
    public const int BrowseWidthPx = 72;

    /// <summary>行最小高度（DPI 96）。</summary>
    public const int RowHeightPx = 30;

    /// <summary>对话框矩形（居中偏上）。</summary>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="clientHeight">客户区高。</param>
    /// <param name="dpi">窗口 DPI（用于按比例放大 96 DPI 基准的上限）。</param>
    public static UiRect Area(int clientWidth, int clientHeight, int dpi = 96)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var maxWidth = (int)Math.Round(MaxWidthPx * scale);
        var maxHeight = (int)Math.Round(MaxHeightPx * scale);
        var margin = Math.Max(20, (int)Math.Round(20 * scale));
        var width = Math.Max(1, Math.Min(Math.Max(1, clientWidth - (2 * margin)), maxWidth));
        var height = Math.Max(1, Math.Min(Math.Max(1, clientHeight - (2 * margin)), maxHeight));
        var left = Math.Max(0, (clientWidth - width) / 2);
        var top = Math.Max(0, ((clientHeight - height) / 2) - margin);

        return new UiRect(left, top, left + width, top + height);
    }

    /// <summary>按客户区尺寸、行高与 DPI 算出全部矩形。</summary>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="clientHeight">客户区高。</param>
    /// <param name="rowHeight">当前行高（DPI 缩放后）。</param>
    /// <param name="dpi">窗口 DPI（绝对值，96 = 100%）。</param>
    public static UiNewTaskGeometry Compute(int clientWidth, int clientHeight, int rowHeight, int dpi = 96)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var area = Area(clientWidth, clientHeight, dpi);
        var inset = Math.Max(4, (int)Math.Round(InsetPx * scale));
        var left = Math.Min(area.Right - 1, area.Left + inset);
        var right = Math.Max(left, area.Right - inset);

        var line = Math.Max(12, rowHeight);
        var headerTop = Math.Min(area.Bottom, area.Top + Math.Max(4, (int)Math.Round(12 * scale)));
        var header = new UiRect(left, headerTop, right, Math.Min(area.Bottom, headerTop + line));

        var rowH = Math.Max(line, (int)Math.Round(RowHeightPx * scale));
        var gap = Math.Max(4, (int)Math.Round(8 * scale));
        var rowsTop = header.Bottom + gap;

        var (primary, secondary) = UiOverlays.NewTaskButtons(area, dpi);

        var rowA = ClampRow(left, right, rowsTop, rowH, area);
        var rowB = ClampRow(left, right, rowA.Bottom + gap, rowH, area);
        var rowName = ClampRow(left, right, rowB.Bottom + gap, rowH, area);

        var browseWidth = Math.Max(0, Math.Min(
            (int)Math.Round(BrowseWidthPx * scale),
            Math.Max(0, (right - left) - 8)));
        var pad = Math.Max(2, (int)Math.Round(4 * scale));

        var browseA = ClampRow(
            Math.Max(left, rowA.Right - browseWidth - pad),
            Math.Max(left, rowA.Right - pad),
            rowA.Top + pad,
            Math.Max(0, rowA.Height - (2 * pad)),
            area);

        var browseB = ClampRow(
            Math.Max(left, rowB.Right - browseWidth - pad),
            Math.Max(left, rowB.Right - pad),
            rowB.Top + pad,
            Math.Max(0, rowB.Height - (2 * pad)),
            area);

        var messageTop = Math.Min(area.Bottom, rowName.Bottom + gap);
        var messageBottom = Math.Max(messageTop, Math.Min(area.Bottom, primary.Top - gap));
        var message = new UiRect(left, messageTop, right, messageBottom);

        return new UiNewTaskGeometry(
            Area: area,
            Header: header,
            RowA: rowA,
            RowB: rowB,
            RowName: rowName,
            BrowseA: browseA,
            BrowseB: browseB,
            Message: message,
            Primary: primary,
            Secondary: secondary,
            RowHeight: Math.Max(1, line));
    }

    /// <summary>命中测试：点在哪个可交互区域（没有则 <see cref="UiNewTaskHit.None"/>）。</summary>
    /// <param name="geometry">几何。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static UiNewTaskHit Hit(UiNewTaskGeometry geometry, int x, int y)
    {
        if (geometry.Primary.Contains(x, y))
        {
            return UiNewTaskHit.Primary;
        }

        if (geometry.Secondary.Contains(x, y))
        {
            return UiNewTaskHit.Secondary;
        }

        if (geometry.RowA.Contains(x, y))
        {
            return UiNewTaskHit.RowA;
        }

        if (geometry.RowB.Contains(x, y))
        {
            return UiNewTaskHit.RowB;
        }

        return UiNewTaskHit.None;
    }

    /// <summary>价值区内的「浏览…」按钮是否被点中（鼠标样式用）。</summary>
    /// <param name="geometry">几何。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static bool IsBrowseAt(UiNewTaskGeometry geometry, int x, int y) =>
        geometry.BrowseA.Contains(x, y) || geometry.BrowseB.Contains(x, y);

    private static UiRect ClampRow(int left, int right, int top, int height, UiRect area)
    {
        var clampedTop = Math.Clamp(top, area.Top, area.Bottom);
        var clampedBottom = Math.Clamp(clampedTop + Math.Max(0, height), clampedTop, area.Bottom);

        return new UiRect(left, clampedTop, Math.Max(left, right), clampedBottom);
    }
}
