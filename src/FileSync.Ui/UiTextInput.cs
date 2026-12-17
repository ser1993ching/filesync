using System.Text;

namespace FileSync.Ui;

/// <summary>
/// 单行文本输入（T4.5 设置页用）。
///
/// ### 为什么需要它
///
/// 排除规则必须由用户**手打**（`*.tmp`、`build/` 这些没法从列表里挑）。
/// 而这个自绘窗口原先**完全没有文本输入**（规范 §8 的理由：没有输入框就没有 IME 组合问题）。
///
/// ### 边界（说清楚比假装没有好）
///
/// <list type="bullet">
/// <item><b>不支持 IME 组合输入</b>：直接吃 <c>WM_CHAR</c>，输入法组字过程不参与。
/// 规则里全是 ASCII 通配符，实际不受影响；</item>
/// <item><b>只支持单行</b>：Enter 提交、Esc 取消；</item>
/// <item>纯状态、无 Win32，所以「提交前不能为空」「Esc 一定不提交」能被离线断言。</item>
/// </list>
/// </summary>
public sealed class UiTextInput
{
    private readonly StringBuilder _buffer = new();

    /// <summary>输入框是否开着。</summary>
    public bool Active { get; private set; }

    /// <summary>当前文本。</summary>
    public string Text => _buffer.ToString();

    /// <summary>光标位置（字符数）。</summary>
    public int Cursor { get; private set; }

    /// <summary>打开输入框（可选初值）。</summary>
    public void Open(string initial = "")
    {
        _buffer.Clear();
        _buffer.Append(initial);
        Cursor = _buffer.Length;
        Active = true;
    }

    /// <summary>关闭输入框（内容作废）。</summary>
    public void Close()
    {
        Active = false;
        _buffer.Clear();
        Cursor = 0;
    }

    /// <summary>追加一个字符（光标处插入）。</summary>
    public void Append(char ch)
    {
        if (!Active || char.IsControl(ch))
        {
            return;
        }

        _buffer.Insert(Math.Clamp(Cursor, 0, _buffer.Length), ch);
        Cursor++;
    }

    /// <summary>删掉光标前一个字符。</summary>
    public void Backspace()
    {
        if (!Active || Cursor <= 0)
        {
            return;
        }

        _buffer.Remove(Cursor - 1, 1);
        Cursor--;
    }

    /// <summary>移动光标（不越界）。</summary>
    public void MoveCursor(int delta)
    {
        if (!Active)
        {
            return;
        }

        Cursor = Math.Clamp(Cursor + delta, 0, _buffer.Length);
    }

    /// <summary>清空内容。</summary>
    public void Clear()
    {
        _buffer.Clear();
        Cursor = 0;
    }
}
