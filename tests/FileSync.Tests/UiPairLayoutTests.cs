using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 主界面双列布局的几何（WORKLOG §85）。
///
/// ### 这一组为什么必须存在
///
/// WORKLOG §81 记过一次真机事故：`UiTaskColumns.Compute` 收的是**百分比**（100 = 96 DPI），
/// 而调用方传了 `_dpi`（96）→ 96 &lt; 100 → 抛异常 → 逃出 `WM_PAINT` → `EndPaint` 没跑 →
/// **真机上整个窗口纯黑**，而 1400 个单测全绿。
///
/// 所以这里的重点不是「正常尺寸算得对」，而是：
/// <list type="number">
/// <item>任何 DPI 都不能抛；</item>
/// <item>任何尺寸都不能算出负数或零宽矩形（否则 FillRect 画到客户区外）；</item>
/// <item>两列必须等宽（否则「左右对齐」就是假的）。</item>
/// </list>
/// </summary>
public class UiPairLayoutTests
{
    /// <summary>常见 DPI 缩放都能算出布局（96 / 120 / 144 / 168 / 192 = 100%…200%）。</summary>
    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(168)]
    [InlineData(192)]
    [InlineData(240)]
    public void 常见DPI都能算出布局(int dpi)
    {
        var layout = UIFilePairLayout.Compute(1200, 800, dpi);

        Assert.True(layout.RowHeight > 0);
        Assert.True(layout.ColumnAWidth > 0);
        Assert.True(layout.ColumnBWidth > 0);
        Assert.True(layout.VisibleRows >= 1);
    }

    /// <summary>
    /// ★ 极端 DPI 也不能抛。上次全黑窗口就是「算布局抛异常」导致的，
    /// 而异常在 WM_PAINT 里一抛，EndPaint 不执行，窗口就永远黑着。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(96)]
    [InlineData(100000)]
    public void 极端DPI不抛异常(int dpi)
    {
        var exception = Record.Exception(() => UIFilePairLayout.Compute(1000, 700, dpi));

        Assert.Null(exception);
    }

    /// <summary>极小窗口不能算出负宽/负高（FillRect 会画到客户区外）。</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    [InlineData(-100, -100)]
    [InlineData(50, 40)]
    [InlineData(200, 100)]
    public void 极小窗口不出现负几何(int width, int height)
    {
        var layout = UIFilePairLayout.Compute(width, height);

        Assert.True(layout.ColumnAWidth >= 1);
        Assert.True(layout.ColumnBWidth >= 1);
        Assert.True(layout.TransferWidth >= 1);
        Assert.True(layout.RowHeight >= 1);
        Assert.True(layout.RowsHeight >= 1);
        Assert.True(layout.VisibleRows >= 1);
        Assert.True(layout.DrawerWidth >= 1);
        Assert.True(layout.ActionBarHeight >= 0);
        Assert.True(layout.ToolbarHeight >= 1);
        Assert.True(layout.HeaderHeight >= 1);
    }

    /// <summary>两列必须等宽 —— 否则「同一文件左右对齐」是假的。</summary>
    [Theory]
    [InlineData(1200, 800)]
    [InlineData(1000, 600)]
    [InlineData(801, 500)]
    [InlineData(640, 480)]
    public void 两列等宽(int width, int height)
    {
        var layout = UIFilePairLayout.Compute(width, height);

        // 奇数像素时允许 B 列多 1 像素（整除余数），但绝不能反过来差很多。
        var diff = Math.Abs(layout.ColumnAWidth - layout.ColumnBWidth);

        Assert.True(diff <= 1, $"两列宽度差 {diff} 像素（A={layout.ColumnAWidth} B={layout.ColumnBWidth}）");
    }

    /// <summary>三块横向拼接必须严丝合缝：A 右边界 = 传输带左边界，传输带右边界 = B 左边界。</summary>
    [Theory]
    [InlineData(1200, 800)]
    [InlineData(800, 600)]
    [InlineData(400, 300)]
    public void 横向不重叠也不留缝(int width, int height)
    {
        var layout = UIFilePairLayout.Compute(width, height);

        Assert.Equal(layout.TransferLeft, layout.ColumnALeft + layout.ColumnAWidth);
        Assert.Equal(layout.ColumnBLeft, layout.TransferLeft + layout.TransferWidth);

        // 右边界不超出客户区。
        Assert.True(layout.ColumnBLeft + layout.ColumnBWidth <= Math.Max(1, width));
    }

    /// <summary>纵向：工具条 → 表头 → 行区，首尾相接且行区不越过底栏。</summary>
    [Theory]
    [InlineData(1200, 800)]
    [InlineData(640, 200)]
    public void 纵向不重叠也不留缝(int width, int height)
    {
        var layout = UIFilePairLayout.Compute(width, height);

        Assert.Equal(layout.ToolbarTop + layout.ToolbarHeight, layout.HeaderTop);
        Assert.Equal(layout.HeaderTop + layout.HeaderHeight, layout.RowsTop);

        // 行区底边不得压到底栏顶边。
        Assert.True(layout.RowsTop + layout.RowsHeight <= layout.ActionBarTop + 1);
    }

    /// <summary>底栏必须贴底（最后一行像素属于底栏），否则窗口底部会留一条没画的白边。</summary>
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1000, 701)]
    public void 底栏贴底(int width, int height)
    {
        var layout = UIFilePairLayout.Compute(width, height);

        Assert.Equal(height - layout.ActionBarHeight, layout.ActionBarTop);
    }

    /// <summary>行顶边必须是等差递增（虚拟滚动的「行高固定」前提）。</summary>
    [Fact]
    public void 行顶边等差递增()
    {
        var layout = UIFilePairLayout.Compute(1200, 800, 96);

        Assert.Equal(layout.RowsTop, layout.RowTop(0));
        Assert.Equal(layout.RowsTop + layout.RowHeight, layout.RowTop(1));
        Assert.Equal(layout.RowsTop + (layout.RowHeight * 5), layout.RowTop(5));
    }

    /// <summary>负数行号不抛出、不返回负数顶边（防御性：调用方算错下标时别画到窗口外）。</summary>
    [Fact]
    public void 负数行号安全()
    {
        var layout = UIFilePairLayout.Compute(1200, 800);

        Assert.Equal(layout.RowsTop, layout.RowTop(-5));
        Assert.False(layout.IsRowVisible(-1));
    }

    /// <summary>可见行数乘行高不能超过行区高度（否则最后一行会被画到底栏上）。</summary>
    [Theory]
    [InlineData(1200, 800)]
    [InlineData(900, 400)]
    [InlineData(1200, 800, 144)]
    public void 可见行数不超出行区(int width, int height, int dpi = 96)
    {
        var layout = UIFilePairLayout.Compute(width, height, dpi);

        Assert.True(layout.VisibleRows * layout.RowHeight <= layout.RowsHeight);
    }

    /// <summary>抽屉默认收起，但它是个覆盖层 —— 宽度不能吃掉整个客户区。</summary>
    [Theory]
    [InlineData(1200)]
    [InlineData(800)]
    [InlineData(400)]
    [InlineData(200)]
    public void 抽屉宽度不超过客户区五分之四(int width)
    {
        var layout = UIFilePairLayout.Compute(width, 600);

        Assert.True(layout.DrawerWidth <= Math.Max(1, width * 4 / 5));
        Assert.True(layout.DrawerWidth >= 1);
    }

    /// <summary>抽屉左边界必须在客户区内（不能是负数，否则从窗口外开始画）。</summary>
    [Fact]
    public void 抽屉左边界在客户区内()
    {
        var layout = UIFilePairLayout.Compute(1200, 800);

        var left = layout.DrawerLeft(1200);

        Assert.True(left >= 0);
        Assert.Equal(1200, left + layout.DrawerWidth);
    }

    /// <summary>窄窗口要进紧凑模式（抽屉更窄、传输带更细）。</summary>
    [Fact]
    public void 窄窗口进紧凑模式()
    {
        var narrow = UIFilePairLayout.Compute(UIFilePairLayout.CompactThresholdPx - 1, 600);
        var wide = UIFilePairLayout.Compute(UIFilePairLayout.CompactThresholdPx, 600);

        Assert.True(narrow.IsCompact);
        Assert.False(wide.IsCompact);

        // 紧凑时传输带更细，但仍要放得下三个 ASCII 箭头字符。
        Assert.True(narrow.TransferWidth >= 1);
    }

    /// <summary>高 DPI 下行高必须真的变大（否则 150% 缩放下字会叠在一起）。</summary>
    [Fact]
    public void 高DPI下行高变大()
    {
        var normal = UIFilePairLayout.Compute(1200, 800, 96);
        var hidpi = UIFilePairLayout.Compute(1200, 800, 144);

        Assert.True(hidpi.RowHeight > normal.RowHeight);
        Assert.True(hidpi.ToolbarHeight > normal.ToolbarHeight);
    }

    /// <summary>DPI 语义必须是**绝对值**（96 = 100%），不是百分比常数。</summary>
    [Fact]
    public void DPI语义是绝对值不是百分比()
    {
        // 传入 100（百分比口径）时应当视同 96，而不是当成 100 DPI 放大后再算一次。
        // 这条钉住的是 §81 那次全黑窗口的根因：两种口径混用。
        var asPercent = UIFilePairLayout.Compute(1200, 800, 100);
        var asDpi = UIFilePairLayout.Compute(1200, 800, 96);

        Assert.Equal(asDpi.RowHeight, asPercent.RowHeight);
    }
}
