using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// UI 交互优化（本轮：简化新建任务 + 文件夹选择 + 顶部操作条）的纯逻辑门禁。
///
/// 分四块：
/// <list type="number">
/// <item><b>任务名自动生成</b>：按 A/B 路径生成，同名目录带上父目录区分；</item>
/// <item><b>新建任务对话框状态</b>：只收两个目录，其余用默认值，校验留给 Host；</item>
/// <item><b>新建任务对话框几何</b>：行 / 浏览按钮 / 创建取消按钮的画和点用同一份矩形；</item>
/// <item><b>配置页同步目录</b>：选目录后自动改名（手改过就不再覆盖），已有任务不自动改名。</item>
/// </list>
/// </summary>
public sealed class UiNewTaskTests
{
    // ---------------------------------------------------------------- 任务名自动生成

    [Theory]
    [InlineData(@"C:\work\docs", @"D:\backup\photos", "docs ↔ photos")]
    [InlineData(@"C:\work\docs", null, "docs")]
    [InlineData(null, @"D:\backup\photos", "photos")]
    [InlineData("", null, "")]
    [InlineData(@"C:\", @"D:\", "C: ↔ D:")]
    [InlineData(@"\\nas\share\docs", @"D:\backup\photos", "docs ↔ photos")]
    public void 任务名按两端目录自动生成(string? rootA, string? rootB, string expected)
    {
        Assert.Equal(expected, UiTaskNaming.FromRoots(rootA, rootB));
    }

    [Fact]
    public void 两端目录同名时用上一级目录区分()
    {
        Assert.Equal("work/docs ↔ backup/docs", UiTaskNaming.FromRoots(@"C:\work\docs", @"D:\backup\docs"));
    }

    [Fact]
    public void 两端目录同名且上一级也相同时用侧别后缀()
    {
        Assert.Equal("docs（A） ↔ docs（B）", UiTaskNaming.FromRoots(@"C:\work\docs", @"C:\work\docs"));
    }

    // ---------------------------------------------------------------- 新建任务对话框状态

    [Fact]
    public void 打开对话框_默认选中A端且名称为空()
    {
        var view = new UiNewTaskView();
        view.Open();

        Assert.True(view.Active);
        Assert.Equal(UiNewTaskRow.RootA, view.SelectedRow);
        Assert.Equal(string.Empty, view.RootA);
        Assert.Equal(string.Empty, view.RootB);
        Assert.Equal(string.Empty, view.Name);
        Assert.Null(view.Problem);
    }

    [Fact]
    public void 选择目录后任务名自动更新_并且跟随改目录变化()
    {
        var view = new UiNewTaskView();
        view.Open();

        view.SetRoot(UiNewTaskRow.RootA, @"C:\work\docs");
        Assert.Equal("docs", view.Name);

        view.SetRoot(UiNewTaskRow.RootB, @"D:\backup\photos");
        Assert.Equal("docs ↔ photos", view.Name);

        view.SetRoot(UiNewTaskRow.RootA, @"C:\work\music");
        Assert.Equal("music ↔ photos", view.Name);
    }

    [Fact]
    public void 上下移动在三行里循环()
    {
        var view = new UiNewTaskView();
        view.Open();

        view.Move(1);
        Assert.Equal(UiNewTaskRow.RootB, view.SelectedRow);

        view.Move(1);
        Assert.Equal(UiNewTaskRow.Create, view.SelectedRow);

        view.Move(1);
        Assert.Equal(UiNewTaskRow.RootA, view.SelectedRow);

        view.Move(-1);
        Assert.Equal(UiNewTaskRow.Create, view.SelectedRow);
    }

    [Fact]
    public void 未选目录时提交给出必填提示_不假装能保存()
    {
        var view = new UiNewTaskView();
        view.Open();

        Assert.False(view.TryBuildConfig(out _, out var error));
        Assert.Contains("A 端目录", error!, StringComparison.Ordinal);

        view.SetRoot(UiNewTaskRow.RootA, @"C:\work\docs");
        Assert.False(view.TryBuildConfig(out _, out error));
        Assert.Contains("B 端目录", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void 组装配置只带两个目录与自动名字_其余用产品默认值()
    {
        var view = new UiNewTaskView();
        view.Open();
        view.SetRoot(UiNewTaskRow.RootA, @"  C:\work\docs  ");
        view.SetRoot(UiNewTaskRow.RootB, @"D:\backup\photos");

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);

        Assert.Equal(string.Empty, config.TaskId);
        Assert.Equal("docs ↔ photos", config.Name);
        Assert.Equal(@"C:\work\docs", config.RootA);
        Assert.Equal(@"D:\backup\photos", config.RootB);
        Assert.Equal(SyncDirection.TwoWay, config.Direction);
        Assert.Equal(ConflictPolicy.KeepBoth, config.ConflictPolicy);
        Assert.Equal(DeleteMode.Recycle, config.DeleteModeA);
        Assert.Equal(DeleteMode.Recycle, config.DeleteModeB);
        Assert.False(config.AcknowledgeUnrecoverableDeletes);
        Assert.Equal(1, config.MaxTransferConcurrency);
        Assert.False(config.Lease);
        Assert.Empty(config.Exclude ?? []);
    }

    [Fact]
    public void 重新选择目录后会清掉上一次的错误提示()
    {
        var view = new UiNewTaskView();
        view.Open();

        view.SetProblem("Host：A / B 两侧同步 root 互相重叠。");
        Assert.NotNull(view.Problem);
        Assert.Null(view.Status);

        view.SetRoot(UiNewTaskRow.RootA, @"C:\work\docs");
        Assert.Null(view.Problem);
    }

    // ---------------------------------------------------------------- 新建任务对话框几何

    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(480, 320, 96)]
    [InlineData(1200, 800, 144)]
    [InlineData(1920, 1080, 192)]
    public void 对话框所有可点区域都在对话框内(int width, int height, int dpi)
    {
        var layout = UiLayout.Compute(width, height, dpi);
        var geometry = UiNewTaskLayout.Compute(width, height, layout.RowHeight, dpi);

        Assert.True(geometry.Area.Width > 0);
        Assert.True(geometry.Area.Height > 0);
        Assert.True(geometry.Area.Left >= 0 && geometry.Area.Top >= 0);
        Assert.True(geometry.Area.Right <= width && geometry.Area.Bottom <= height);

        foreach (var rect in new[]
        {
            geometry.Header,
            geometry.RowA,
            geometry.RowB,
            geometry.RowName,
            geometry.BrowseA,
            geometry.BrowseB,
            geometry.Primary,
            geometry.Secondary,
        })
        {
            Assert.True(rect.Left >= geometry.Area.Left, $"左越界：{rect}");
            Assert.True(rect.Right <= geometry.Area.Right, $"右越界：{rect}");
            Assert.True(rect.Top >= geometry.Area.Top, $"上越界：{rect}");
            Assert.True(rect.Bottom <= geometry.Area.Bottom, $"下越界：{rect}");
            Assert.True(rect.Width >= 0, $"负宽：{rect}");
            Assert.True(rect.Height >= 0, $"负高：{rect}");
        }

        // 三行从上到下，互不重叠；两个目录行的浏览按钮落在各自行内并位于右侧。
        Assert.True(geometry.RowA.Bottom <= geometry.RowB.Top);
        Assert.True(geometry.RowB.Bottom <= geometry.RowName.Top);
        Assert.True(geometry.BrowseA.Top >= geometry.RowA.Top && geometry.BrowseA.Bottom <= geometry.RowA.Bottom);
        Assert.True(geometry.BrowseB.Top >= geometry.RowB.Top && geometry.BrowseB.Bottom <= geometry.RowB.Bottom);
        Assert.True(geometry.BrowseA.Left >= geometry.RowA.Left);
        Assert.True(geometry.BrowseB.Left >= geometry.RowB.Left);

        // 创建 / 取消按钮不重叠、都在底部。
        Assert.False(Overlaps(geometry.Primary, geometry.Secondary));
        Assert.True(geometry.Primary.Top >= geometry.RowName.Bottom);
        Assert.True(geometry.Secondary.Top >= geometry.RowName.Bottom);
    }

    [Fact]
    public void 对话框命中测试_行浏览按钮与创建取消()
    {
        var layout = UiLayout.Compute(1100, 720, 96);
        var geometry = UiNewTaskLayout.Compute(1100, 720, layout.RowHeight, 96);

        Assert.Equal(UiNewTaskHit.RowA, UiNewTaskLayout.Hit(geometry, CenterX(geometry.RowA), CenterY(geometry.RowA)));
        Assert.Equal(UiNewTaskHit.RowB, UiNewTaskLayout.Hit(geometry, CenterX(geometry.RowB), CenterY(geometry.RowB)));
        Assert.Equal(UiNewTaskHit.Primary, UiNewTaskLayout.Hit(geometry, CenterX(geometry.Primary), CenterY(geometry.Primary)));
        Assert.Equal(UiNewTaskHit.Secondary, UiNewTaskLayout.Hit(geometry, CenterX(geometry.Secondary), CenterY(geometry.Secondary)));
        Assert.Equal(UiNewTaskHit.None, UiNewTaskLayout.Hit(geometry, geometry.Area.Left + 2, geometry.Area.Top + 2));

        // 点「浏览…」按钮：命中仍归该行（打开对应侧选择框），同时鼠标手型识别为可点。
        Assert.Equal(UiNewTaskHit.RowA, UiNewTaskLayout.Hit(geometry, CenterX(geometry.BrowseA), CenterY(geometry.BrowseA)));
        Assert.True(UiNewTaskLayout.IsBrowseAt(geometry, CenterX(geometry.BrowseA), CenterY(geometry.BrowseA)));
        Assert.False(UiNewTaskLayout.IsBrowseAt(geometry, geometry.RowB.Left + 2, CenterY(geometry.RowB)));
    }

    [Fact]
    public void 对话框几何在极小窗口下不抛异常也不出负尺寸()
    {
        foreach (var (w, h) in new[] { (1, 1), (10, 10), (160, 40), (200, 100) })
        {
            foreach (var dpi in new[] { 96, 192 })
            {
                var exception = Record.Exception(() =>
                {
                    var layout = UiLayout.Compute(w, h, dpi);
                    var geometry = UiNewTaskLayout.Compute(w, h, layout.RowHeight, dpi);

                    Assert.True(geometry.Area.Width > 0 && geometry.Area.Height > 0);
                    _ = UiNewTaskLayout.Hit(geometry, 0, 0);
                });

                Assert.Null(exception);
            }
        }
    }

    // ---------------------------------------------------------------- 配置页同步目录

    [Fact]
    public void 新建配置页选择目录_任务名自动跟随()
    {
        var view = new UiConfigView();
        view.OpenNew();

        Assert.True(view.ApplyPickedDirectory("rootA", @"C:\work\docs"));
        Assert.Equal("docs", view.Draft.Name);
        Assert.True(view.Dirty);

        Assert.True(view.ApplyPickedDirectory("rootB", @"D:\backup\photos"));
        Assert.Equal("docs ↔ photos", view.Draft.Name);
        Assert.Equal(@"C:\work\docs", view.CurrentRoot("rootA"));
        Assert.Equal(@"D:\backup\photos", view.CurrentRoot("rootB"));
    }

    [Fact]
    public void 新建配置页手动改名后_再选目录不再覆盖名字()
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(1);
        view.BeginEditSelected();
        Assert.True(view.ApplyEditText("我自己取的名字"));

        Assert.True(view.ApplyPickedDirectory("rootA", @"C:\work\docs"));
        Assert.Equal("我自己取的名字", view.Draft.Name);
    }

    [Fact]
    public void 已有配置换目录不自动改已有任务名()
    {
        var view = new UiConfigView();
        view.OpenExisting(new TaskConfig
        {
            TaskId = "t1",
            Name = "任务一",
            RootA = @"C:\A",
            RootB = @"D:\B",
        });

        Assert.True(view.ApplyPickedDirectory("rootA", @"C:\work\docs"));
        Assert.Equal("任务一", view.Draft.Name);
        Assert.Equal(@"C:\work\docs", view.Draft.RootA);
    }

    [Fact]
    public void 只有同步根目录字段算目录选择字段()
    {
        Assert.True(UiConfigView.IsSyncRootField("rootA"));
        Assert.True(UiConfigView.IsSyncRootField("rootB"));
        Assert.False(UiConfigView.IsSyncRootField("stateRootA"));
        Assert.False(UiConfigView.IsSyncRootField("name"));

        var view = new UiConfigView();
        view.OpenNew();
        Assert.False(view.ApplyPickedDirectory("name", "x"));
        Assert.Equal(string.Empty, view.CurrentRoot("name"));
    }

    private static int CenterX(UiRect rect) => rect.Left + (rect.Width / 2);

    private static int CenterY(UiRect rect) => rect.Top + (rect.Height / 2);

    private static bool Overlaps(UiRect a, UiRect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
