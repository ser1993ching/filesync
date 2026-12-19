using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 文件双列（主界面）的鼠标命中几何：工具条控件与双列行的纯函数门禁。
///
/// 这些函数是「点到了什么」的唯一答案 —— 绘制与命中共用同一份几何，
/// 所以「看到的位置点不到」这类问题能在这里穷举掉，不用靠手点。
/// </summary>
public sealed class UiMouseTests
{
    private static (UiLayout Ui, UIFilePairLayout Pair) Geometry(int width, int height, int dpi = 96) =>
        (UiLayout.Compute(width, height, dpi), UIFilePairLayout.Compute(width, height, dpi));

    // ---------------------------------------------------------------- 键位 / 按钮

    [Fact]
    public void 筛选键进入筛选动作()
    {
        Assert.Equal(UiAction.EditFilter, UiKeyMap.Translate(UiKeyMap.VkF));
    }

    [Fact]
    public void 文件双列命令条含重新分析与返回_不重复工具条控件()
    {
        var commands = UiCommandBar.For(UiScreen.FilePair, new UiCommandState());

        Assert.Contains(commands, c => c.Action == UiAction.Refresh && c.Label == "重新分析");
        Assert.Contains(commands, c => c.Action == UiAction.Escape && c.Label == "返回");
        Assert.Contains(commands, c => c.Action == UiAction.Help && c.Label == "帮助");

        // 筛选 / 类别 / 详细配置由顶部工具条控件承担，命令条不重复摆。
        Assert.DoesNotContain(commands, c => c.Action is UiAction.EditFilter or UiAction.FocusNext or UiAction.CategoryNext or UiAction.CategoryPrevious);
    }

    // ---------------------------------------------------------------- 工具条控件

    [Fact]
    public void 工具条三个控件都在_顺序从右往左_详细_筛选_类别()
    {
        var (_, pair) = Geometry(1100, 720);
        var chips = UiPairToolbar.Place(pair, 1100, 96, category: null, filterText: null, drawerOpen: false);

        Assert.Equal(3, chips.Count);
        Assert.Equal(UiPairChip.Drawer, chips[0].Chip);
        Assert.Equal(UiPairChip.Filter, chips[1].Chip);
        Assert.Equal(UiPairChip.Category, chips[2].Chip);

        Assert.Equal("详细：收起", chips[0].Label);
        Assert.Equal("筛选", chips[1].Label);
        Assert.Equal("类别：全部", chips[2].Label);

        // 详细在最右、类别在最左。
        Assert.True(chips[0].Rect.Left > chips[1].Rect.Left);
        Assert.True(chips[1].Rect.Left > chips[2].Rect.Left);
    }

    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(1100, 720, 144)]
    [InlineData(480, 320, 96)]
    [InlineData(700, 500, 120)]
    [InlineData(1920, 1080, 192)]
    public void 工具条控件都在工具条内_不越界_不重叠(int width, int height, int dpi)
    {
        var (_, pair) = Geometry(width, height, dpi);
        var chips = UiPairToolbar.Place(pair, width, dpi, "一致", "abc", drawerOpen: true);

        Assert.NotEmpty(chips);

        for (var i = 0; i < chips.Count; i++)
        {
            var rect = chips[i].Rect;

            Assert.True(rect.Width > 0, chips[i].Label);
            Assert.True(rect.Height > 0, chips[i].Label);
            Assert.True(rect.Left >= 0, chips[i].Label);
            Assert.True(rect.Right <= width, chips[i].Label);
            Assert.True(rect.Top >= pair.ToolbarTop, chips[i].Label);
            Assert.True(rect.Bottom <= pair.ToolbarTop + pair.ToolbarHeight, chips[i].Label);

            for (var j = i + 1; j < chips.Count; j++)
            {
                Assert.False(Overlaps(rect, chips[j].Rect), $"{chips[i].Label} 与 {chips[j].Label} 重叠");
            }
        }
    }

    [Fact]
    public void 控件标签随状态变化()
    {
        var (_, pair) = Geometry(1100, 720);
        var chips = UiPairToolbar.Place(pair, 1100, 96, "仅 A 有", "docs", drawerOpen: true);

        Assert.Equal("详细：展开", chips.Single(c => c.Chip == UiPairChip.Drawer).Label);
        Assert.Equal("筛选：docs", chips.Single(c => c.Chip == UiPairChip.Filter).Label);
        Assert.Equal("类别：仅 A 有", chips.Single(c => c.Chip == UiPairChip.Category).Label);
    }

    [Fact]
    public void 窄窗口下放不下的控件不画_但绝不画成负宽()
    {
        var (_, pair) = Geometry(200, 300);
        var chips = UiPairToolbar.Place(pair, 200, 96, category: null, filterText: null, drawerOpen: false);

        Assert.InRange(chips.Count, 1, 2);

        foreach (var chip in chips)
        {
            Assert.True(chip.Rect.Width > 0);
            Assert.True(chip.Rect.Height > 0);
            Assert.True(chip.Rect.Left >= 0);
            Assert.True(chip.Rect.Right <= 200);
        }

        // 最右边的「详细」必须还在（优先级最高）。
        Assert.Equal(UiPairChip.Drawer, chips[0].Chip);
    }

    [Fact]
    public void 命中测试_点中控件中心返回它_点别处返回空()
    {
        var (_, pair) = Geometry(1100, 720);
        var chips = UiPairToolbar.Place(pair, 1100, 96, category: null, filterText: null, drawerOpen: false);

        foreach (var chip in chips)
        {
            var centerX = chip.Rect.Left + (chip.Rect.Width / 2);
            var centerY = chip.Rect.Top + (chip.Rect.Height / 2);

            Assert.Equal(chip.Chip, UiPairToolbar.Hit(chips, centerX, centerY));
        }

        Assert.Null(UiPairToolbar.Hit(chips, 2, 2));
    }

    [Fact]
    public void 左侧标题区右边界在最左控件的左边()
    {
        var (_, pair) = Geometry(1100, 720);
        var chips = UiPairToolbar.Place(pair, 1100, 96, category: null, filterText: null, drawerOpen: false);

        var right = UiPairToolbar.ContentRight(chips, 1100, 96);
        var leftmost = chips.Min(c => c.Rect.Left);

        Assert.True(right > 0);
        Assert.True(right <= leftmost);

        // 没有控件时退回右边距。
        Assert.Equal(1100 - UiPairToolbar.InsetPx, UiPairToolbar.ContentRight([], 1100, 96));
    }

    [Fact]
    public void 极端尺寸与DPI下_工具条控件不抛异常()
    {
        foreach (var (w, h) in new[] { (1, 1), (10, 10), (200, 100), (320, 240) })
        {
            foreach (var dpi in new[] { 0, 96, 144, 100000 })
            {
                var (_, pair) = Geometry(w, h, dpi);

                var exception = Record.Exception(() =>
                    UiPairToolbar.Place(pair, w, dpi, null, null, false));

                Assert.Null(exception);
            }
        }
    }

    // ---------------------------------------------------------------- 双列行命中

    [Fact]
    public void 点行_命中可见行下标_含滚动偏移()
    {
        var (ui, pair) = Geometry(1100, 720);
        var x = pair.ColumnALeft + 20;
        var rowHeight = pair.RowHeight;

        Assert.Equal(
            0,
            UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, scrollTop: 0, visibleCount: 20, x, pair.RowsTop + 3));

        Assert.Equal(
            1,
            UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, scrollTop: 0, visibleCount: 20, x, pair.RowsTop + rowHeight + 1));

        // 滚动 5 行后，第一行可见的是页内第 5 条。
        Assert.Equal(
            5,
            UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, scrollTop: 5, visibleCount: 20, x, pair.RowsTop + 2));
    }

    [Fact]
    public void 点表头_说明板块_底栏_末行以下_都不选中行()
    {
        var (ui, pair) = Geometry(1100, 720);
        var x = pair.ColumnALeft + 20;

        // 表头
        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 20, x, pair.RowsTop - 1));

        // 说明板块（x 越过双列表格右边界）
        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 20, pair.BodyRight, pair.RowsTop + 3));

        // 底栏
        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 20, x, ui.ActionBarTop));

        // 末行以下的空白（可见 3 行，却点在源行 4）
        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 3, x, pair.RowsTop + (4 * pair.RowHeight)));

        // 一行都没有
        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 0, x, pair.RowsTop + 3));

        // 左侧越界
        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 20, -1, pair.RowsTop + 3));
    }

    [Fact]
    public void 行点击区域不会越过底栏()
    {
        // 文件双列自己的底栏高 28，但窗口真正的底栏（UiLayout）是 72 ——
        // 行命中必须用后者夹边，否则会选中被按钮盖住的那两行。
        var (ui, pair) = Geometry(1100, 720);
        var x = pair.ColumnALeft + 20;

        Assert.True(pair.RowsTop + pair.RowsHeight > ui.ActionBarTop);

        Assert.Equal(-1, UiPairHits.RowAt(pair, 1100, ui.ActionBarTop, 0, 100, x, ui.ActionBarTop + 1));
    }

    [Fact]
    public void 抽屉覆盖层判定()
    {
        var (ui, pair) = Geometry(1100, 720);
        var drawerLeft = pair.DrawerLeft(1100);

        Assert.True(drawerLeft < 1100);

        // 抽屉区域内
        Assert.True(UiPairHits.InDrawer(pair, 1100, ui.ActionBarTop, drawerLeft + 10, 200));

        // 抽屉左侧不在
        Assert.False(UiPairHits.InDrawer(pair, 1100, ui.ActionBarTop, drawerLeft - 1, 200));

        // 工具条那一行不属于抽屉（抽屉从工具条下沿开始）
        Assert.False(UiPairHits.InDrawer(pair, 1100, ui.ActionBarTop, drawerLeft + 10, pair.ToolbarTop + pair.ToolbarHeight - 1));

        // 底栏也不属于抽屉
        Assert.False(UiPairHits.InDrawer(pair, 1100, ui.ActionBarTop, drawerLeft + 10, ui.ActionBarTop));
    }

    [Theory]
    [InlineData(1, 1, 96)]
    [InlineData(320, 240, 96)]
    [InlineData(640, 480, 120)]
    [InlineData(1920, 1080, 192)]
    public void 各种尺寸下行命中与抽屉判定都不抛异常(int width, int height, int dpi)
    {
        var (ui, pair) = Geometry(width, height, dpi);

        var exception = Record.Exception(() =>
        {
            _ = UiPairHits.RowAt(pair, width, ui.ActionBarTop, 0, 10, width / 2, pair.RowsTop + 1);
            _ = UiPairHits.InDrawer(pair, width, ui.ActionBarTop, width / 2, height / 2);
        });

        Assert.Null(exception);
    }

    private static bool Overlaps(UiRect a, UiRect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
