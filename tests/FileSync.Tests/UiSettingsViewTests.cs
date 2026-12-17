using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// T4.5 设置页的 UI 侧纯逻辑：排除规则的增删流程 + 单行输入。
///
/// 重点守住两条：
/// <list type="number">
/// <item><b>UI 不自己判规则写法</b>：合法性由 Host 说了算，UI 只负责把字符串送过去；</item>
/// <item><b>Esc 一定不提交</b>：输入态里 Esc 只取消，绝不写盘。</item>
/// </list>
/// </summary>
public sealed class UiSettingsViewTests
{
    // ---------------------------------------------------------------- 设置页状态

    [Fact]
    public void 设置页_打开后是设置画面_数据随后由Host填入()
    {
        var view = new UiSettingsView();

        view.Open("t1", "任务一");

        Assert.Equal(UiScreen.Settings, view.Screen);
        Assert.Equal("t1", view.TaskId);
        Assert.Null(view.Settings);

        view.ApplySettings(new TaskSettings
        {
            TaskId = "t1",
            Name = "任务一",
            RootA = "C:\\A",
            RootB = "D:\\B",
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            DeleteModeA = DeleteMode.Recycle,
            DeleteModeB = DeleteMode.Recycle,
            ExcludeRules = ["*.tmp", "build/"],
        });

        Assert.NotNull(view.Settings);
        Assert.Equal(2, view.Settings!.ExcludeRules.Count);

        // 默认选中第一条。
        Assert.Equal(0, view.SelectedRule);
        Assert.Equal("*.tmp", view.SelectedPattern());
    }

    [Fact]
    public void 设置页_移动选中项不越界()
    {
        var view = new UiSettingsView();
        view.Open("t1", "任务一");
        view.ApplySettings(new TaskSettings
        {
            TaskId = "t1",
            Name = "任务一",
            RootA = "A",
            RootB = "B",
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            DeleteModeA = DeleteMode.Recycle,
            DeleteModeB = DeleteMode.Recycle,
            ExcludeRules = ["a", "b"],
        });

        Assert.True(view.MoveSelection(1));
        Assert.Equal(1, view.SelectedRule);

        Assert.False(view.MoveSelection(1));
        Assert.Equal(1, view.SelectedRule);

        Assert.True(view.MoveSelection(-1));
        Assert.Equal(0, view.SelectedRule);

        Assert.False(view.MoveSelection(-1));
        Assert.Equal(0, view.SelectedRule);
    }

    [Fact]
    public void 设置页_没有规则时选中项为空()
    {
        var view = new UiSettingsView();
        view.Open("t1", "任务一");
        view.ApplySettings(new TaskSettings
        {
            TaskId = "t1",
            Name = "任务一",
            RootA = "A",
            RootB = "B",
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            DeleteModeA = DeleteMode.Recycle,
            DeleteModeB = DeleteMode.Recycle,
            ExcludeRules = [],
        });

        Assert.Equal(-1, view.SelectedRule);
        Assert.Null(view.SelectedPattern());
        Assert.False(view.MoveSelection(1));
    }

    [Fact]
    public void 设置页_Host拒绝时错误行有内容()
    {
        var view = new UiSettingsView();
        view.Open("t1", "任务一");

        view.Fail("排除规则写法不合法：不能含 '.' 或 '..' 段");

        Assert.NotNull(view.Problem);
        Assert.Contains("'.'", view.Problem!, StringComparison.Ordinal);
        Assert.Null(view.Status);
    }

    // ---------------------------------------------------------------- 单行输入

    [Fact]
    public void 输入_追加与退格()
    {
        var input = new UiTextInput();

        input.Open();

        Assert.True(input.Active);

        input.Append('*');
        input.Append('.');
        input.Append('t');

        Assert.Equal("*.t", input.Text);
        Assert.Equal(3, input.Cursor);

        input.Backspace();

        Assert.Equal("*.", input.Text);
        Assert.Equal(2, input.Cursor);
    }

    [Fact]
    public void 输入_没打开时什么也不吃()
    {
        var input = new UiTextInput();

        input.Append('x');

        Assert.Equal(string.Empty, input.Text);
    }

    [Fact]
    public void 输入_关闭后内容作废()
    {
        var input = new UiTextInput();

        input.Open();
        input.Append('a');
        input.Close();

        Assert.False(input.Active);
        Assert.Equal(string.Empty, input.Text);
    }

    [Fact]
    public void 输入_控制字符不进缓冲区()
    {
        var input = new UiTextInput();
        input.Open();

        input.Append('\n');
        input.Append('\t');

        Assert.Equal(string.Empty, input.Text);
    }

    // ---------------------------------------------------------------- 按键映射

    [Theory]
    [InlineData(UiKeyMap.VkS, UiAction.OpenSettings)]
    [InlineData(UiKeyMap.VkA, UiAction.AddRule)]
    [InlineData(UiKeyMap.VkDelete, UiAction.RemoveRule)]
    public void 设置相关的键都有动作(int key, UiAction expected)
    {
        Assert.Equal(expected, UiKeyMap.Translate(key));
    }
}
