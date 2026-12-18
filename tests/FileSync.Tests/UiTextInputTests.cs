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

    /// <summary>
    /// 回归用例：按 A 新增排除规则时，Windows 会紧接着送来同一个键的字符消息
    /// （真机实测：规则被存成 "a*.tmp" 而不是 "*.tmp"）。
    /// 触发键的字符必须被丢弃，且只丢弃那一个。
    /// </summary>
    [Fact]
    public void 输入_触发键的字符被丢弃_只丢那一个()
    {
        var input = new UiTextInput();

        input.Open(string.Empty, 'A');

        input.Append('a');

        Assert.Equal(string.Empty, input.Text);

        input.Append('*');
        input.Append('.');

        Assert.Equal("*.", input.Text);
    }

    [Fact]
    public void 输入_触发键字符先到_用户后敲的同字母不被误丢()
    {
        var input = new UiTextInput();

        input.Open(string.Empty, 'A');

        // 触发键的字符没来（先来了别的字符）：那就把 pending 清掉，
        // 用户真正敲的 'A' 不能被吃掉。
        input.Append('x');
        input.Append('A');

        Assert.Equal("xA", input.Text);
    }

    [Fact]
    public void 输入_编辑已有值时_第一次输入替换初值()
    {
        var input = new UiTextInput();

        input.Open("1", null, selectAll: true);

        Assert.Equal("1", input.Text);

        input.Append('2');

        Assert.Equal("2", input.Text);
    }

    [Fact]
    public void 输入_编辑已有值时_不动就保持原值()
    {
        var input = new UiTextInput();

        input.Open("keep", null, selectAll: true);

        Assert.Equal("keep", input.Text);
    }

    [Fact]
    public void 输入_粘贴替换全选内容并过滤控制字符()
    {
        var input = new UiTextInput();
        input.Open("1", null, selectAll: true);

        input.Insert("C:\\A\r\nB");

        Assert.Equal("C:\\AB", input.Text);
        Assert.Equal(5, input.Cursor);
    }

    [Fact]
    public void 输入_Delete删除光标后一个字符()
    {
        var input = new UiTextInput();
        input.Open("abc");
        input.Home();
        input.DeleteForward();

        Assert.Equal("bc", input.Text);
        Assert.Equal(0, input.Cursor);
    }

    [Fact]
    public void 输入_Home与End移动光标()
    {
        var input = new UiTextInput();
        input.Open("abc");

        input.Home();
        Assert.Equal(0, input.Cursor);

        input.End();
        Assert.Equal(3, input.Cursor);

        input.Append('d');
        Assert.Equal("abcd", input.Text);
    }
}
