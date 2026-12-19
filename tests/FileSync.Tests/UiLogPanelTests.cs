using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 日志页左侧面板（标签页 + 日志文件列表）与列表区行命中的纯几何门禁。
///
/// 绘制与命中必须共用同一份几何：标签页画在哪儿就在哪儿点，
/// 文件列表画在哪儿就点中哪一项，列表区（已扣顶部 26px 标题条）点第 N 行就是第 N 行。
/// </summary>
public sealed class UiLogPanelTests
{
    private static UiLogPanelLayout Panel(int width = 1100, int height = 720, int dpi = 96)
    {
        var layout = UiLayout.Compute(width, height, dpi);
        var area = new UiRect(
            layout.SummaryLeft,
            layout.SummaryTop,
            layout.SummaryLeft + layout.SummaryWidth,
            layout.SummaryTop + layout.SummaryHeight);

        return UiLogPanel.Compute(area, layout.RowHeight, dpi);
    }

    // ---------------------------------------------------------------- 标签页几何

    [Fact]
    public void 两个标签页并排_日志在左_完成项在右_不重叠()
    {
        var panel = Panel();

        Assert.True(panel.LogsTab.Width > 0);
        Assert.True(panel.CompletedTab.Width > 0);
        Assert.True(panel.LogsTab.Right <= panel.CompletedTab.Left);
        Assert.Equal(panel.LogsTab.Top, panel.CompletedTab.Top);
        Assert.Equal(panel.LogsTab.Bottom, panel.CompletedTab.Bottom);
        Assert.True(panel.Content.Top >= panel.LogsTab.Bottom);
        Assert.True(panel.Content.Bottom <= panel.Area.Bottom);
    }

    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(1100, 720, 144)]
    [InlineData(480, 320, 96)]
    [InlineData(1920, 1080, 192)]
    public void 标签页与内容区都在面板内(int width, int height, int dpi)
    {
        var panel = Panel(width, height, dpi);

        foreach (var rect in new[] { panel.LogsTab, panel.CompletedTab, panel.Content })
        {
            Assert.True(rect.Left >= panel.Area.Left);
            Assert.True(rect.Right <= panel.Area.Right);
            Assert.True(rect.Top >= panel.Area.Top);
            Assert.True(rect.Bottom <= panel.Area.Bottom);
        }

        Assert.True(panel.VisibleRows >= 0);
    }

    [Fact]
    public void 命中标签页_点在中心返回对应模式_点内容区或外面返回空()
    {
        var panel = Panel();

        Assert.Equal(UiLogMode.Logs, UiLogPanel.HitTab(panel, CenterX(panel.LogsTab), CenterY(panel.LogsTab)));
        Assert.Equal(
            UiLogMode.Completed,
            UiLogPanel.HitTab(panel, CenterX(panel.CompletedTab), CenterY(panel.CompletedTab)));

        Assert.Null(UiLogPanel.HitTab(panel, CenterX(panel.Content), CenterY(panel.Content)));
        Assert.Null(UiLogPanel.HitTab(panel, panel.Area.Left - 1, panel.LogsTab.Top));
    }

    // ---------------------------------------------------------------- 文件行命中

    [Fact]
    public void 点文件列表_命中对应下标_含滚动偏移()
    {
        var panel = Panel();
        var x = panel.Content.Left + 4;

        Assert.Equal(0, UiLogPanel.FileRowAt(panel, 0, 10, x, panel.Content.Top + 2));
        Assert.Equal(1, UiLogPanel.FileRowAt(panel, 0, 10, x, panel.Content.Top + panel.RowHeight + 1));

        // 页内滚动 3 项后，第一可见行就是下标 3。
        Assert.Equal(3, UiLogPanel.FileRowAt(panel, 3, 10, x, panel.Content.Top + 1));
    }

    [Fact]
    public void 点标签页_点内容区以下空白_越界或空列表_都不选中文件()
    {
        var panel = Panel();
        var x = panel.Content.Left + 4;

        // 标签页不是文件行
        Assert.Equal(-1, UiLogPanel.FileRowAt(panel, 0, 10, x, CenterY(panel.LogsTab)));

        // 内容区共 VisibleRows 行：刚好越过它的第 VisibleRows 行不算
        Assert.Equal(
            -1,
            UiLogPanel.FileRowAt(panel, 0, 10, x, panel.Content.Top + (panel.VisibleRows * panel.RowHeight)));

        // 列表只有 2 项时点第 3 行不算
        Assert.Equal(-1, UiLogPanel.FileRowAt(panel, 0, 2, x, panel.Content.Top + (2 * panel.RowHeight)));

        // 空列表
        Assert.Equal(-1, UiLogPanel.FileRowAt(panel, 0, 0, x, panel.Content.Top + 1));

        // 内容区左边（面板内边距区）
        Assert.Equal(-1, UiLogPanel.FileRowAt(panel, 0, 10, panel.Area.Left + 1, panel.Content.Top + 1));
    }

    [Theory]
    [InlineData(1, 1, 96)]
    [InlineData(320, 240, 96)]
    [InlineData(480, 320, 120)]
    [InlineData(1920, 1080, 192)]
    public void 极端尺寸下不抛异常(int width, int height, int dpi)
    {
        var exception = Record.Exception(() =>
        {
            var panel = Panel(width, height, dpi);

            _ = UiLogPanel.HitTab(panel, panel.Area.Left, panel.Area.Top);
            _ = UiLogPanel.FileRowAt(panel, 0, 5, panel.Content.Left, panel.Content.Top);
        });

        Assert.Null(exception);
    }

    // ---------------------------------------------------------------- 列表行命中

    [Fact]
    public void 列表行命中从列表区顶部算起_表头不算数据行()
    {
        var area = new UiRect(260, 26, 840, 600);
        const int rowHeight = 22;

        // 没有表头：列表区第一行就是第 0 条。
        Assert.Equal(0, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, 300, area.Top));
        Assert.Equal(0, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, 300, area.Top + rowHeight - 1));
        Assert.Equal(1, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, 300, area.Top + rowHeight));

        // 有表头：表头那一行不是数据行，点它返回 -1，OnHeader 为真。
        Assert.True(UiRowHits.OnHeader(area, rowHeight, 1, 300, area.Top));
        Assert.False(UiRowHits.OnHeader(area, rowHeight, 1, 300, area.Top + rowHeight));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 1, 0, 10, 300, area.Top + 4));
        Assert.Equal(0, UiRowHits.RowAt(area, rowHeight, 1, 0, 10, 300, area.Top + rowHeight));
    }

    [Fact]
    public void 列表行命中_滚动偏移_越界_空白区()
    {
        var area = new UiRect(260, 26, 840, 600);
        const int rowHeight = 22;

        Assert.Equal(5, UiRowHits.RowAt(area, rowHeight, 0, 5, 20, 300, area.Top + 3));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 0, 0, 3, 300, area.Top + (3 * rowHeight)));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 0, 0, 0, 300, area.Top + 3));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, area.Left - 1, area.Top + 3));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, area.Right, area.Top + 3));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, 300, area.Top - 1));
        Assert.Equal(-1, UiRowHits.RowAt(area, rowHeight, 0, 0, 10, 300, area.Bottom));

        // 没有表头就永远不在表头上
        Assert.False(UiRowHits.OnHeader(area, rowHeight, 0, 300, area.Top));
    }

    [Fact]
    public void 列表行命中不会把顶部工具条当数据行()
    {
        // 顶部工具条之后才是明细区：绘制与命中现在都从 DetailTop 开始（不再另加 26px 标题条）。
        var layout = UiLayout.Compute(1400, 720, 96);
        var area = new UiRect(
            layout.DetailLeft,
            layout.DetailTop,
            layout.DetailLeft + layout.DetailWidth,
            layout.DetailTop + layout.DetailHeight);

        // 工具条区域（y < DetailTop）不属于列表区。
        Assert.Equal(-1, UiRowHits.RowAt(area, layout.RowHeight, 0, 0, 20, layout.DetailLeft + 10, layout.DetailTop - 1));

        // 点绘制出来的第 1 行就是第 0 条字段（不是第 1 条）。
        Assert.Equal(0, UiRowHits.RowAt(area, layout.RowHeight, 0, 0, 20, layout.DetailLeft + 10, area.Top + 2));
        Assert.Equal(1, UiRowHits.RowAt(area, layout.RowHeight, 0, 0, 20, layout.DetailLeft + 10, area.Top + layout.RowHeight + 2));
    }

    [Fact]
    public void 点非当前标签就切到它_点当前标签不变()
    {
        var logs = new UiLogView();
        logs.Open("task-1", "演示任务");

        Assert.Equal(UiLogMode.Logs, logs.Mode);

        var panel = Panel();
        var completedHit = UiLogPanel.HitTab(panel, CenterX(panel.CompletedTab), CenterY(panel.CompletedTab));

        Assert.Equal(UiLogMode.Completed, completedHit);

        // 窗口的处理：非当前标签 → Dispatch(ToggleCompleted)；当前标签 → 不动作。
        if (completedHit != logs.Mode)
        {
            logs.ToggleMode();
        }

        Assert.Equal(UiLogMode.Completed, logs.Mode);

        // 再点「完成项」（已经是当前标签）：不切。
        var again = UiLogPanel.HitTab(panel, CenterX(panel.CompletedTab), CenterY(panel.CompletedTab));

        if (again != logs.Mode)
        {
            logs.ToggleMode();
        }

        Assert.Equal(UiLogMode.Completed, logs.Mode);

        // 点「日志文件」切回去。
        var logsHit = UiLogPanel.HitTab(panel, CenterX(panel.LogsTab), CenterY(panel.LogsTab));

        Assert.Equal(UiLogMode.Logs, logsHit);

        if (logsHit != logs.Mode)
        {
            logs.ToggleMode();
        }

        Assert.Equal(UiLogMode.Logs, logs.Mode);
    }

    private static int CenterX(UiRect rect) => rect.Left + (rect.Width / 2);

    private static int CenterY(UiRect rect) => rect.Top + (rect.Height / 2);
}
