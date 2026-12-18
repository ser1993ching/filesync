using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// <see cref="UiTheme"/> 的门禁：配色必须是**写对了通道序**的，
/// 且 UI 强调色必须与**应用图标**同色。
///
/// ### 为什么要有这个测试
///
/// 之前配色写成了 <c>private const uint ColorAccent = 0xD77800;</c>，
/// 而 GDI 的 <c>COLORREF</c> 是 <c>0x00BBGGRR</c>（BGR）——
/// 于是这个「橙色」实际渲染成 <c>#0078D7</c>（蓝）。
/// <list type="bullet">
/// <item>这种错误<b>编译期发现不了</b>，只能靠真机截图采样像素才看得出来；</item>
/// <item>后果是 UI 强调色与应用图标（橙）不搭，整个产品没有统一品牌色。</item>
/// </list>
///
/// 所以这里用「<b>解码回 RGB 再断言</b>」的方式把它钉死：
/// 以后任何人改颜色常量，只要通道序写反，这条立刻红。
/// </summary>
public sealed class UiThemeTests
{
    /// <summary>
    /// 把 <c>COLORREF</c> 解回 RGB 三分量（GDI 是 BGR 序）。
    /// </summary>
    /// <param name="colorRef">GDI <c>COLORREF</c>。</param>
    /// <returns>RGB 三分量。</returns>
    private static (int R, int G, int B) Decode(uint colorRef) => (
        (int)(colorRef & 0xFF),
        (int)((colorRef >> 8) & 0xFF),
        (int)((colorRef >> 16) & 0xFF));

    /// <summary>
    /// 断言某个颜色常量的**实际渲染 RGB**就是期望值。
    /// </summary>
    /// <param name="actual">颜色常量。</param>
    /// <param name="expected">期望的 RGB。</param>
    /// <param name="name">常量名（报错信息用）。</param>
    [Theory]
    [InlineData(0xFF, 0xFF, 0xFF)]
    [InlineData(0xF7, 0xF7, 0xF7)]
    [InlineData(0xEF, 0xF1, 0xF4)]
    [InlineData(0xE3, 0xE5, 0xE8)]
    [InlineData(0x1A, 0x1A, 0x1A)]
    [InlineData(0x5B, 0x64, 0x72)]
    [InlineData(0x8A, 0x94, 0xA3)]
    [InlineData(0xD7, 0x78, 0x00)]
    [InlineData(0xFF, 0xF2, 0xE0)]
    [InlineData(0xDC, 0xE9, 0xF7)]
    [InlineData(0x1E, 0x7A, 0x3C)]
    [InlineData(0xB2, 0x6A, 0x00)]
    [InlineData(0xC0, 0x39, 0x2B)]
    [InlineData(0x1A, 0x73, 0xE8)]
    public void Rgb构造的颜色解码回来与原值一致(int r, int g, int b)
    {
        var colorRef = UiTheme.Rgb(r, g, b);

        Assert.Equal((r, g, b), Decode(colorRef));
    }

    /// <summary>
    /// 强调色必须渲染成<b>橙色</b> <c>#D77800</c>。
    ///
    /// ★ 这条专门钉住当年那个通道序 bug：<c>0xD77800</c> 当 RGB 读是橙，
    /// 当 COLORREF 读是蓝。断言「解码回来的 R 是 0xD7」就把它钉死了。
    /// </summary>
    [Fact]
    public void 强调色渲染出来是橙色而不是蓝色()
    {
        var (r, g, b) = Decode(UiTheme.Accent);

        Assert.Equal(0xD7, r);
        Assert.Equal(0x78, g);
        Assert.Equal(0x00, b);
    }

    /// <summary>
    /// 警告色必须与强调色<b>可区分</b>。
    ///
    /// 强调色是品牌橙 <c>#D77800</c>，警告色是深琥珀 <c>#8A6D00</c>。
    /// 两个都是暖色，肉眼要能一眼分出来。
    /// </summary>
    [Fact]
    public void 警告色与强调色可区分()
    {
        var accent = Decode(UiTheme.Accent);
        var warning = Decode(UiTheme.Warning);

        // 红绿蓝三通道不能全等（否则就是同一个颜色）。
        Assert.False(
            accent == warning,
            $"警告色 {warning} 与强调色 {accent} 完全一样，分不出来。");

        // 两者都是暖色（蓝通道为 0），靠亮度与红绿比例区分。
        Assert.Equal(0, accent.B);
        Assert.Equal(0, warning.B);

        // 警告色必须明显更暗（亮度差 ≥ 1.25:1），这样一眼能分出深浅。
        var ratio = ContrastRatio(accent, warning);
        Assert.True(
            ratio >= 1.25,
            $"警告色 {warning} 与强调色 {accent} 的对比度只有 {ratio:F2}:1，太接近了，分不出来。");
    }

    /// <summary>
    /// 强调色<b>当文字用</b>时的对比度不足，必须用专门的 <c>AccentText</c>。
    ///
    /// ★ 这是个真实踩过的坑：品牌橙 <c>#D77800</c> 是拿来看的（选中条、焦点环、
    /// 按钮底），当文字色只有 3.19:1，达不到 WCAG AA（4.5:1）。
    /// 所以另有一个深橙 <c>#A85F00</c> 给文字用。
    /// </summary>
    [Fact]
    public void 品牌橙当文字不够清楚_所以另有一个文字版()
    {
        var accent = ContrastRatio(Decode(UiTheme.Accent), Decode(UiTheme.Background));
        var accentText = ContrastRatio(Decode(UiTheme.AccentText), Decode(UiTheme.Background));

        // 品牌橙当填充用没问题（3:1 的大面积图形标准）。
        Assert.True(
            accent >= 3.0,
            $"品牌橙对白底只有 {accent:F2}:1，连 3:1 的大面积图形标准都不到。");

        // 但当文字不够（AA 正文要 4.5:1）—— 这就是为什么需要 AccentText。
        Assert.True(
            accent < 4.5,
            $"品牌橙对白底有 {accent:F2}:1，已经达到正文标准了，AccentText 就没必要了（请重新评估）。");

        // 文字版必须达标。
        Assert.True(
            accentText >= 4.5,
            $"AccentText 对白底只有 {accentText:F2}:1，低于 WCAG AA 正文标准 4.5:1。");
    }

    /// <summary>
    /// <b>UI 强调色与应用图标的箭头颜色必须一致。</b>
    ///
    /// 图标的箭头色写死在 <c>assets/filesync.svg</c> 里（<c>#D77800</c>）；
    /// UI 的强调色写在这里。两边一旦漂移，界面和图标就明显不搭
    /// —— 而且这种漂移<b>编译期和测试期都发现不了</b>（两处各自都没写错）。
    /// </summary>
    [Fact]
    public void 强调色与应用图标的箭头色一致()
    {
        var svgPath = Path.Combine(AppContext.BaseDirectory, "assets", "filesync.svg");

        Assert.True(File.Exists(svgPath), $"未找到图标源文件：{svgPath}");

        var svg = File.ReadAllText(svgPath);

        Assert.Contains("#D77800", svg, StringComparison.OrdinalIgnoreCase);

        // UI 侧也必须是同一个色值。
        var (r, g, b) = Decode(UiTheme.Accent);

        Assert.Equal("#D77800", $"#{r:X2}{g:X2}{b:X2}");
    }

    /// <summary>
    /// 文字对背景的对比度要达 WCAG AA（正文 ≥ 4.5:1）。
    ///
    /// 之前配色通道序错了，连带把「次要文字」的对比度也拉低了；
    /// 这条把「改配色不会把界面改成看不清」钉住。
    ///
    /// ★ <b>列头也是要读的字</b>，所以用「更弱文字」也按 4.5:1 要求，
    /// 不给它放水。
    /// </summary>
    [Theory]
    [InlineData("正文")]
    [InlineData("次要文字")]
    [InlineData("更弱文字")]
    [InlineData("强调文字")]
    [InlineData("警告文字")]
    [InlineData("危险文字")]
    [InlineData("成功文字")]
    public void 文字对背景的对比度达WCAGAA(string which)
    {
        var (fg, bg) = which switch
        {
            "正文" => (UiTheme.Text, UiTheme.Background),
            "次要文字" => (UiTheme.Muted, UiTheme.Background),
            "更弱文字" => (UiTheme.Faint, UiTheme.Background),
            "强调文字" => (UiTheme.AccentText, UiTheme.Background),
            "警告文字" => (UiTheme.Warning, UiTheme.Background),
            "危险文字" => (UiTheme.Danger, UiTheme.Background),
            _ => (UiTheme.Success, UiTheme.Background),
        };

        var ratio = ContrastRatio(Decode(fg), Decode(bg));

        Assert.True(
            ratio >= 4.5,
            $"{which}对背景的对比度只有 {ratio:F2}:1，低于 WCAG AA 正文标准 4.5:1。");
    }

    /// <summary>
    /// 语义色在<b>面板底</b>（<c>#F7F7F7</c>）上也要达 AA。
    ///
    /// 面板底比白底略暗，对比度会低一点点 —— 颜色如果在白底刚好达标、
    /// 在面板底就不达标，这种「刚好卡线」最危险，所以两个底都要钉。
    /// </summary>
    [Theory]
    [InlineData("正文")]
    [InlineData("次要文字")]
    [InlineData("更弱文字")]
    [InlineData("强调文字")]
    [InlineData("警告文字")]
    [InlineData("危险文字")]
    public void 文字对面板底的对比度也达WCAGAA(string which)
    {
        var (fg, bg) = which switch
        {
            "正文" => (UiTheme.Text, UiTheme.Panel),
            "次要文字" => (UiTheme.Muted, UiTheme.Panel),
            "更弱文字" => (UiTheme.Faint, UiTheme.Panel),
            "强调文字" => (UiTheme.AccentText, UiTheme.Panel),
            "警告文字" => (UiTheme.Warning, UiTheme.Panel),
            _ => (UiTheme.Danger, UiTheme.Panel),
        };

        var ratio = ContrastRatio(Decode(fg), Decode(bg));

        Assert.True(
            ratio >= 4.5,
            $"{which}对面板底的对比度只有 {ratio:F2}:1，低于 WCAG AA 正文标准 4.5:1。");
    }

    /// <summary>计算两个 RGB 颜色的 WCAG 对比度。</summary>
    /// <param name="a">前景色。</param>
    /// <param name="b">背景色。</param>
    /// <returns>对比度（1.0–21.0）。</returns>
    private static double ContrastRatio((int R, int G, int B) a, (int R, int G, int B) b)
    {
        static double Channel(double c)
        {
            c /= 255.0;

            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        static double Luminance((int R, int G, int B) c) =>
            (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));

        var la = Luminance(a);
        var lb = Luminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);

        return (hi + 0.05) / (lo + 0.05);
    }
}
