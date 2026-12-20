using FileSync.Abstractions.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 主界面「同一文件左右对齐」那一行的文本与筛选（WORKLOG §84）。
///
/// 这一组是**纯函数**测试：不建窗口、不连 Host，所以能在任何机器上跑。
/// 真机渲染由 `tools/ui-check/` 的脚本兜（那边的判据是像素，不是这里的字符串）。
/// </summary>
public class UiFilePairTests
{
    private static PreviewEntry Entry(
        PreviewCategory category,
        long lengthA = 0,
        long lengthB = 0,
        DateTimeOffset? modifiedA = null,
        DateTimeOffset? modifiedB = null,
        string path = "docs\\a.txt") =>
        new()
        {
            Path = path,
            Category = category,
            LengthA = lengthA,
            LengthB = lengthB,
            ModifiedA = modifiedA,
            ModifiedB = modifiedB,
        };

    [Fact]
    public void 只有A侧_箭头指向B()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, lengthA: 1024));

        Assert.Equal(UiFilePair.PairDirection.AtoB, row.Direction);
        Assert.Equal("-->", row.Arrow);
        Assert.Equal("仅 A 有", row.StateText);
    }

    [Fact]
    public void 只有B侧_箭头指向A()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnB, lengthB: 2048));

        Assert.Equal(UiFilePair.PairDirection.BtoA, row.Direction);
        Assert.Equal("<--", row.Arrow);
        Assert.Equal("仅 B 有", row.StateText);
    }

    /// <summary>
    /// ★ 两侧内容不同**不能**被当成某个固定方向。
    ///
    /// 往哪边走取决于冲突策略（KeepBoth 两边都留、以 A 为准覆盖 B）。
    /// 这里硬选一个就是在猜，而猜错会让用户以为文件保持了他想的那个版本。
    /// </summary>
    [Fact]
    public void 两侧不同_标成冲突而不是猜一个方向()
    {
        var different = UiFilePair.Build(Entry(PreviewCategory.Different, 100, 200));
        var conflict = UiFilePair.Build(Entry(PreviewCategory.Conflict, 100, 200));

        Assert.Equal(UiFilePair.PairDirection.Conflict, different.Direction);
        Assert.Equal(UiFilePair.PairDirection.Conflict, conflict.Direction);

        // 两个 Category 的文案要能区分开（一个是「内容不同」，一个是「真冲突」）。
        Assert.Equal("两侧不同", different.StateText);
        Assert.Equal("冲突", conflict.StateText);
    }

    [Fact]
    public void 一致的行没有方向()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.Same, 512, 512));

        Assert.Equal(UiFilePair.PairDirection.None, row.Direction);
        Assert.Equal("=", row.Arrow);
    }

    /// <summary>
    /// ★ 0 字节 ≠ 不存在。
    ///
    /// 「A 侧有一个空文件」和「A 侧根本没有这个文件」在界面上必须长得不一样，
    /// 否则用户会把「空文件」误读成「缺失」，进而以为同步漏了东西。
    /// </summary>
    [Fact]
    public void 零字节和不存在显示不同()
    {
        var zeroByte = UiFilePair.SideText(0, DateTimeOffset.UnixEpoch);
        var missing = UiFilePair.SideText(0, null);

        Assert.NotEqual(missing, zeroByte);
        Assert.Equal("—", missing);
        Assert.Contains("0 B", zeroByte, StringComparison.Ordinal);
    }

    /// <summary>缺失侧的时间也必须是占位符，不能显示成 1970 年那类假时间。</summary>
    [Fact]
    public void 缺失侧不显示假时间()
    {
        var row = UiFilePair.Build(Entry(
            PreviewCategory.OnlyOnA,
            lengthA: 100,
            modifiedA: new DateTimeOffset(2026, 12, 18, 10, 30, 0, TimeSpan.Zero)));

        Assert.DoesNotContain("1970", row.TextB, StringComparison.Ordinal);
        Assert.Equal("—", row.TextB);
        Assert.Contains("B", row.TextA, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1, "1 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024 * 1024, "1.0 MB")]
    [InlineData(1024L * 1024 * 1024, "1.0 GB")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1.0 TB")]
    public void 大小按人类可读单位显示(long bytes, string expected)
    {
        Assert.Equal(expected, UiFilePair.SizeText(bytes));
    }

    /// <summary>超大值不能溢出成负数或乱码（TB 之后不再进位，保持数字变大）。</summary>
    [Fact]
    public void 超过TB仍然可读()
    {
        var text = UiFilePair.SizeText(1024L * 1024 * 1024 * 1024 * 5);

        Assert.Contains("TB", text, StringComparison.Ordinal);
        Assert.DoesNotContain("-", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 负数大小显示占位符而不是负数()
    {
        Assert.Equal("—", UiFilePair.SizeText(-1));
    }

    /// <summary>时间显示本地时间（用户比较两个文件新旧，看 UTC 会算错）。</summary>
    [Fact]
    public void 时间显示本地时间()
    {
        var utc = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);
        var text = UiFilePair.TimeText(utc);

        Assert.Equal(utc.ToLocalTime().ToString("MM-dd HH:mm"), text);
    }

    [Fact]
    public void 时间为空显示占位符()
    {
        Assert.Equal("—", UiFilePair.TimeText(null));
    }

    /// <summary>
    /// ★ 被排除的文件**必须列出来**，而且要能一眼看出是「已排除」。
    ///
    /// 用户原话是「看得出哪些文件被同步了，以及排除了哪些」。
    /// 排除项从列表里凭空消失，用户就没法确认「我那条规则到底生效了没有」。
    /// </summary>
    [Fact]
    public void 被排除的文件仍然列出并标注()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.Excluded, 4096, 0, path: "bin\\app.dll"));

        Assert.True(row.IsExcluded);
        Assert.Contains("已排除", row.StateText, StringComparison.Ordinal);

        // 数据照实显示（大小/时间不让用户猜），只是标注不同。
        Assert.Contains("4.0 KB", row.TextA, StringComparison.Ordinal);
    }

    [Fact]
    public void 未被排除的行不标已排除()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, 100));

        Assert.False(row.IsExcluded);
        Assert.DoesNotContain("已排除", row.StateText, StringComparison.Ordinal);
    }

    /// <summary>筛选下拉框必须覆盖枚举里的每一种状态（手抄列表迟早漏项）。</summary>
    [Fact]
    public void 筛选选项覆盖全部状态()
    {
        var options = UiFileFilter.CategoryOptions;

        Assert.Equal("全部", options[0]);

        foreach (var category in Enum.GetValues<PreviewCategory>())
        {
            var text = UiFilePair.StateTextOf(category);
            Assert.Contains(text, options);
        }
    }

    /// <summary>★ 空筛选 = 显示全部。把空筛选实现成「筛出 0 条」是打开就空白的最常见来源。</summary>
    [Fact]
    public void 空筛选显示全部()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, 100));

        Assert.True(UiFilePair.Matches(row, new UiFileFilter()));
        Assert.True(UiFilePair.Matches(row, null));
    }

    [Fact]
    public void 按状态筛选()
    {
        var onlyA = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, 100));
        var onlyB = UiFilePair.Build(Entry(PreviewCategory.OnlyOnB, 100));

        var filter = new UiFileFilter { Category = "仅 A 有" };

        Assert.True(UiFilePair.Matches(onlyA, filter));
        Assert.False(UiFilePair.Matches(onlyB, filter));
    }

    [Fact]
    public void 全部不筛状态()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnB, 100));

        Assert.True(UiFilePair.Matches(row, new UiFileFilter { Category = "全部" }));
    }

    [Fact]
    public void 按路径包含筛选_忽略大小写()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, 100, path: "Docs\\Report.PDF"));

        Assert.True(UiFilePair.Matches(row, new UiFileFilter { PathContains = "report" }));
        Assert.True(UiFilePair.Matches(row, new UiFileFilter { PathContains = "REPORT" }));
        Assert.False(UiFilePair.Matches(row, new UiFileFilter { PathContains = "zzz" }));
    }

    /// <summary>被排除的行带「 · 已排除」后缀，按状态筛时前缀仍要能匹配上。</summary>
    [Fact]
    public void 已排除行的状态键去掉后缀()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.Excluded, 100));

        Assert.Equal("已排除", UiFilePair.CategoryKeyOf(row.StateText));

        var filter = new UiFileFilter { Category = "已排除" };
        Assert.True(UiFilePair.Matches(row, filter));
    }

    [Fact]
    public void 只看排除项()
    {
        var normal = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, 100));
        var excluded = UiFilePair.Build(Entry(PreviewCategory.Excluded, 100));

        var filter = new UiFileFilter { ExcludedOnly = true };

        Assert.False(UiFilePair.Matches(normal, filter));
        Assert.True(UiFilePair.Matches(excluded, filter));
    }

    [Fact]
    public void 隐藏排除项()
    {
        var normal = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, 100));
        var excluded = UiFilePair.Build(Entry(PreviewCategory.Excluded, 100));

        var filter = new UiFileFilter { HideExcluded = true };

        Assert.True(UiFilePair.Matches(normal, filter));
        Assert.False(UiFilePair.Matches(excluded, filter));
    }

    [Fact]
    public void 筛选生效状态可判断()
    {
        Assert.False(new UiFileFilter().IsActive);
        Assert.False(new UiFileFilter { Category = "全部" }.IsActive);
        Assert.True(new UiFileFilter { Category = "仅 A 有" }.IsActive);
        Assert.True(new UiFileFilter { PathContains = "x" }.IsActive);
        Assert.True(new UiFileFilter { ExcludedOnly = true }.IsActive);
    }

    /// <summary>
    /// 方向箭头只用 ASCII：中文字体缺箭头字形时 `<--` 不会变成方块，
    /// 而 `←` 在部分等宽/老字体里会。状态文字已经承担了语义，箭头只需要好看且不崩。
    /// </summary>
    [Theory]
    [InlineData(UiFilePair.PairDirection.AtoB)]
    [InlineData(UiFilePair.PairDirection.BtoA)]
    [InlineData(UiFilePair.PairDirection.Conflict)]
    [InlineData(UiFilePair.PairDirection.None)]
    public void 箭头都是ASCII(UiFilePair.PairDirection direction)
    {
        foreach (var ch in UiFilePair.ArrowOf(direction))
        {
            Assert.True(ch < 128, $"'{ch}' 不是 ASCII");
        }
    }

    // ---------------------------------------------------------------- 层级缩进（用户要求）

    /// <summary>
    /// root 下的直接子项算 0 层。用户要能一眼分清「root 下的文件」和「子目录里的文件」。
    /// </summary>
    [Theory]
    [InlineData(@"readme.txt", 0, "readme.txt")]
    [InlineData(@"docs\note.md", 1, "note.md")]
    [InlineData(@"docs\sub\deep.txt", 2, "deep.txt")]
    [InlineData(@"a\b\c\d\e.txt", 4, "e.txt")]
    public void 路径拆成层级与名字(string path, int depth, string name)
    {
        var (actualDepth, actualName, _) = UiFilePair.SplitPath(path);

        Assert.Equal(depth, actualDepth);
        Assert.Equal(name, actualName);
    }

    /// <summary>两种分隔符都认（Host 给 Windows 风格，但测试数据里两种都有）。</summary>
    [Fact]
    public void 正斜杠反斜杠都算层级()
    {
        Assert.Equal(2, UiFilePair.SplitPath("a/b/c.txt").Depth);
        Assert.Equal(2, UiFilePair.SplitPath(@"a\b\c.txt").Depth);
        Assert.Equal(2, UiFilePair.SplitPath(@"a\b/c.txt").Depth);
    }

    /// <summary>目录条目（末尾带分隔符）不能因此多算一层。</summary>
    [Fact]
    public void 目录末尾分隔符不多算层级()
    {
        Assert.Equal(0, UiFilePair.SplitPath(@"docs\").Depth);
        Assert.Equal(1, UiFilePair.SplitPath(@"docs\sub\").Depth);
        Assert.True(UiFilePair.SplitPath(@"docs\").IsDirectory);
        Assert.False(UiFilePair.SplitPath(@"docs\f.txt").IsDirectory);
    }

    /// <summary>整行只画名字，不画完整路径 —— 路径靠缩进表达。</summary>
    [Fact]
    public void 行只显示名字不显示完整路径()
    {
        var row = UiFilePair.Build(Entry(PreviewCategory.OnlyOnA, path: @"photos\2026\winter\beach.jpg"));

        Assert.Equal("beach.jpg", row.Name);
        Assert.Equal(3, row.Depth);

        // 完整路径仍保留（筛选与提示要用），只是不画在行里。
        Assert.Equal(@"photos\2026\winter\beach.jpg", row.Path);
    }

    /// <summary>层级越深缩进越宽，且线性递增。</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, UiFilePair.IndentPerLevelPx)]
    [InlineData(2, UiFilePair.IndentPerLevelPx * 2)]
    [InlineData(3, UiFilePair.IndentPerLevelPx * 3)]
    public void 缩进随层级线性递增(int depth, int expected)
    {
        Assert.Equal(expected, UiFilePair.IndentFor(depth));
    }

    /// <summary>缩进有上限：深层文件不能被挤到看不见。</summary>
    [Fact]
    public void 缩进有上限()
    {
        var capped = UiFilePair.IndentFor(UiFilePair.MaxIndentLevel);

        Assert.Equal(capped, UiFilePair.IndentFor(999));
        Assert.Equal(capped, UiFilePair.IndentFor(UiFilePair.MaxIndentLevel + 5));
    }

    /// <summary>root 直下不加树形前缀；子目录项才有。</summary>
    [Fact]
    public void root直下不加树形前缀()
    {
        Assert.Equal(string.Empty, UiFilePair.TreePrefix(0));
        Assert.NotEqual(string.Empty, UiFilePair.TreePrefix(1));
    }
}
