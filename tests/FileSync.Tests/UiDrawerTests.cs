using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 文件双列右侧「任务配置」抽屉（待办清单 #4）的纯几何 + 纯状态门禁。
///
/// 证明两件事：
/// <list type="number">
/// <item>抽屉里的控件（并发数 −/数值/＋、冲突策略、排除规则编辑/删除、新增）
/// 画和点共用同一份几何（<see cref="UiDrawerPanel.Place"/>），且不会跑出抽屉 / 互相重叠；</item>
/// <item>抽屉的编辑状态（<see cref="UiDrawerSettings"/>）只产出候选配置，
/// 成功才以 Host 应答为准覆盖本地、被拒就保留上一份（不静默吞掉 Host 的拒绝）。</item>
/// </list>
/// </summary>
public sealed class UiDrawerTests
{
    private static TaskConfig Config(int concurrency = 2, params string[] excludes) => new()
    {
        TaskId = "t1",
        Name = "示例任务",
        RootA = @"C:\a",
        RootB = @"C:\b",
        Direction = SyncDirection.TwoWay,
        ConflictPolicy = ConflictPolicy.KeepBoth,
        MaxTransferConcurrency = concurrency,
        Exclude = [.. excludes],
    };

    private static (UiRect Content, UiRect Area) Geometry(int width = 1100, int height = 720, int dpi = 96)
    {
        var layout = UIFilePairLayout.Compute(width, height, dpi);
        var area = UiDrawerPanel.Area(layout, width, layout.ActionBarTop);
        var content = UiDrawerPanel.Content(area, layout.RowHeight, dpi);

        return (content, area);
    }

    private static readonly (string Label, string Value)[] Facts =
    [
        ("同步方向", "双向"),
        ("上次同步", "从未"),
    ];

    private static IReadOnlyList<UiDrawerRow> Rows(TaskConfig? config, int dpi = 96, int scrollTop = 0)
    {
        var (content, _) = Geometry(dpi: dpi);

        return UiDrawerPanel.Place(content, 22, dpi, config, Facts, scrollTop);
    }

    private static UiRect Center(UiRect rect) => new(
        rect.Left + (rect.Width / 2),
        rect.Top + (rect.Height / 2),
        rect.Left + (rect.Width / 2) + 1,
        rect.Top + (rect.Height / 2) + 1);

    private static bool Overlaps(UiRect a, UiRect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    // ---------------------------------------------------------------- 行模型

    [Fact]
    public void 有配置时_行包含并发数冲突策略规则新增与只读信息()
    {
        var rows = Rows(Config(3, "build/", "*.log"));

        Assert.Contains(rows, row => row.Kind == UiDrawerRowKind.Concurrency && row.Value == "3");
        Assert.Contains(rows, row => row.Kind == UiDrawerRowKind.ConflictPolicy && row.Value.Contains("KeepBoth"));
        Assert.Equal(2, rows.Count(row => row.Kind == UiDrawerRowKind.ExcludeRule));
        Assert.Contains(rows, row => row.Kind == UiDrawerRowKind.AddRule);
        Assert.Equal(Facts.Length, rows.Count(row => row.Kind == UiDrawerRowKind.Info && row.Controls.Count == 0));

        // 规则下标递增、标签就是规则写法本身。
        var rules = rows.Where(row => row.Kind == UiDrawerRowKind.ExcludeRule).ToList();
        Assert.Equal([0, 1], rules.Select(row => row.RuleIndex));
        Assert.Equal(["build/", "*.log"], rules.Select(row => row.Label));
    }

    [Fact]
    public void 没读到配置时_没有可交互行_只有读取中提示与信息行()
    {
        var rows = Rows(null);

        Assert.DoesNotContain(rows, row => row.Kind is UiDrawerRowKind.Concurrency or UiDrawerRowKind.ConflictPolicy or UiDrawerRowKind.ExcludeRule or UiDrawerRowKind.AddRule);
        Assert.Contains(rows, row => row.Kind == UiDrawerRowKind.Info && row.Value.Contains("正在读取"));
        Assert.All(rows, row => Assert.Empty(row.Controls));
    }

    [Fact]
    public void 行按顺序竖排_每行高等于行高_不重叠()
    {
        var rows = Rows(Config(1, "a/", "b/"));

        for (var i = 1; i < rows.Count; i++)
        {
            Assert.Equal(rows[i - 1].Row.Bottom, rows[i].Row.Top);
            Assert.Equal(22, rows[i].Row.Height);
        }
    }

    // ---------------------------------------------------------------- 行内控件几何

    [Theory]
    [InlineData(96)]
    [InlineData(144)]
    [InlineData(192)]
    public void 并发数三个控件从左到右_在行内_互不重叠(int dpi)
    {
        var rows = Rows(Config(2), dpi);
        var row = rows.Single(r => r.Kind == UiDrawerRowKind.Concurrency);

        var down = row.Controls.Single(c => c.Control == UiDrawerControl.StepDown);
        var edit = row.Controls.Single(c => c.Control == UiDrawerControl.EditValue);
        var up = row.Controls.Single(c => c.Control == UiDrawerControl.StepUp);

        Assert.True(edit.Rect.Right <= down.Rect.Left);
        Assert.True(down.Rect.Right <= up.Rect.Left);
        Assert.False(Overlaps(edit.Rect, down.Rect));
        Assert.False(Overlaps(down.Rect, up.Rect));
        Assert.False(Overlaps(edit.Rect, up.Rect));

        foreach (var control in row.Controls)
        {
            Assert.True(control.Rect.Left >= row.Row.Left, $"控件跑出行的左边（dpi {dpi}）");
            Assert.True(control.Rect.Right <= row.Row.Right, $"控件跑出行的右边（dpi {dpi}）");
            Assert.True(control.Rect.Top >= row.Row.Top);
            Assert.True(control.Rect.Bottom <= row.Row.Bottom);
            Assert.True(control.Rect.Width > 0 && control.Rect.Height > 0);
        }
    }

    [Fact]
    public void 规则行_文本区在左删除按钮在右_都在行内且不重叠()
    {
        var rows = Rows(Config(1, "build/"));
        var row = rows.Single(r => r.Kind == UiDrawerRowKind.ExcludeRule);

        var text = row.Controls.Single(c => c.Control == UiDrawerControl.EditValue);
        var delete = row.Controls.Single(c => c.Control == UiDrawerControl.Delete);

        Assert.True(text.Rect.Right <= delete.Rect.Left);
        Assert.False(Overlaps(text.Rect, delete.Rect));
        Assert.True(delete.Rect.Right <= row.Row.Right);
        Assert.True(text.Rect.Left >= row.Row.Left);
    }

    [Fact]
    public void 冲突策略整行可点_新增规则行也整行可点()
    {
        var rows = Rows(Config(1, "build/"));
        var policy = rows.Single(r => r.Kind == UiDrawerRowKind.ConflictPolicy);
        var add = rows.Single(r => r.Kind == UiDrawerRowKind.AddRule);

        Assert.Equal(UiDrawerControl.Cycle, policy.Controls.Single().Control);
        Assert.Equal(UiDrawerControl.Add, add.Controls.Single().Control);

        foreach (var row in new[] { policy, add })
        {
            var control = row.Controls.Single();

            Assert.True(control.Rect.Left >= row.Row.Left);
            Assert.True(control.Rect.Right <= row.Row.Right);
            Assert.True(control.Rect.Top >= row.Row.Top);
            Assert.True(control.Rect.Bottom <= row.Row.Bottom);
        }
    }

    [Fact]
    public void 行区横向不超出抽屉内边距()
    {
        var (content, area) = Geometry();
        var rows = Rows(Config(4, "a/", "b/", "c/"));

        foreach (var row in rows)
        {
            Assert.True(row.Row.Left >= area.Left, "行左边跑出了抽屉");
            Assert.True(row.Row.Right <= area.Right, "行右边跑出了抽屉");
            Assert.True(row.Row.Left >= content.Left);
            Assert.True(row.Row.Right <= content.Right);
        }
    }

    // ---------------------------------------------------------------- 命中测试

    [Fact]
    public void 命中_并发数三个控件各点各的()
    {
        var config = Config(5);
        var rows = Rows(config);
        var (content, _) = Geometry();
        var row = rows.Single(r => r.Kind == UiDrawerRowKind.Concurrency);

        foreach (var (control, expected) in new[]
        {
            (UiDrawerControl.StepDown, UiDrawerControl.StepDown),
            (UiDrawerControl.EditValue, UiDrawerControl.EditValue),
            (UiDrawerControl.StepUp, UiDrawerControl.StepUp),
        })
        {
            var target = Center(row.Controls.Single(c => c.Control == control).Rect);
            var hit = UiDrawerPanel.Hit(rows, content, target.Left, target.Top);

            Assert.NotNull(hit);
            Assert.Equal(UiDrawerRowKind.Concurrency, hit!.Value.Kind);
            Assert.Equal(expected, hit.Value.Control);
            Assert.Equal(config.MaxTransferConcurrency.ToString(), row.Value);
        }
    }

    [Fact]
    public void 命中_冲突策略与新增行与规则行()
    {
        var rows = Rows(Config(1, "first/", "second/"));
        var (content, _) = Geometry();

        var policy = Center(rows.Single(r => r.Kind == UiDrawerRowKind.ConflictPolicy).Controls.Single().Rect);
        var policyHit = UiDrawerPanel.Hit(rows, content, policy.Left, policy.Top);
        Assert.Equal(UiDrawerControl.Cycle, policyHit?.Control);

        var add = Center(rows.Single(r => r.Kind == UiDrawerRowKind.AddRule).Controls.Single().Rect);
        var addHit = UiDrawerPanel.Hit(rows, content, add.Left, add.Top);
        Assert.Equal(UiDrawerControl.Add, addHit?.Control);

        var rules = rows.Where(r => r.Kind == UiDrawerRowKind.ExcludeRule).ToList();
        var second = rules[1];
        var textCenter = Center(second.Controls.Single(c => c.Control == UiDrawerControl.EditValue).Rect);
        var textHit = UiDrawerPanel.Hit(rows, content, textCenter.Left, textCenter.Top);
        Assert.Equal(UiDrawerControl.EditValue, textHit?.Control);
        Assert.Equal(1, textHit?.RuleIndex);

        var deleteCenter = Center(second.Controls.Single(c => c.Control == UiDrawerControl.Delete).Rect);
        var deleteHit = UiDrawerPanel.Hit(rows, content, deleteCenter.Left, deleteCenter.Top);
        Assert.Equal(UiDrawerControl.Delete, deleteHit?.Control);
        Assert.Equal(1, deleteHit?.RuleIndex);
    }

    [Fact]
    public void 命中_标题行与信息行没有可点部件_行区外返回null()
    {
        var rows = Rows(Config(1, "a/"));
        var (content, _) = Geometry();

        var heading = rows.First(r => r.Kind == UiDrawerRowKind.Heading);
        var headingCenter = Center(heading.Row);
        var headingHit = UiDrawerPanel.Hit(rows, content, headingCenter.Left, headingCenter.Top);
        Assert.NotNull(headingHit);
        Assert.Equal(UiDrawerControl.None, headingHit!.Value.Control);

        Assert.Null(UiDrawerPanel.Hit(rows, content, content.Left + 1, content.Top - 1));
        Assert.Null(UiDrawerPanel.Hit(rows, content, content.Right + 1, content.Top + 1));
        Assert.Null(UiDrawerPanel.Hit(rows, content, content.Left + 1, content.Bottom + 1));
    }

    [Fact]
    public void 命中_滚动后行整体上移_滚出可视区的行不响应点击()
    {
        var config = Config(1, "a/", "b/", "c/", "d/");
        var (content, _) = Geometry();

        var unscrolled = UiDrawerPanel.Place(content, 22, 96, config, Facts, scrollTop: 0);
        var scrolled = UiDrawerPanel.Place(content, 22, 96, config, Facts, scrollTop: 2);

        Assert.Equal(unscrolled[0].Row.Top - 44, scrolled[0].Row.Top);

        // 第 0 行已滚出内容区（整行不在行区里）→ 不命中。
        var first = Center(scrolled[0].Row);
        Assert.Null(UiDrawerPanel.Hit(scrolled, content, first.Left, first.Top));

        // 第 2 行（滚动后落在最上面那一行）命中。
        var visible = scrolled[2];
        Assert.True(visible.Row.Top >= content.Top);
        var hit = UiDrawerPanel.Hit(scrolled, content, Center(visible.Row).Left, Center(visible.Row).Top);
        Assert.Equal(2, hit?.RowIndex);
    }

    [Fact]
    public void 滚动值被夹在合法范围()
    {
        Assert.Equal(0, UiDrawerPanel.ClampScroll(-5, 20, 10));
        Assert.Equal(0, UiDrawerPanel.ClampScroll(3, 5, 10));
        Assert.Equal(10, UiDrawerPanel.ClampScroll(99, 20, 10));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 10)]
    [InlineData(160, 40)]
    [InlineData(1100, 720)]
    public void 极端尺寸_摆行不抛异常_命中不抛异常(int width, int height)
    {
        var layout = UIFilePairLayout.Compute(width, height, 96);
        var area = UiDrawerPanel.Area(layout, width, layout.ActionBarTop);
        var content = UiDrawerPanel.Content(area, layout.RowHeight, 96);

        var config = Config(1, "build/");
        var facts = new[] { ("同步方向", "双向") };
        var rows = UiDrawerPanel.Place(content, layout.RowHeight, 96, config, facts);

        Assert.NotEmpty(rows);
        Assert.True(UiDrawerPanel.Capacity(content, layout.RowHeight) >= 1);
        _ = UiDrawerPanel.Hit(rows, content, content.Left + 1, content.Top + 1);
    }

    // ---------------------------------------------------------------- 编辑状态

    [Fact]
    public void 并发数_加减一_最小是1_其它字段原样保留()
    {
        var drawer = new UiDrawerSettings();
        drawer.Open(Config(2, "a/"));

        var up = drawer.StepConcurrency(1);
        Assert.NotNull(up);
        Assert.Equal(3, up!.MaxTransferConcurrency);
        Assert.Equal(2, drawer.Config!.MaxTransferConcurrency); // 候选不改本地（等 Host 确认）

        var down = drawer.StepConcurrency(-1);
        Assert.Equal(1, down!.MaxTransferConcurrency);
        Assert.Equal(["a/"], down.Exclude);
        Assert.Equal(SyncDirection.TwoWay, down.Direction);

        drawer.ApplySaved(new TaskConfig { TaskId = "t1", Name = "示例任务", RootA = @"C:\a", RootB = @"C:\b", MaxTransferConcurrency = 1, Exclude = ["a/"] }, "已保存");
        Assert.Null(drawer.StepConcurrency(-1)); // 已经是 1
        Assert.NotNull(drawer.StepConcurrency(1));
    }

    [Fact]
    public void 冲突策略_按配置页同一顺序循环_正反方向都对()
    {
        var drawer = new UiDrawerSettings();
        drawer.Open(Config());

        var forward = new List<ConflictPolicy>();
        var current = drawer.Config!;

        for (var i = 0; i < 4; i++)
        {
            current = drawer.CycleConflictPolicy(1)!;
            forward.Add(current.ConflictPolicy);
            drawer.ApplySaved(current, "已保存");
        }

        Assert.Equal(
            [ConflictPolicy.PreferNewer, ConflictPolicy.PreferOlder, ConflictPolicy.Manual, ConflictPolicy.KeepBoth],
            forward);

        var back = drawer.CycleConflictPolicy(-1)!;
        Assert.Equal(ConflictPolicy.Manual, back.ConflictPolicy);
    }

    [Fact]
    public void 排除规则_新增去空白_空写法不发保存_删改按下标()
    {
        var drawer = new UiDrawerSettings();
        drawer.Open(Config(1, "a/", "b/"));

        Assert.Null(drawer.AddRule("   "));
        var added = drawer.AddRule("  build/  ");
        Assert.NotNull(added);
        Assert.Equal(["a/", "b/", "build/"], added!.Exclude);

        Assert.Null(drawer.RemoveRule(-1));
        Assert.Null(drawer.RemoveRule(5));
        // 候选不会改本地（等 Host 确认）：本地仍是 a/ 与 b/
        var removed = drawer.RemoveRule(0);
        Assert.Equal(["b/"], removed!.Exclude);
        Assert.Equal(["a/", "b/"], drawer.Config!.Exclude);

        Assert.Null(drawer.ReplaceRule(0, "  "));
        var replaced = drawer.ReplaceRule(1, " c.txt ");
        Assert.Equal(["a/", "c.txt"], replaced!.Exclude);
    }

    [Fact]
    public void 保存成功_以Host应答为准覆盖本地_失败保留上一份并显示原话()
    {
        var drawer = new UiDrawerSettings();
        drawer.Open(Config(2, "a/"));

        drawer.BeginSave();
        Assert.True(drawer.Busy);
        Assert.Equal("正在保存…", drawer.Status);

        var hostSaved = Config(3, "a/", "b/");
        drawer.ApplySaved(hostSaved, "已保存并发数。");
        Assert.False(drawer.Busy);
        Assert.Equal(3, drawer.Config!.MaxTransferConcurrency);
        Assert.Equal(["a/", "b/"], drawer.Config!.Exclude);
        Assert.Equal("已保存并发数。", drawer.Status);
        Assert.Null(drawer.Problem);

        drawer.BeginSave();
        drawer.SetProblem("Host 拒绝了：规则写法非法");
        Assert.False(drawer.Busy);
        Assert.Equal(3, drawer.Config!.MaxTransferConcurrency); // 仍是 Host 上次认可的那份
        Assert.Equal("Host 拒绝了：规则写法非法", drawer.Problem);
        Assert.Null(drawer.Status);
    }

    [Fact]
    public void 每次打开任务都重置_不把上一个任务的配置留在抽屉里()
    {
        var drawer = new UiDrawerSettings();
        drawer.Open(Config(2, "old/"));
        drawer.SetProblem("上次的问题");

        drawer.Reset();
        Assert.False(drawer.Available);
        Assert.Null(drawer.Config);
        Assert.Null(drawer.Status);
        Assert.Null(drawer.Problem);

        drawer.Open(Config(1));
        Assert.True(drawer.Available);
        Assert.Empty(drawer.Config!.Exclude);
    }

    [Fact]
    public void 冲突策略标签_每个取值都有中文名且不重复()
    {
        var labels = Enum.GetValues<ConflictPolicy>().Select(UiDrawerPanel.ConflictPolicyLabel).ToList();

        Assert.All(labels, label => Assert.False(string.IsNullOrWhiteSpace(label)));
        Assert.Equal(labels.Count, labels.Distinct().Count());
    }
}
