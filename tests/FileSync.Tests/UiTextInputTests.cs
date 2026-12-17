using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 单行文本输入（<see cref="UiTextInput"/>）与二次确认（<see cref="UiConfirm"/>）的纯状态测试。
/// </summary>
public sealed class UiTextInputTests
{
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

    [Fact]
    public void 输入_光标移动不越界()
    {
        var input = new UiTextInput();
        input.Open("abc");

        input.MoveCursor(-10);
        Assert.Equal(0, input.Cursor);

        input.Append('X');
        Assert.Equal("Xabc", input.Text);

        input.MoveCursor(10);
        Assert.Equal(4, input.Cursor);

        input.Backspace();
        Assert.Equal("Xab", input.Text);
    }

    [Fact]
    public void 二次确认_按Y才确认_取消后按Y无副作用()
    {
        var confirm = new UiConfirm();

        Assert.False(confirm.Confirm());

        confirm.Open(UiConfirmKind.DeleteTask, "删除任务配置？");
        confirm.Cancel();

        Assert.False(confirm.Active);
        Assert.False(confirm.Confirm());

        confirm.Open(UiConfirmKind.DiscardChanges, "放弃修改？");

        Assert.True(confirm.Confirm());
        Assert.False(confirm.Active);
    }
}
