namespace FileSync.Ui;

/// <summary>
/// UI 的**单一颜色定义源**。
///
/// ### 为什么要有这个类
///
/// 之前的配色写在 <c>Win32Window</c> 的常量里，写法是：
/// <code>
/// private const uint ColorAccent = 0xD77800;   // 注释写「强调橙」
/// </code>
///
/// ★ **这里有一个真 bug**：GDI 的 <c>COLORREF</c> 是
/// <c>0x00BBGGRR</c>（**BGR**，蓝在前），不是 <c>0xRRGGBB</c>。
/// 所以 <c>0xD77800</c> 实际渲染出来是 <c>#0078D7</c>（**蓝**），
/// <c>0xE8F0FE</c> 渲染成 <c>#FEF0E8</c>（浅粉），<c>0x2A2ACD</c> 渲染成
/// <c>#CD2A2A</c>（红）。
///
/// 后果不只是「颜色不对」：
/// <list type="bullet">
/// <item>UI 的强调色（蓝）和应用图标 <c>assets/filesync.svg</c> 的箭头（橙）
/// **不是同一个颜色**，整个产品没有统一的品牌色；</item>
/// <item>注释写「强调橙」而实际是蓝 —— 后来的人改代码时会按注释理解，
/// 越改越乱；</item>
/// <item>这种错误<b>编译期发现不了</b>，只能靠真机截图采样像素才看得出来。</item>
/// </list>
///
/// ### 这里的做法
///
/// 颜色一律用 <see cref="Rgb"/> 从 RGB 三个分量构造，**通道序只在一个地方写**。
/// 以后加颜色只能走 <see cref="Rgb"/>，不会再有人手写 0xRRGGBB。
///
/// <see cref="UiThemeTests"/> 会断言每个常量的**实际渲染 RGB**等于期望值，
/// 并且断言 <see cref="Accent"/> 与图标源文件里的强调色**字面一致** ——
/// 防止 UI 与图标再次漂移。
/// </summary>
public static class UiTheme
{
    /// <summary>
    /// 从 RGB 三个分量构造 GDI <c>COLORREF</c>。
    /// </summary>
    /// <remarks>
    /// ★ GDI 的 <c>COLORREF</c> 是 <c>0x00BBGGRR</c>（BGR），
    /// 所以红分量要放到<b>最低字节</b>，蓝分量放到最高字节。
    /// 这是本类存在的全部理由。
    /// </remarks>
    /// <param name="r">红（0–255）。</param>
    /// <param name="g">绿（0–255）。</param>
    /// <param name="b">蓝（0–255）。</param>
    /// <returns>可直接传给 GDI 的 <c>COLORREF</c>。</returns>
    public static uint Rgb(int r, int g, int b)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(r, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(g, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(b, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(r, 255);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(g, 255);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(b, 255);

        return (uint)(r | (g << 8) | (b << 16));
    }

    // ------------------------------------------------------------------ 表面

    /// <summary>主背景（列表区、详情区）。</summary>
    public static readonly uint Background = Rgb(0xFF, 0xFF, 0xFF);

    /// <summary>次级面板（概要抽屉、详情条、底栏）。</summary>
    public static readonly uint Panel = Rgb(0xF7, 0xF7, 0xF7);

    /// <summary>输入框 / 浮层输入区的底色（比面板再深一点，像「凹」进去）。</summary>
    public static readonly uint Sunken = Rgb(0xEF, 0xF1, 0xF4);

    // ------------------------------------------------------------------ 线条

    /// <summary>普通分隔线（区块之间、浮层边框）。</summary>
    public static readonly uint Border = Rgb(0xE3, 0xE5, 0xE8);

    /// <summary>较强的分隔线（表头下边、焦点环）。</summary>
    public static readonly uint BorderStrong = Rgb(0xCD, 0xD4, 0xDE);

    // ------------------------------------------------------------------ 文字

    /// <summary>主要文字。</summary>
    public static readonly uint Text = Rgb(0x1A, 0x1A, 0x1A);

    /// <summary>次要文字（说明、提示）。</summary>
    public static readonly uint Muted = Rgb(0x5B, 0x64, 0x72);

    /// <summary>
    /// 更弱的文字（列头、占位符、禁用项）。
    ///
    /// ★ <c>#6B7280</c> 而不是更好看的 <c>#8A94A3</c>：后者对白底只有 3.07:1，
    /// 达不到 WCAG AA 正文标准（4.5:1）。列头也是要读的字，不能只看。
    /// </summary>
    public static readonly uint Faint = Rgb(0x6B, 0x72, 0x80);

    /// <summary>反白文字（画在 <see cref="Accent"/> / <see cref="Danger"/> 底上的）。</summary>
    public static readonly uint OnAccent = Rgb(0xFF, 0xFF, 0xFF);

    // ------------------------------------------------------------------ 品牌与状态

    /// <summary>
    /// 品牌强调色（橙）。
    /// ★ 与 <c>assets/filesync.svg</c> 里同步箭头的颜色**必须是同一个值**
    /// （<c>#D77800</c>）—— UI 与应用图标必须同色。
    ///
    /// ★ 用在<b>填充与边框</b>上（选中条、焦点环、按钮底）。
    /// 拿它当<b>文字</b>色不行（对白底只有 3.19:1）—— 文字请用 <see cref="AccentText"/>。
    /// </summary>
    public static readonly uint Accent = Rgb(0xD7, 0x78, 0x00);

    /// <summary>
    /// 强调色的<b>文字</b>版（深橙 <c>#A85F00</c>，对白底 4.88:1，达 WCAG AA）。
    ///
    /// ★ 为什么单独一个：<see cref="Accent"/> 是品牌橙 <c>#D77800</c>，
    /// 它在白底上只有 3.19:1，当正文读不够清楚。
    /// </summary>
    public static readonly uint AccentText = Rgb(0xA8, 0x5F, 0x00);

    /// <summary>强调色的浅底（选中行背景）。</summary>
    public static readonly uint AccentSoft = Rgb(0xFF, 0xF2, 0xE0);

    /// <summary>输入框边框（冷色，与橙底区分）。</summary>
    public static readonly uint Selection = Rgb(0xDC, 0xE9, 0xF7);

    /// <summary>成功（保存成功、状态健康）。</summary>
    public static readonly uint Success = Rgb(0x1E, 0x7A, 0x3C);

    /// <summary>
    /// 警告。
    ///
    /// ★ 刻意与 <see cref="Accent"/>（品牌橙）**可区分**：
    /// 这里用深琥珀 <c>#8A6D00</c>，不是另一个橙。
    /// <list type="bullet">
    /// <item>正常视觉下与强调色的对比度 1.54:1；</item>
    /// <item>绿色盲（deuteranopia）下 1.68:1；</item>
    /// <item>红色盲（protanopia）下 1.35:1 —— 三种视觉下都分得开；</item>
    /// <item>作为文字对白底 4.92:1，对面板底 4.59:1，达 WCAG AA。</item>
    /// </list>
    /// </summary>
    public static readonly uint Warning = Rgb(0x8A, 0x6D, 0x00);

    /// <summary>危险（删除等破坏性操作）。</summary>
    public static readonly uint Danger = Rgb(0xC0, 0x39, 0x2B);

    /// <summary>信息（蓝，与品牌橙区分）。</summary>
    public static readonly uint Info = Rgb(0x16, 0x68, 0xC4);

    // ------------------------------------------------------------------ 字体层级

    /// <summary>
    /// 字号层级（磅值，DPI 96 基准）。
    ///
    /// ★ 为什么要有层级：之前全 UI 只有「9pt 常规 / 9pt 粗体 / 9pt 等宽」三个字体，
    /// 标题、正文、说明文字**一样大**，界面看起来就是一堆同等的字。
    /// </summary>
    public static class FontSizes
    {
        /// <summary>画面标题（「FileSync — 任务配置」）。</summary>
        public const double Title = 12.0;

        /// <summary>区块标题（「配置概要」「当前字段」）。</summary>
        public const double Heading = 10.0;

        /// <summary>正文（字段值、列表内容）。</summary>
        public const double Body = 9.0;

        /// <summary>说明文字（状态栏、列头、提示）。</summary>
        public const double Caption = 8.5;

        /// <summary>等宽（路径、日志、ID）。</summary>
        public const double Mono = 9.0;
    }
}
