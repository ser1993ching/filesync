using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 底栏按钮 / 快捷键与操作说明板块 / 浮层按钮的纯逻辑门禁。
///
/// ### 为什么必须存在
///
/// 按钮的「画」和「点」是同一份几何（<see cref="UiCommandBar.Place"/>）。
/// 一旦布局漂移，真机上就是「看到按钮却点不到」—— 这种问题单靠截图和手点很难复现，
/// 但在纯函数里可以穷举（极小窗口、高 DPI、溢出截断、禁用态）。
/// </summary>
public sealed class UiCommandBarTests
{
    private static UiRect Bar(UiLayout layout) => layout.CommandBarArea;

    private static IReadOnlyList<UiCommandPlacement> Place(UiScreen screen, UiCommandState state, int width, int height, int dpi = 96)
    {
        var layout = UiLayout.Compute(width, height, dpi);

        return UiCommandBar.Place(
            UiCommandBar.For(screen, state),
            Bar(layout),
            layout.RowHeight,
            dpi);
    }

    // ---------------------------------------------------------------- 目录

    [Theory]
    [InlineData(UiScreen.TaskList)]
    [InlineData(UiScreen.ConfigDetail)]
    [InlineData(UiScreen.LogView)]
    [InlineData(UiScreen.FilePair)]
    public void 每个画面都有按钮_且标签说明快捷键都不为空(UiScreen screen)
    {
        var commands = UiCommandBar.For(screen, new UiCommandState());

        Assert.NotEmpty(commands);

        foreach (var command in commands)
        {
            Assert.False(string.IsNullOrWhiteSpace(command.Label), $"{screen} 有按钮没有标签");
            Assert.False(string.IsNullOrWhiteSpace(command.Description), $"{screen}/{command.Label} 没有说明");
            Assert.False(string.IsNullOrWhiteSpace(command.Shortcut), $"{screen}/{command.Label} 没有快捷键文本");
            Assert.NotEqual(UiAction.None, command.Action);
        }
    }

    [Fact]
    public void 同画面里按钮动作不重复()
    {
        foreach (var screen in Enum.GetValues<UiScreen>())
        {
            var commands = UiCommandBar.For(screen, new UiCommandState());

            Assert.Equal(commands.Count, commands.Select(c => c.Action).Distinct().Count());
        }
    }

    [Fact]
    public void 任务列表_未选中时依赖选中项的动作禁用()
    {
        var none = UiCommandBar.For(UiScreen.TaskList, new UiCommandState(HasSelection: false));
        var some = UiCommandBar.For(UiScreen.TaskList, new UiCommandState(HasSelection: true));

        foreach (var action in new[] { UiAction.Confirm, UiAction.OpenConfig, UiAction.OpenLogs, UiAction.DeleteTask })
        {
            Assert.False(none.Single(c => c.Action == action).Enabled, $"{action} 未选中时应禁用");
            Assert.True(some.Single(c => c.Action == action).Enabled, $"{action} 选中后应可用");
        }

        // 新建 / 刷新 / 帮助永远可用。
        foreach (var action in new[] { UiAction.NewTask, UiAction.Refresh, UiAction.Help })
        {
            Assert.True(none.Single(c => c.Action == action).Enabled, $"{action} 不该依赖选中项");
        }
    }

    [Fact]
    public void 配置页_删除规则只在选中排除规则时可用()
    {
        var onField = UiCommandBar.For(UiScreen.ConfigDetail, new UiCommandState(OnExcludeRule: false));
        var onRule = UiCommandBar.For(UiScreen.ConfigDetail, new UiCommandState(OnExcludeRule: true));

        Assert.False(onField.Single(c => c.Action == UiAction.RemoveRule).Enabled);
        Assert.True(onRule.Single(c => c.Action == UiAction.RemoveRule).Enabled);

        // 保存是主操作（强调色）。
        Assert.True(onField.Single(c => c.Action == UiAction.SaveConfig).Primary);

        // 删除是破坏性操作（危险色）。
        Assert.True(onRule.Single(c => c.Action == UiAction.RemoveRule).Destructive);
    }

    [Fact]
    public void 配置页_未保存过任务时日志按钮禁用()
    {
        var fresh = UiCommandBar.For(UiScreen.ConfigDetail, new UiCommandState(HasTaskId: false));
        var saved = UiCommandBar.For(UiScreen.ConfigDetail, new UiCommandState(HasTaskId: true));

        Assert.False(fresh.Single(c => c.Action == UiAction.OpenLogs).Enabled);
        Assert.True(saved.Single(c => c.Action == UiAction.OpenLogs).Enabled);
    }

    [Fact]
    public void 日志页_按钮标签随模式变化()
    {
        var logs = UiCommandBar.For(UiScreen.LogView, new UiCommandState(LogsShowCompleted: false));
        var completed = UiCommandBar.For(UiScreen.LogView, new UiCommandState(LogsShowCompleted: true));

        Assert.Equal("查看完成项", logs.Single(c => c.Action == UiAction.ToggleCompleted).Label);
        Assert.Equal("查看日志", completed.Single(c => c.Action == UiAction.ToggleCompleted).Label);
    }

    [Fact]
    public void 文件双列_隐藏已排除标签随状态变化_不再重复工具条控件()
    {
        var closed = UiCommandBar.For(UiScreen.FilePair, new UiCommandState(DrawerOpen: false, HideExcluded: false));
        var open = UiCommandBar.For(UiScreen.FilePair, new UiCommandState(DrawerOpen: true, HideExcluded: true));

        Assert.Equal("隐藏已排除", closed.Single(c => c.Action == UiAction.ToggleHideExcluded).Label);
        Assert.Equal("显示已排除", open.Single(c => c.Action == UiAction.ToggleHideExcluded).Label);

        // 类别 / 筛选 / 详细配置已经由文件双列工具条上的控件承担，命令条不再重复摆一遍。
        foreach (var action in new[] { UiAction.FocusNext, UiAction.EditFilter, UiAction.CategoryPrevious, UiAction.CategoryNext })
        {
            Assert.DoesNotContain(closed, c => c.Action == action);
        }
    }

    [Fact]
    public void 按动作能查到命令_未收录的动作返回空()
    {
        var command = UiCommandBar.Find(UiScreen.TaskList, new UiCommandState(HasSelection: true), UiAction.DeleteTask);

        Assert.NotNull(command);
        Assert.Equal("删除", command!.Label);

        Assert.Null(UiCommandBar.Find(UiScreen.TaskList, new UiCommandState(), UiAction.MoveUp));
    }

    // ---------------------------------------------------------------- 几何

    [Theory]
    [InlineData(UiScreen.TaskList, 1100, 720, 96)]
    [InlineData(UiScreen.ConfigDetail, 1100, 720, 96)]
    [InlineData(UiScreen.LogView, 1100, 720, 96)]
    [InlineData(UiScreen.FilePair, 1100, 720, 96)]
    [InlineData(UiScreen.TaskList, 480, 320, 96)]
    [InlineData(UiScreen.ConfigDetail, 480, 320, 96)]
    [InlineData(UiScreen.FilePair, 480, 320, 96)]
    [InlineData(UiScreen.TaskList, 1200, 800, 144)]
    [InlineData(UiScreen.ConfigDetail, 1200, 800, 144)]
    [InlineData(UiScreen.FilePair, 1200, 800, 144)]
    [InlineData(UiScreen.TaskList, 1920, 1080, 192)]
    public void 按钮都落在顶部工具条内_互不重叠(UiScreen screen, int width, int height, int dpi)
    {
        var layout = UiLayout.Compute(width, height, dpi);
        var placements = Place(screen, new UiCommandState(HasSelection: true, OnExcludeRule: true, HasTaskId: true), width, height, dpi);

        Assert.NotEmpty(placements);

        for (var i = 0; i < placements.Count; i++)
        {
            var rect = placements[i].Rect;

            Assert.True(rect.Width > 0, placements[i].Command.Label);
            Assert.True(rect.Height > 0, placements[i].Command.Label);
            Assert.True(rect.Left >= 0, placements[i].Command.Label);
            Assert.True(rect.Top >= layout.ToolbarTop, placements[i].Command.Label);
            Assert.True(rect.Bottom <= layout.ToolbarTop + layout.ToolbarHeight, placements[i].Command.Label);
            Assert.True(rect.Right <= layout.ClientWidth, placements[i].Command.Label);

            for (var j = i + 1; j < placements.Count; j++)
            {
                Assert.False(
                    Overlaps(rect, placements[j].Rect),
                    $"{placements[i].Command.Label} 与 {placements[j].Command.Label} 重叠");
            }
        }
    }

    [Theory]
    [InlineData(480, 320, 96)]
    [InlineData(600, 400, 120)]
    [InlineData(1100, 720, 96)]
    public void 小窗口溢出时_帮助仍然在(int width, int height, int dpi)
    {
        foreach (var screen in Enum.GetValues<UiScreen>())
        {
            var placements = Place(screen, new UiCommandState(), width, height, dpi);

            var help = placements.Any(p => p.Command.Action == UiAction.Help);

            Assert.True(help, $"{screen} @ {width}x{height}@{dpi} 的帮助按钮被挤掉了");
        }
    }

    [Fact]
    public void 不可返回的画面_帮助排在最右_可返回的画面_返回紧挨在帮助左侧()
    {
        var taskList = Place(UiScreen.TaskList, new UiCommandState(), 1100, 720);
        var help = taskList.Single(p => p.Command.Action == UiAction.Help).Rect;

        Assert.All(taskList.Where(p => p.Command.Action != UiAction.Help), p => Assert.True(p.Rect.Right < help.Left));

        var config = Place(UiScreen.ConfigDetail, new UiCommandState(), 1100, 720);
        var back = config.Single(p => p.Command.Action == UiAction.Escape).Rect;
        var configHelp = config.Single(p => p.Command.Action == UiAction.Help).Rect;

        Assert.True(back.Right < configHelp.Left);
        Assert.True(back.Left > 0);
    }

    [Fact]
    public void 命中测试_点中按钮中心返回该命令_点空白返回空()
    {
        var placements = Place(UiScreen.TaskList, new UiCommandState(HasSelection: true), 1100, 720);

        foreach (var placement in placements)
        {
            var centerX = placement.Rect.Left + (placement.Rect.Width / 2);
            var centerY = placement.Rect.Top + (placement.Rect.Height / 2);
            var hit = UiCommandBar.Hit(placements, centerX, centerY);

            Assert.NotNull(hit);
            Assert.Equal(placement.Command.Action, hit!.Action);
        }

        Assert.Null(UiCommandBar.Hit(placements, 5, 5));
    }

    [Fact]
    public void 命中测试_禁用按钮不响应点击()
    {
        var placements = Place(UiScreen.TaskList, new UiCommandState(HasSelection: false), 1100, 720);
        var delete = placements.Single(p => p.Command.Action == UiAction.DeleteTask);

        var centerX = delete.Rect.Left + (delete.Rect.Width / 2);
        var centerY = delete.Rect.Top + (delete.Rect.Height / 2);

        Assert.False(delete.Command.Enabled);
        Assert.Null(UiCommandBar.Hit(placements, centerX, centerY));
    }

    [Fact]
    public void 极小窗口下_按钮布局也不抛异常()
    {
        foreach (var (w, h) in new[] { (1, 1), (10, 10), (160, 40), (200, 100) })
        {
            foreach (var dpi in new[] { 0, 96, 192, 100000 })
            {
                var exception = Record.Exception(() => Place(UiScreen.ConfigDetail, new UiCommandState(), w, h, dpi));

                Assert.Null(exception);
            }
        }
    }

    // ---------------------------------------------------------------- 说明板块

    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(1200, 800, 144)]
    public void 说明板块贴在客户区右侧_不压住明细区(int width, int height, int dpi)
    {
        var layout = UiLayout.Compute(width, height, dpi);

        Assert.True(layout.HelpWidth > 0);
        Assert.Equal(width, layout.HelpLeft + layout.HelpWidth);
        Assert.Equal(width, layout.SummaryWidth + layout.DetailWidth + layout.HelpWidth);
    }

    [Fact]
    public void 宽窗口下明细区仍留够最小宽度()
    {
        var layout = UiLayout.Compute(1200, 700);

        Assert.True(layout.DetailWidth >= UiLayout.MinDetailWidthPx);
        Assert.True(layout.HelpWidth >= UiLayout.MinHelpWidthPx);
    }

    [Fact]
    public void 文件双列的说明板块与双列表格不重叠()
    {
        foreach (var (w, h) in new[] { (1200, 800), (800, 600), (640, 480), (400, 300) })
        {
            var layout = UIFilePairLayout.Compute(w, h);

            Assert.Equal(layout.ColumnBLeft + layout.ColumnBWidth, layout.BodyRight);
            Assert.Equal(layout.BodyRight, layout.HelpLeft);
            Assert.Equal(w - layout.HelpWidth, layout.BodyRight);
            Assert.True(layout.HelpWidth > 0);
        }
    }

    [Theory]
    [InlineData(UiScreen.TaskList)]
    [InlineData(UiScreen.ConfigDetail)]
    [InlineData(UiScreen.LogView)]
    [InlineData(UiScreen.FilePair)]
    public void 快捷键目录_每屏非空且键与说明都不为空(UiScreen screen)
    {
        var shortcuts = UiShortcuts.For(screen);

        Assert.NotEmpty(shortcuts);

        foreach (var shortcut in shortcuts)
        {
            Assert.False(string.IsNullOrWhiteSpace(shortcut.Key), $"{screen} 有快捷键没有键名");
            Assert.False(string.IsNullOrWhiteSpace(shortcut.Description), $"{screen}/{shortcut.Key} 没有说明");
        }
    }

    [Fact]
    public void 快捷键目录_键名在单屏内不重复()
    {
        foreach (var screen in Enum.GetValues<UiScreen>())
        {
            var keys = UiShortcuts.For(screen).Select(s => s.Key).ToList();

            Assert.Equal(keys.Count, keys.Distinct().Count());
        }
    }

    [Fact]
    public void 快捷键目录_覆盖F1与F5与Esc()
    {
        foreach (var screen in Enum.GetValues<UiScreen>())
        {
            var keys = UiShortcuts.For(screen).Select(s => s.Key).ToList();

            Assert.Contains("F1", keys);
            Assert.Contains("F5", keys);
            Assert.Contains("Esc", keys);
        }
    }

    // ---------------------------------------------------------------- 浮层按钮

    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(480, 320, 96)]
    [InlineData(1200, 800, 144)]
    [InlineData(1920, 1080, 192)]
    public void 浮层按钮都在浮层矩形内_且互不重叠(int width, int height, int dpi)
    {
        var confirmArea = UiOverlays.ConfirmArea(width, height);
        var (ok, cancel) = UiOverlays.ConfirmButtons(confirmArea, dpi);

        Assert.True(confirmArea.Contains(ok.Left, ok.Top));
        Assert.True(ok.Right <= confirmArea.Right && ok.Bottom <= confirmArea.Bottom);
        Assert.True(cancel.Right <= confirmArea.Right && cancel.Bottom <= confirmArea.Bottom);
        Assert.False(Overlaps(ok, cancel));
        Assert.True(ok.Width > 0 && ok.Height > 0);
        Assert.True(cancel.Width > 0 && cancel.Height > 0);

        var inputArea = UiOverlays.InputArea(width, height);
        var (inputOk, inputCancel) = UiOverlays.InputButtons(inputArea, dpi);

        Assert.True(inputOk.Left >= inputArea.Left && inputOk.Right <= inputArea.Right);
        Assert.True(inputCancel.Right <= inputArea.Right);
        Assert.False(Overlaps(inputOk, inputCancel));

        var helpArea = UiOverlays.HelpArea(width, height);
        var close = UiOverlays.HelpCloseButton(helpArea, dpi);

        Assert.True(close.Left >= helpArea.Left && close.Right <= helpArea.Right);
        Assert.True(close.Top >= helpArea.Top && close.Bottom <= helpArea.Bottom);
        Assert.True(close.Width > 0 && close.Height > 0);
    }

    [Fact]
    public void 浮层区域_极小窗口也不出负几何()
    {
        foreach (var (w, h) in new[] { (1, 1), (10, 10), (160, 40), (200, 100) })
        {
            foreach (var area in new[]
            {
                UiOverlays.ConfirmArea(w, h),
                UiOverlays.InputArea(w, h),
                UiOverlays.HelpArea(w, h),
            })
            {
                Assert.True(area.Width > 0, $"{w}x{h}");
                Assert.True(area.Height > 0, $"{w}x{h}");
                Assert.True(area.Left >= 0, $"{w}x{h}");
                Assert.True(area.Top >= 0, $"{w}x{h}");
            }
        }
    }

    // ---------------------------------------------------------------- 禁用态 / 焦点态

    [Fact]
    public void 点禁用按钮_命中含禁用的能拿到命令_普通命中跳过它()
    {
        var state = new UiCommandState(HasSelection: false);
        var commands = UiCommandBar.For(UiScreen.TaskList, state);
        var bar = new UiRect(0, 648, 1100, 720);
        var placed = UiCommandBar.Place(commands, bar, 22, 96);
        var open = placed.Single(p => p.Command.Action == UiAction.Confirm);
        var refresh = placed.Single(p => p.Command.Action == UiAction.Refresh);

        var openX = open.Rect.Left + (open.Rect.Width / 2);
        var openY = open.Rect.Top + (open.Rect.Height / 2);

        // 无选中时「打开」禁用：普通命中返回 null（不执行），HitAny 仍能认出按钮（只显示说明）。
        Assert.False(open.Command.Enabled);
        Assert.Null(UiCommandBar.Hit(placed, openX, openY));
        Assert.Equal(UiAction.Confirm, UiCommandBar.HitAny(placed, openX, openY)?.Action);

        // 可用按钮两者都命中。
        var refreshX = refresh.Rect.Left + (refresh.Rect.Width / 2);
        var refreshY = refresh.Rect.Top + (refresh.Rect.Height / 2);

        Assert.Equal(UiAction.Refresh, UiCommandBar.Hit(placed, refreshX, refreshY)?.Action);
        Assert.Equal(UiAction.Refresh, UiCommandBar.HitAny(placed, refreshX, refreshY)?.Action);

        // 按钮外：两个都返回 null。
        Assert.Null(UiCommandBar.HitAny(placed, bar.Left + 1, bar.Bottom - 1));
    }

    [Fact]
    public void 焦点高亮_要求同一画面同一动作同一标签()
    {
        var last = new UiCommand(UiAction.Escape, "返回", "返回上一层。", "Esc");

        Assert.True(UiCommandBar.IsCurrent(UiScreen.TaskList, last, UiScreen.TaskList, last));

        // 从未操作过
        Assert.False(UiCommandBar.IsCurrent(UiScreen.TaskList, last, null, null));

        // 跨画面：两个画面都有 Esc，但一个是「退出程序」、一个是「返回」，不能串。
        Assert.False(UiCommandBar.IsCurrent(UiScreen.TaskList, last, UiScreen.ConfigDetail, last));

        // 动态标签变了（「日志」↔「完成项」、抽屉展开 / 收起）：不再亮
        var relabeled = last with { Label = "退出程序" };

        Assert.False(UiCommandBar.IsCurrent(UiScreen.TaskList, relabeled, UiScreen.TaskList, last));

        // 不同动作
        var other = new UiCommand(UiAction.Refresh, "返回", "返回上一层。", "Esc");

        Assert.False(UiCommandBar.IsCurrent(UiScreen.TaskList, other, UiScreen.TaskList, last));
    }

    [Fact]
    public void 动态标签切换后_同一个命令不再算当前操作()
    {
        var logs = UiCommandBar.For(UiScreen.LogView, new UiCommandState(LogsShowCompleted: false))
            .Single(c => c.Action == UiAction.ToggleCompleted);
        var completed = UiCommandBar.For(UiScreen.LogView, new UiCommandState(LogsShowCompleted: true))
            .Single(c => c.Action == UiAction.ToggleCompleted);

        Assert.Equal("查看完成项", logs.Label);
        Assert.Equal("查看日志", completed.Label);
        Assert.True(UiCommandBar.IsCurrent(UiScreen.LogView, logs, UiScreen.LogView, logs));
        Assert.False(UiCommandBar.IsCurrent(UiScreen.LogView, completed, UiScreen.LogView, logs));
    }

    // ---------------------------------------------------------------- 说明换行 / 帮助浮层几何

    [Fact]
    public void 说明换行_不丢字_每行不超列数()
    {
        const string text = "保存当前配置：由 Host 校验后写入，并把回读结果覆盖草稿。";
        var lines = UiShortcuts.Wrap(text, 16).ToList();

        Assert.Equal(text, string.Concat(lines));
        Assert.All(lines, line => Assert.True(line.Length <= 16));
        Assert.True(lines.Count > 1);
        Assert.Empty(UiShortcuts.Wrap(string.Empty, 16));
    }

    [Fact]
    public void 说明换行_列数过小时夹到最少4列()
    {
        var lines = UiShortcuts.Wrap("abcdefghij", 1).ToList();

        Assert.Equal(["abcd", "efgh", "ij"], lines);
    }

    [Fact]
    public void 说明换行_不把收尾标点甩到下一行行首()
    {
        var lines = UiShortcuts.Wrap("删除任务配置「文档同步」？只删配置，不删同步目录与任务状态数据。", 16).ToList();

        Assert.Equal("删除任务配置「文档同步」？只删配置，不删同步目录与任务状态数据。", string.Concat(lines));
        Assert.All(lines, line => Assert.True(line.Length <= 16));

        for (var i = 1; i < lines.Count; i++)
        {
            Assert.False(lines[i].StartsWith('。') || lines[i].StartsWith('，') || lines[i].StartsWith('」'), $"第 {i} 行以收尾标点开头：{lines[i]}");
        }
    }

    [Fact]
    public void 按宽度单位换行_确认框长文案不丢字且每行不超宽()
    {
        const string text = "删除任务配置「文档同步」？只删配置，不删同步目录与任务状态数据。点「确认」执行，点「取消」返回。";

        var lines = UiShortcuts.WrapByUnits(text, 70).ToList();

        Assert.Equal(text, string.Concat(lines));
        Assert.All(lines, line => Assert.True(UiShortcuts.EstimateUnits(line) <= 70, $"超宽：{line}"));
        Assert.True(lines.Count >= 2);
        Assert.Empty(UiShortcuts.WrapByUnits(string.Empty, 70));
    }

    [Fact]
    public void 箭头按全角宽度估算()
    {
        Assert.Equal(2, UiShortcuts.EstimateUnits("↑"));
        Assert.Equal(7, UiShortcuts.EstimateUnits("↑ / ↓"));
    }

    [Fact]
    public void 帮助浮层在常见窗口下能放下两列与当前操作()
    {
        var area = UiOverlays.HelpArea(1100, 720);

        // 两列布局需要宽度，标题 + 当前操作 + 两列目录需要高度。
        Assert.True(area.Width >= 700, $"帮助浮层宽 {area.Width} 放不下两列");
        Assert.True(area.Height >= 420, $"帮助浮层高 {area.Height} 放不下当前操作 + 目录");
    }

    // ---------------------------------------------------------------- 键位表补充

    [Theory]
    [InlineData(UiKeyMap.VkSpace, UiAction.ToggleHideExcluded)]
    [InlineData(UiKeyMap.VkLeft, UiAction.CategoryPrevious)]
    [InlineData(UiKeyMap.VkRight, UiAction.CategoryNext)]
    public void 文件双列的三个动作也进键位表(int key, UiAction expected)
    {
        Assert.Equal(expected, UiKeyMap.Translate(key));
    }

    private static bool Overlaps(UiRect a, UiRect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    // ---------------------------------------------------------------- 任务列表不占说明板块（待办 #36）

    /// <summary>
    /// 任务列表**不给右侧说明板块留宽度**：那块内容 F1 帮助浮层已经全有，
    /// 留着的 260px 就是白扔（用户明确要求去掉）。
    /// </summary>
    [Theory]
    [InlineData(1100, 720, 96)]
    [InlineData(1600, 900, 96)]
    [InlineData(1200, 800, 144)]
    public void 任务列表不占右侧说明板块(int width, int height, int dpi)
    {
        var layout = UiLayout.Compute(width, height, dpi, showHelpPanel: false);

        Assert.Equal(0, layout.HelpWidth);

        // 宽度必须**全部**给明细区，不能留一条黑边（右边界要顶到客户区右边）。
        Assert.Equal(width, layout.DetailLeft + layout.DetailWidth);
        Assert.Equal(width, layout.SummaryWidth + layout.DetailWidth);

        // 而且明细区真的拿到了原来给说明板块的那块宽度。
        var withHelp = UiLayout.Compute(width, height, dpi, showHelpPanel: true);

        Assert.True(
            layout.DetailWidth > withHelp.DetailWidth,
            $"去掉说明板块后明细区应该更宽（{layout.DetailWidth} vs {withHelp.DetailWidth}）");
    }

    /// <summary>其它画面（配置 / 日志 / 双列）仍然保留说明板块 —— 那里没有 F1 之外的入口。</summary>
    [Fact]
    public void 其它画面仍然保留说明板块()
    {
        var layout = UiLayout.Compute(1200, 800, 96, showHelpPanel: true);

        Assert.True(layout.HelpWidth >= UiLayout.MinHelpWidthPx);
        Assert.Equal(1200, layout.SummaryWidth + layout.DetailWidth + layout.HelpWidth);
    }

    // ---------------------------------------------------------------- 立即同步（待办 #36）

    /// <summary>任务列表有「立即同步」按钮，且选中任务时才可用；它就是主操作。</summary>
    [Fact]
    public void 任务列表有立即同步按钮()
    {
        var withSelection = UiCommandBar
            .For(UiScreen.TaskList, new UiCommandState(HasSelection: true))
            .Single(c => c.Action == UiAction.SyncNow);

        Assert.True(withSelection.Enabled);
        Assert.True(withSelection.Primary);
        Assert.False(withSelection.Destructive);
        Assert.Equal("Ctrl+Enter", withSelection.Shortcut);

        var noSelection = UiCommandBar
            .For(UiScreen.TaskList, new UiCommandState(HasSelection: false))
            .Single(c => c.Action == UiAction.SyncNow);

        Assert.False(noSelection.Enabled);
    }

    /// <summary>文件双列上也有「立即同步」（从那里同步最自然：差异就在眼皮底下）。</summary>
    [Fact]
    public void 文件双列有立即同步按钮()
    {
        var command = UiCommandBar
            .For(UiScreen.FilePair, new UiCommandState(HasSelection: true))
            .Single(c => c.Action == UiAction.SyncNow);

        Assert.True(command.Enabled);
    }

    /// <summary>「立即同步」按钮在窄窗口下也排得进工具条（不能被挤掉）。</summary>
    [Theory]
    [InlineData(1100)]
    [InlineData(900)]
    [InlineData(760)]
    public void 立即同步按钮在常见窗口下排得进工具条(int width)
    {
        var layout = UiLayout.Compute(width, 700, 96, showHelpPanel: false);

        var commands = UiCommandBar.For(UiScreen.TaskList, new UiCommandState(HasSelection: true));
        var placements = UiCommandBar.Place(
            commands,
            new UiRect(0, layout.CommandBarArea.Top, width, layout.CommandBarArea.Bottom),
            layout.RowHeight,
            96);

        Assert.Contains(placements, p => p.Command.Action == UiAction.SyncNow);
    }

    /// <summary>Ctrl+Enter 必须能翻成同步动作（键位表里没有它就会“点了按钮但键盘不会”）。</summary>
    [Fact]
    public void 立即同步的快捷键写入了快捷键目录()
    {
        foreach (var screen in new[] { UiScreen.TaskList, UiScreen.FilePair })
        {
            var keys = UiShortcuts.For(screen).Select(s => s.Key).ToList();

            Assert.Contains("Ctrl+Enter", keys);
        }
    }
}
