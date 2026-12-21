using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 任务列表**表格化**的门禁：列宽计算、丢列顺序、状态色点、单元格文字。
///
/// ### 为什么这些能离线断言
///
/// 列宽和色点映射之前是埋在 <c>Win32Window</c> 绘制路径里的——
/// 那种代码只能靠「起窗口 + 截图 + 人眼看」来验证，而人眼看不出
/// 「窗口 640px 时到底丢了哪一列」、「色盲视角下橙和琥珀能不能分开」。
///
/// 所以列布局与状态映射被抽成**纯函数**（<see cref="UiTaskColumns"/>），
/// 这里把方案 §3.2 的每一条规则都变成断言。
/// </summary>
public sealed class UiTaskColumnsTests
{
    // ------------------------------------------------------------------ 列宽

    /// <summary>
    /// 宽窗口下**每一列都在**，且列之间不重叠、都在可用宽度内。
    /// </summary>
    [Theory]
    [InlineData(1100)]
    [InlineData(820)]
    [InlineData(1600)]
    public void 宽窗口下所有列都在且不重叠(int width)
    {
        var columns = UiTaskColumns.Compute(width, 100);

        Assert.Equal(9, columns.Specs.Count);

        foreach (var column in new[]
                 {
                     UiTaskColumn.RootA, UiTaskColumn.RootB,
                     UiTaskColumn.Direction, UiTaskColumn.Reachable,
                     UiTaskColumn.State, UiTaskColumn.AutoSync,
                     UiTaskColumn.Conflicts, UiTaskColumn.Recovery, UiTaskColumn.Scanned,
                 })
        {
            Assert.True(columns.Has(column), $"{width}px 下 {column} 列不该被丢掉");
        }

        AssertColumnsDoNotOverlap(columns, width);
    }

    /// <summary>
    /// **名称列已下线**：用户明确说「名称列我觉的不需要」，列表不再有这一列。
    ///
    /// 这条是防回归的 —— 名称列一旦被加回来，文件夹 A / B 会立刻被挤窄约 1/3，
    /// 正是用户抱怨的「路径显示不全」的成因。
    /// </summary>
    [Theory]
    [InlineData(1600)]
    [InlineData(1100)]
    [InlineData(820)]
    public void 名称列已下线(int width)
    {
        var columns = UiTaskColumns.Compute(width, 100);

        Assert.DoesNotContain(columns.Specs, spec => UiTaskColumns.HeaderOf(spec.Column) == "名称");
    }

    /// <summary>
    /// 目录列（A）在任何够用宽度下都不会被丢掉 —— 路径是这个列表里最重要的信息。
    /// 只有窄到 100px 这种「连内边距都不够」的极端宽度才允许丢（此时已无列可画）。
    /// </summary>
    [Theory]
    [InlineData(1100)]
    [InlineData(640)]
    [InlineData(400)]
    [InlineData(240)]
    public void 目录列在常规宽度下不会被丢掉(int width)
    {
        var columns = UiTaskColumns.Compute(width, 100);

        Assert.True(columns.Has(UiTaskColumn.RootA), $"{width}px 下文件夹 A 列被丢掉了");
    }

    /// <summary>
    /// 窄窗口按**固定顺序**丢列：上次扫描 → 恢复 → 冲突 → 状态 → 方向。
    ///
    /// 断言的是「丢的顺序」，不是「某个具体宽度下丢哪几列」——
    /// 后者会随列宽常量调整而变，前者是设计意图，必须稳定。
    /// </summary>
    [Fact]
    public void 窄窗口按固定顺序丢列()
    {
        // 从宽到窄扫一遍，记录每列的「存活宽度阈值」。
        var lastSeen = new Dictionary<UiTaskColumn, int>();

        for (var width = 2000; width >= 100; width -= 10)
        {
            var columns = UiTaskColumns.Compute(width, 100);

            foreach (var spec in columns.Specs)
            {
                lastSeen[spec.Column] = width;
            }
        }

        // 阈值从大到小 = 先被丢的列。
        var dropOrder = lastSeen
            .OrderByDescending(pair => pair.Value)
            .Select(pair => pair.Key)
            .ToList();

        Assert.Equal(
            new[]
            {
                UiTaskColumn.Scanned,
                UiTaskColumn.AutoSync,
                UiTaskColumn.Recovery,
                UiTaskColumn.Conflicts,
                UiTaskColumn.State,
                UiTaskColumn.Direction,
                UiTaskColumn.Reachable,
                UiTaskColumn.RootB,
                UiTaskColumn.RootA,
            },
            dropOrder);
    }

    /// <summary>
    /// 窗口变宽：**两个目录列一起变宽**，固定列（方向 / 状态 / 自动同步 / 冲突 / 恢复 / 上次扫描）不变。
    /// </summary>
    [Fact]
    public void 窗口变宽只加宽目录列()
    {
        var narrow = UiTaskColumns.Compute(900, 100);
        var wide = UiTaskColumns.Compute(1300, 100);

        foreach (var column in new[] { UiTaskColumn.RootA, UiTaskColumn.RootB })
        {
            var n = narrow.Find(column)!.Value;
            var w = wide.Find(column)!.Value;

            Assert.True(
                w.Right - w.Left > n.Right - n.Left,
                $"{column} 应该随窗口变宽而变宽（目录列吃剩余宽度）");
        }

        foreach (var column in new[]
                 {
                     UiTaskColumn.Direction, UiTaskColumn.State,
                     UiTaskColumn.Conflicts, UiTaskColumn.Recovery, UiTaskColumn.Scanned,
                 })
        {
            var n = narrow.Find(column)!.Value;
            var w = wide.Find(column)!.Value;

            Assert.Equal(n.Right - n.Left, w.Right - w.Left);
        }
    }

    /// <summary>数字列（冲突 / 恢复）必须**右对齐** —— 数字扫读靠右对齐，不靠空格。</summary>
    [Fact]
    public void 数字列右对齐而文字列左对齐()
    {
        var columns = UiTaskColumns.Compute(1100, 100);

        Assert.True(columns.Find(UiTaskColumn.Conflicts)!.Value.RightAligned);
        Assert.True(columns.Find(UiTaskColumn.Recovery)!.Value.RightAligned);

        Assert.False(columns.Find(UiTaskColumn.Direction)!.Value.RightAligned);
        Assert.False(columns.Find(UiTaskColumn.State)!.Value.RightAligned);
        Assert.False(columns.Find(UiTaskColumn.Scanned)!.Value.RightAligned);
    }

    /// <summary>
    /// 高 DPI 下列宽按比例放大，且仍然不重叠。
    ///
    /// ★ 不能用固定宽度（如 1100px）断言「状态列一定还在」：高 DPI 下同样的客户区像素
    /// 装不下同样多的列，丢列是**正确行为**。所以这里改成：
    /// <list type="number">
    /// <item>找一个在 96 DPI 与高 DPI 下**都存在**的固定列，断言它的宽度按比例放大；</item>
    /// <item>无论丢多少列，总不重叠、不越界。</item>
    /// </list>
    /// 这样断言的才是「DPI 缩放关系」，而不是「某个宽度下一定保留了哪几列」。
    /// </summary>
    [Theory]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void 高DPI下列宽按比例放大(int scalePercent)
    {
        // 宽度放大一倍：高 DPI 下也装得下同样多的列，才能比较同一列。
        const int Width = 2400;

        var at96 = UiTaskColumns.Compute(Width, 100);
        var scaled = UiTaskColumns.Compute(Width, scalePercent);

        var ratio = scalePercent / 100.0;

        var compared = 0;

        foreach (var column in new[]
                 {
                     UiTaskColumn.Direction, UiTaskColumn.State,
                     UiTaskColumn.Conflicts, UiTaskColumn.Recovery, UiTaskColumn.Scanned,
                 })
        {
            var a = at96.Find(column);
            var b = scaled.Find(column);

            if (a is null || b is null)
            {
                continue;
            }

            Assert.Equal(
                (int)Math.Round((a.Value.Right - a.Value.Left) * ratio),
                b.Value.Right - b.Value.Left);

            compared++;
        }

        Assert.True(compared > 0, "至少要有一列能在两种缩放下都比较（否则宽度选得太小）");

        AssertColumnsDoNotOverlap(scaled, Width);
    }

    /// <summary>非法参数必须拒绝（而不是算出一个诡异的布局）。</summary>
    [Fact]
    public void 非法参数被拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UiTaskColumns.Compute(-1, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => UiTaskColumns.Compute(800, 99));
    }

    /// <summary>
    /// ★ <b>96 DPI（即 100%）必须算得出来。</b>
    ///
    /// 这条针对一个真 bug：调用方把窗口的 <c>_dpi</c>（96）直接当缩放百分比
    /// 传进 <see cref="UiTaskColumns.Compute"/>，于是 96 &lt; 100 抛出
    /// <see cref="ArgumentOutOfRangeException"/>。
    ///
    /// 异常从 <c>WM_PAINT</c> 里逃出 → <c>EndPaint</c> 没跑 →
    /// 窗口永远没完成一次绘制 → **真机上整面全黑**（截图全 (0,0,0)），
    /// 而所有窗口无关的单测当时都是绿的。
    ///
    /// 所以这里直接钉「最常见的入参能过」，把它锁在纯逻辑层。
    /// </summary>
    [Fact]
    public void 常见DPI缩放百分比都能算出布局()
    {
        // 96/120/144/192 DPI 分别对应 100/125/150/200%。（96 DPI 就是 100%，最常见的入参。）
        foreach (var percent in new[] { 100, 125, 150, 200 })
        {
            var columns = UiTaskColumns.Compute(1100, percent);

            Assert.NotEmpty(columns.Specs);
            Assert.True(columns.Has(UiTaskColumn.RootA));
        }
    }

    /// <summary>
    /// 窗口的<b>真实</b>绘制尺度能走通整条链路：
    /// 96 DPI 下算出的列边界都落在列表区宽度内。
    ///
    /// 这条不复现 WM_PAINT（那需要真窗口），但把它用到的那套参数组合锁住了。
    /// </summary>
    [Theory]
    [InlineData(1100, 96)]
    [InlineData(1100, 120)]
    [InlineData(1100, 144)]
    [InlineData(820, 96)]
    public void 真实DPI下明细区宽度能算出不越界的列(int clientWidth, int dpi)
    {
        var layout = UiLayout.Compute(clientWidth, 720, dpi);
        var percent = (int)Math.Round(Math.Max(96, dpi) * 100 / 96.0);

        var columns = UiTaskColumns.Compute(layout.DetailWidth, percent);

        AssertColumnsDoNotOverlap(columns, layout.DetailWidth);
    }

    /// <summary>
    /// 列坐标必须平移到明细区：绘制和点击都用同一套客户区坐标。
    ///
    /// 回归真机事故（WORKLOG §92）：<see cref="UiTaskColumns.Compute"/> 返回相对列表区的坐标，
    /// 绘制时却直接当客户区坐标用 —— 表格画到左侧概要栏上、点可见行选不中。
    /// </summary>
    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(1100, 720, 144)]
    [InlineData(820, 640, 96)]
    public void 列坐标平移到明细区后不越界也不压住概要栏(int width, int height, int dpi)
    {
        var layout = UiLayout.Compute(width, height, dpi);
        var percent = (int)Math.Round(Math.Max(96, dpi) * 100 / 96.0);
        var columns = UiTaskColumns.Compute(layout.DetailWidth, percent).Shift(layout.DetailLeft);

        Assert.NotEmpty(columns.Specs);
        var scaledPadding = (int)Math.Round(UiTaskColumns.PaddingPx * (Math.Max(96, dpi) / 96.0));
        Assert.Equal(layout.DetailLeft + scaledPadding, columns.Specs[0].Left);

        foreach (var spec in columns.Specs)
        {
            Assert.True(spec.Left >= layout.DetailLeft, $"{spec.Column} 压到概要栏上（Left={spec.Left}）");
            Assert.True(
                spec.Right <= layout.DetailLeft + layout.DetailWidth,
                $"{spec.Column} 越出明细区（Right={spec.Right}）");
        }
    }

    // ------------------------------------------------------------------ 状态色点

    /// <summary>
    /// 状态色点：**在干活用实心 ●、闲着用空心 ○**。
    ///
    /// 这条是「色觉障碍可辨」的关键：颜色之外字形也不同，
    /// 分不清橙/琥珀/红的人仍然能看出「在忙」和「没在动」。
    /// </summary>
    [Theory]
    [InlineData(TaskRunState.Starting, '●')]
    [InlineData(TaskRunState.Scanning, '●')]
    [InlineData(TaskRunState.Planning, '●')]
    [InlineData(TaskRunState.Executing, '●')]
    [InlineData(TaskRunState.Recovering, '●')]
    [InlineData(TaskRunState.Failed, '●')]
    [InlineData(TaskRunState.Idle, '○')]
    [InlineData(TaskRunState.Paused, '○')]
    public void 状态色点的字形区分在忙与闲着(TaskRunState state, char expected)
    {
        var badge = UiTaskColumns.StateBadge(state);

        Assert.NotNull(badge);
        Assert.Equal(expected, badge!.Value.Glyph);
    }

    /// <summary>「在干活」的状态用品牌橙（填充色），不用文字橙 —— 填充色更醒目。</summary>
    [Theory]
    [InlineData(TaskRunState.Starting)]
    [InlineData(TaskRunState.Scanning)]
    [InlineData(TaskRunState.Planning)]
    [InlineData(TaskRunState.Executing)]
    public void 干活中的状态用品牌橙(TaskRunState state)
    {
        Assert.Equal(UiTheme.Accent, UiTaskColumns.StateBadge(state)!.Value.Color);
    }

    /// <summary>恢复中用琥珀（与橙可区分），失败用红，空闲/暂停用灰。</summary>
    [Fact]
    public void 恢复失败空闲分别是琥珀红灰()
    {
        Assert.Equal(UiTheme.Warning, UiTaskColumns.StateBadge(TaskRunState.Recovering)!.Value.Color);
        Assert.Equal(UiTheme.Danger, UiTaskColumns.StateBadge(TaskRunState.Failed)!.Value.Color);
        Assert.Equal(UiTheme.Muted, UiTaskColumns.StateBadge(TaskRunState.Idle)!.Value.Color);
        Assert.Equal(UiTheme.Muted, UiTaskColumns.StateBadge(TaskRunState.Paused)!.Value.Color);
    }

    /// <summary>
    /// 状态**文字**也是独立线索：每个状态都有非空的中文名，且互不重复。
    ///
    /// 如果两个状态映射到同一句话，那色点就是唯一区分手段了 —— 不允许。
    /// </summary>
    [Fact]
    public void 每个状态都有不重名的中文名()
    {
        var states = Enum.GetValues<TaskRunState>();
        var texts = states.Select(UiTaskColumns.StateText).ToList();

        Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
        Assert.Equal(texts.Count, texts.Distinct(StringComparer.Ordinal).Count());
    }

    // ------------------------------------------------------------------ 单元格文字

    // ------------------------------------------------------------------ A / B 两列（用户要求拆开）

    /// <summary>A、B 两个目录各占一列，表头分别是「文件夹 A」「文件夹 B」。</summary>
    [Fact]
    public void 目录拆成两列且表头清楚()
    {
        Assert.Equal("文件夹 A", UiTaskColumns.HeaderOf(UiTaskColumn.RootA));
        Assert.Equal("文件夹 B", UiTaskColumns.HeaderOf(UiTaskColumn.RootB));

        var columns = UiTaskColumns.Compute(1400, 100);

        Assert.True(columns.Has(UiTaskColumn.RootA));
        Assert.True(columns.Has(UiTaskColumn.RootB));

        // A 在 B 左边，且不重叠。
        var a = columns.Find(UiTaskColumn.RootA)!.Value;
        var b = columns.Find(UiTaskColumn.RootB)!.Value;

        Assert.True(a.Right <= b.Left, "文件夹 A 必须在文件夹 B 左边且不重叠");
    }

    /// <summary>段数够用的目录**原样显示**，不做任何改写（「尽量不截断」优先）。</summary>
    [Theory]
    [InlineData(@"D:\work\alpha")]
    [InlineData(@"\\192.168.1.101\filesync\photos")]
    [InlineData(@"E:\a\b\c")]
    public void 段数够用的目录原样显示(string root)
    {
        var task = MakeTask(rootA: root, rootB: root + "-b");

        Assert.Equal(root, UiTaskColumns.CellText(UiTaskColumn.RootA, task));
        Assert.Equal(root + "-b", UiTaskColumns.CellText(UiTaskColumn.RootB, task));
    }

    /// <summary>
    /// 路径过长时走**中间截断**：开头留住盘符 / 服务器，末尾留住真正的目标目录，
    /// 中间被丢掉的段换成单个省略号。
    ///
    /// 这是用户明确要的：「现在的路径截断方案是末端截断，我希望改成中间截断，
    /// 让路径的最后部分显示出来」。
    /// </summary>
    [Fact]
    public void 过长路径走中间截断且保留头部和尾部()
    {
        const string Long = @"C:\Users\someone\Documents\Projects\filesync\photos\2026\trip";

        var text = UiTaskColumns.RootText(Long);

        // 头部：盘符还在。
        Assert.StartsWith(@"C:\", text, StringComparison.Ordinal);

        // 省略号在中间，不在末尾。
        var ellipsis = text.IndexOf(UiTaskColumns.Ellipsis, StringComparison.Ordinal);
        Assert.True(ellipsis > 2, $"省略号应在中间：{text}");
        Assert.DoesNotContain("…", text[(ellipsis + 1)..][^1..]);

        // 尾部：真正的目标目录「trip」完整保留 —— 末端截断会把它丢掉。
        Assert.EndsWith(@"\trip", text, StringComparison.Ordinal);
        Assert.Contains("2026", text, StringComparison.Ordinal);

        // 中间那些可推断的段被丢掉了。
        Assert.DoesNotContain("Documents", text, StringComparison.Ordinal);
    }

    /// <summary>UNC 路径的中间截断要留住 **服务器 + 共享名**（两段），否则不知道是哪台机器。</summary>
    [Fact]
    public void UNC路径的头部留住服务器和共享名()
    {
        const string Long = @"\\192.168.1.101\filesync\a\b\c\d\e\photos";

        var text = UiTaskColumns.RootText(Long);

        Assert.StartsWith(@"\\192.168.1.101\filesync\", text, StringComparison.Ordinal);
        Assert.EndsWith(@"\photos", text, StringComparison.Ordinal);
    }

    /// <summary>不切出半拉名字：每一段要么完整保留，要么整段被丢。</summary>
    [Fact]
    public void 中间截断不切碎路径段()
    {
        const string Long = @"D:\alpha\bravo\charlie\delta\echo\foxtrot\golf";

        var text = UiTaskColumns.RootText(Long);
        var kept = text.Split('\u2026', StringSplitOptions.TrimEntries);

        // 省略号两侧的每一段都必须是原路径里完整存在的一段。
        foreach (var piece in kept)
        {
            foreach (var segment in piece.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                var normalized = segment.TrimStart(':');
                Assert.Contains(
                    normalized,
                    new[] { "D:", "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf" },
                    StringComparer.Ordinal);
            }
        }
    }

    /// <summary>段数在预算内的路径**一字不改**（包括末尾有没有分隔符）。</summary>
    [Theory]
    [InlineData(@"C:\a")]
    [InlineData(@"C:\a\b\c")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"C:\a\b\c\d")]
    public void 段数在预算内的路径一字不改(string root)
    {
        Assert.Equal(root, UiTaskColumns.RootText(root));
    }

    /// <summary>段数预算：保留的分段总数不超过 <see cref="UiTaskColumns.MaxRootSegments"/>。</summary>
    [Theory]
    [InlineData(@"C:\a\b\c\d\e\f\g\h")]
    [InlineData(@"\\srv\share\a\b\c\d\e\f")]
    public void 中间截断后的段数不超预算(string root)
    {
        var text = UiTaskColumns.RootText(root, maxSegments: 5);
        var (_, segments) = UiTaskColumns.SplitSegments(text.Replace("\u2026", "", StringComparison.Ordinal));

        Assert.True(segments.Count <= 5, $"保留段数 {segments.Count} 超过预算：{text}");
    }

    /// <summary>拆分器两种分隔符都认，且 UNC 前缀不会被拆成空段。</summary>
    [Fact]
    public void 路径拆分器认得两种分隔符()
    {
        var (sep, segments) = UiTaskColumns.SplitSegments(@"\\srv\share\a");
        Assert.Equal("\\", sep);
        Assert.Equal(new[] { @"\\srv", "share", "a" }, segments);

        var (posixSep, posixSegments) = UiTaskColumns.SplitSegments("/mnt/data/photos");
        Assert.Equal("/", posixSep);
        Assert.Equal(new[] { "mnt", "data", "photos" }, posixSegments);
    }

    /// <summary>段数预算太小是调用方的错，直接拒（而不是画出一个只剩省略号的奇怪值）。</summary>
    [Fact]
    public void 段数预算太小被拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UiTaskColumns.RootText(@"C:\a", maxSegments: 2));
    }

    /// <summary>空白路径显示破折号，不是空字符串（空白看着像渲染失败）。</summary>
    [Fact]
    public void 空路径显示破折号()
    {
        var task = MakeTask(rootA: "   ", rootB: "");

        Assert.Equal("—", UiTaskColumns.CellText(UiTaskColumn.RootA, task));
        Assert.Equal("—", UiTaskColumns.CellText(UiTaskColumn.RootB, task));
    }

    /// <summary>目录列走路径式省略（在分隔符处缩），其它列走普通末尾省略。</summary>
    [Fact]
    public void 目录列用路径式省略()
    {
        Assert.True(UiTaskColumns.IsPathColumn(UiTaskColumn.RootA));
        Assert.True(UiTaskColumns.IsPathColumn(UiTaskColumn.RootB));

        foreach (var column in new[]
                 {
                     UiTaskColumn.Direction, UiTaskColumn.State,
                     UiTaskColumn.Conflicts, UiTaskColumn.Recovery, UiTaskColumn.Scanned,
                 })
        {
            Assert.False(UiTaskColumns.IsPathColumn(column), $"{column} 不该用路径式省略");
        }
    }

    /// <summary>
    /// 宽窗口下目录列**比概览列（上次扫描）宽得多** —— 用户明确说概览列可以变窄、
    /// 路径要尽量不截断。
    /// </summary>
    [Theory]
    [InlineData(1200)]
    [InlineData(1400)]
    [InlineData(1600)]
    public void 目录列比概览列宽得多(int width)
    {
        var columns = UiTaskColumns.Compute(width, 100);

        var a = columns.Find(UiTaskColumn.RootA)!.Value;
        var scanned = columns.Find(UiTaskColumn.Scanned)!.Value;

        Assert.True(
            a.Right - a.Left > (scanned.Right - scanned.Left) * 2,
            $"{width}px 下目录列（{a.Right - a.Left}）应该远宽于概览列（{scanned.Right - scanned.Left}）");
    }

    /// <summary>目录列要「尽量不截断」：常见路径长度能整条放下。</summary>
    [Fact]
    public void 宽窗口下能放下常见路径()
    {
        var columns = UiTaskColumns.Compute(1400, 100);
        var a = columns.Find(UiTaskColumn.RootA)!.Value;
        var width = a.Right - a.Left;

        // 半角字符按 ~7px 估（UiCommandBar.UnitWidthPx 同源口径）。
        const int UnitPx = 7;
        const string Sample = @"\\192.168.1.101\filesync\photos-2026";

        Assert.True(
            Sample.Length * UnitPx <= width,
            $"目录列宽 {width}px 放不下 {Sample.Length} 字符的路径（约需 {Sample.Length * UnitPx}px）");
    }

    /// <summary>数字列是纯数字（不带「冲突」前缀 —— 表头已经说了）。</summary>
    [Fact]
    public void 数字列是纯数字()
    {
        var task = MakeTask(conflicts: 3, recovery: 12);

        Assert.Equal("3", UiTaskColumns.CellText(UiTaskColumn.Conflicts, task));
        Assert.Equal("12", UiTaskColumns.CellText(UiTaskColumn.Recovery, task));
    }

    /// <summary>从未扫描过的任务显示破折号，不是空白（空白看起来像渲染失败）。</summary>
    [Fact]
    public void 从未扫描显示破折号()
    {
        var task = MakeTask(lastScan: null);

        Assert.Equal("—", UiTaskColumns.CellText(UiTaskColumn.Scanned, task));
    }

    /// <summary>
    /// 扫描时间用固定的 <c>MM-dd HH:mm</c>，且**不随区域设置变**。
    ///
    /// 列宽是按这个格式算出来的；格式一变（或跟着机器区域设置变成 dd/MM 之类）
    /// 就会把「上次扫描」列撑爆或截断。
    /// </summary>
    [Fact]
    public void 扫描时间格式固定()
    {
        var scan = new DateTimeOffset(2026, 12, 18, 13, 20, 45, TimeSpan.Zero);
        var task = MakeTask(lastScan: scan);

        var text = UiTaskColumns.CellText(UiTaskColumn.Scanned, task);

        // 本地时区偏移会改变小时，但格式必须是 MM-dd HH:mm（长度固定 11）。
        Assert.Matches(@"^\d{2}-\d{2} \d{2}:\d{2}$", text);
        Assert.Equal(11, text.Length);
    }

    /// <summary>方向列用箭头人话，且三个方向互不重复。</summary>
    [Fact]
    public void 方向列互不重复()
    {
        var texts = new[]
        {
            UiTaskColumns.DirectionText(SyncDirection.TwoWay),
            UiTaskColumns.DirectionText(SyncDirection.OneWayToB),
            UiTaskColumns.DirectionText(SyncDirection.OneWayToA),
        };

        Assert.Equal(3, texts.Distinct(StringComparer.Ordinal).Count());
        Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
    }

    /// <summary>
    /// 自动同步列：**开 / 关**要说清，且「配置开着但其实没在跑」必须能看出来。
    ///
    /// 这是这一列存在的全部理由。只显示「开」的话，
    /// 「配置开着但循环停了」在列表里完全隐形 —— 用户会以为它在同步。
    /// </summary>
    [Fact]
    public void 自动同步列分得清开着在跑与开着没跑()
    {
        Assert.Equal("关", UiTaskColumns.CellText(UiTaskColumn.AutoSync, MakeTask(autoSync: false, autoSyncState: null)));
        Assert.Equal("开", UiTaskColumns.CellText(UiTaskColumn.AutoSync, MakeTask(autoSync: true, autoSyncState: "running")));

        // 本 Host 没装配循环管理器（无从判断）→ 只能说「开」，不假装在跑也不谎报停了。
        Assert.Equal("开", UiTaskColumns.CellText(UiTaskColumn.AutoSync, MakeTask(autoSync: true, autoSyncState: null)));

        Assert.Equal("开·停", UiTaskColumns.CellText(UiTaskColumn.AutoSync, MakeTask(autoSync: true, autoSyncState: "stopped")));
        Assert.Equal("开·限", UiTaskColumns.CellText(UiTaskColumn.AutoSync, MakeTask(autoSync: true, autoSyncState: "over-limit")));
    }

    /// <summary>自动同步列的四种取值互不重复（不能有两档画成一样的字）。</summary>
    [Fact]
    public void 自动同步列四种取值互不重复()
    {
        var texts = new[]
        {
            MakeTask(autoSync: false, autoSyncState: null),
            MakeTask(autoSync: true, autoSyncState: "running"),
            MakeTask(autoSync: true, autoSyncState: "stopped"),
            MakeTask(autoSync: true, autoSyncState: "over-limit"),
        }.Select(UiTaskColumns.AutoSyncText).ToList();

        Assert.Equal(4, texts.Distinct(StringComparer.Ordinal).Count());
        Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
    }

    /// <summary>
    /// 自动同步列的宽度要放得下：表头「自动同步」4 个汉字，以及最长的数据「开·停」。
    /// </summary>
    [Fact]
    public void 自动同步列宽放得下表头与最长数据()
    {
        var wide = UiTaskColumns.Compute(1600, 100).Find(UiTaskColumn.AutoSync)
            ?? throw new InvalidOperationException("1600px 下自动同步列不该被丢掉");

        var width = wide.Right - wide.Left;

        // 与目录列测试同一套估算：半角 7px，汉字按全角（2 个半角单元）。
        const int UnitPx = 7;
        var headerPx = 4 * 2 * UnitPx;

        Assert.True(width >= headerPx, $"自动同步列宽 {width}px 放不下表头「自动同步」（约需 {headerPx}px）");
    }

    /// <summary>
    /// 可达性列：**必须能指出是哪一侧掉的**。
    ///
    /// 这是用户唯一关心的问题（「我的 NAS 断了还是本地盘掉了」）。
    /// 只说「等待端点恢复」等于没说。
    /// </summary>
    [Fact]
    public void 可达性列指出是哪一侧掉了()
    {
        // 一切正常：两侧都在（最近一轮真实 IO 跑通了）。
        Assert.Equal("A✓ B✓", UiTaskColumns.ReachableText(MakeTask(autoSync: true, waitingSince: null)));

        // B 侧掉了（NAS 断网）—— 非等待的那一侧仍然是好的，不能也标坏。
        Assert.Equal(
            "A✓ B✗",
            UiTaskColumns.ReachableText(MakeTask(autoSync: true, waitingSince: DateTimeOffset.UtcNow, waitingSide: "b")));

        // A 侧掉了（本地盘）。
        Assert.Equal(
            "A✗ B✓",
            UiTaskColumns.ReachableText(MakeTask(autoSync: true, waitingSince: DateTimeOffset.UtcNow, waitingSide: "a")));
    }

    /// <summary>
    /// 不知道是哪一侧时**不许猜**：两侧都标 <c>?</c>。
    ///
    /// 猜错比不说更糟 —— 用户会照着错误的结论去查 NAS，而问题在本地盘。
    /// </summary>
    [Fact]
    public void 可达性列不知道哪一侧时两侧都标问号()
    {
        var task = MakeTask(autoSync: true, waitingSince: DateTimeOffset.UtcNow, waitingSide: null);

        Assert.Equal("A? B?", UiTaskColumns.ReachableText(task));
    }

    /// <summary>
    /// 自动同步列：**等待端点恢复**必须与「正常在跑」区分开。
    ///
    /// 这一档是现场事故的修复：以前 `_ => "开"` 把等待态兜成了「开」，
    /// 于是「NAS 掉线已等 2 小时」和「一切正常在同步」在列表里长得一模一样。
    /// </summary>
    [Fact]
    public void 自动同步列把等待端点恢复单列一档()
    {
        Assert.Equal(
            "开·等",
            UiTaskColumns.AutoSyncText(
                MakeTask(autoSync: true, autoSyncState: "running", waitingSince: DateTimeOffset.UtcNow)));

        // 对照：正常在跑还是「开」。
        Assert.Equal("开", UiTaskColumns.AutoSyncText(MakeTask(autoSync: true, autoSyncState: "running")));
    }

    // ---------------------------------------------------------------- 状态刷新口径

    /// <summary>
    /// 「操作 / 不操作」的唯一口径：**窗口在眼前 = 在操作，要刷新**。
    ///
    /// 用户的原话：「当打开 UI 界面时就认为是操作，退出 UI 界面、
    /// 只有后台运行程序时则是不操作」。所以判据是「窗口可见且没最小化」，
    /// **不是**「鼠标多久没动」—— 人盯着窗口看却不动手，仍然算在操作，
    /// 「B 端可达性」必须跟着变。
    ///
    /// 这条路径直接决定要不要装定时器：装错就是空闲时也空转（违反「空闲 CPU≈0」）。
    /// </summary>
    [Theory]
    [InlineData(true, false, true)]   // 窗口在眼前 → 刷
    [InlineData(true, true, false)]   // 最小化 → 不刷（用户看不见）
    [InlineData(false, false, false)] // 隐藏 / 未显示 → 不刷
    [InlineData(false, true, false)]  // 隐藏且最小化 → 不刷
    public void 只有窗口在眼前才持续刷新(bool visible, bool iconic, bool expected)
    {
        Assert.Equal(expected, UiStatusRefresh.ShouldRefresh(visible, iconic));
    }

    /// <summary>每个列都有非空表头文字（否则列是隐形的）。</summary>
    [Fact]
    public void 每列都有表头()
    {
        foreach (var column in Enum.GetValues<UiTaskColumn>())
        {
            Assert.False(string.IsNullOrWhiteSpace(UiTaskColumns.HeaderOf(column)), $"{column} 没有表头");
        }
    }

    // ------------------------------------------------------------------ 表头占位（UiLayout）

    /// <summary>
    /// 表头真的吃掉了一行：<c>TaskDataRows == VisibleRows - 1</c>。
    ///
    /// 这条对应一个真 bug：如果数据行照旧用 <c>VisibleRows</c>，
    /// 最后一条任务会被画到列表区外面（看不见但能选中）。
    /// </summary>
    [Fact]
    public void 表头占掉一行数据行()
    {
        var layout = UiLayout.Compute(1100, 800, 96);

        Assert.True(layout.HasTaskListHeader);
        Assert.Equal(layout.VisibleRows - 1, layout.TaskDataRows);
    }

    /// <summary>
    /// 列表区窄到只放得下一行时不画表头 —— 那时候**任务比表头重要**。
    /// </summary>
    [Fact]
    public void 只放得下一行时不画表头()
    {
        // 窗口 180px 高时明细区只有 42px = 不到两行（行高 22px）。
        var layout = UiLayout.Compute(1100, 180, 96);

        Assert.Equal(1, layout.VisibleRows);
        Assert.False(layout.HasTaskListHeader);

        // 不画表头时，那一行全部用来放任务（数据行 == 可见行）。
        Assert.Equal(1, layout.TaskDataRows);
    }

    /// <summary>
    /// 刚好放得下两行时表头出现，而数据行仍保住 1 行。
    ///
    /// 这是分界线上的形态：<b>不能因为「要画表头」就把最后一条任务挤出去</b>。
    /// </summary>
    [Fact]
    public void 刚好两行时表头出现且仍有一条数据行()
    {
        var layout = UiLayout.Compute(1100, 200, 96);

        Assert.Equal(2, layout.VisibleRows);
        Assert.True(layout.HasTaskListHeader);
        Assert.Equal(1, layout.TaskDataRows);
    }

    /// <summary>数据行数永远至少 1（否则一条任务都画不出来）。</summary>
    [Theory]
    [InlineData(1100, 180)]
    [InlineData(1100, 200)]
    [InlineData(1100, 400)]
    [InlineData(800, 600)]
    [InlineData(400, 300)]
    public void 数据行数永远至少一条(int width, int height)
    {
        Assert.True(UiLayout.Compute(width, height, 96).TaskDataRows >= 1);
    }

    // ------------------------------------------------------------------ 辅助

    /// <summary>断言列按「A → B → 方向 → 状态 → 冲突 → 恢复 → 扫描」的次序排开、不重叠、不出界。</summary>
    private static void AssertColumnsDoNotOverlap(UiTaskColumns columns, int availableWidth)
    {
        var previousRight = int.MinValue;

        foreach (var spec in columns.Specs)
        {
            // 目录列在极窄窗口下允许被压到 0 宽，但顺序必须仍然成立。
            Assert.True(spec.Left >= previousRight, $"{spec.Column} 与前一个重叠");
            Assert.True(spec.Right >= spec.Left, $"{spec.Column} 宽度为负");
            Assert.True(spec.Right <= availableWidth, $"{spec.Column} 超出可用宽度 {availableWidth}");

            previousRight = spec.Right;
        }
    }

    private static TaskSummary MakeTask(
        string name = "task",
        int conflicts = 0,
        int recovery = 0,
        DateTimeOffset? lastScan = null,
        string rootA = @"C:\a",
        string rootB = @"C:\b",
        bool autoSync = true,
        string? autoSyncState = "running",
        DateTimeOffset? waitingSince = null,
        string? waitingSide = null) => new()
        {
            TaskId = "id-" + name,
            Name = name,
            RootA = rootA,
            RootB = rootB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            State = TaskRunState.Idle,
            PendingConflicts = conflicts,
            PendingRecoveryItems = recovery,
            LastCompleteScanAtUtc = lastScan,
            AutoSyncEnabled = autoSync,
            AutoSyncState = autoSyncState,
            AutoSyncWaitingSinceUtc = waitingSince,
            AutoSyncWaitingSide = waitingSide,
        };
}
