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
/// <item><b>触发键的字符要显式丢弃</b>：按 <c>A</c> 新增排除规则时，
/// 系统会在按键消息之后紧接着送来 <c>'A'</c> 的字符消息；不丢弃就会得到 <c>a*.tmp</c>。
/// 这一条由 <see cref="Open"/> 的 <c>triggerChar</c> 参数承担；</item>
/// <item>纯状态、无 Win32，所以「提交前不能为空」「Esc 一定不提交」「触发键字符被丢弃」
/// 都能被离线断言。</item>
/// </list>
/// </summary>
public sealed class UiTextInput
{
    private readonly StringBuilder _buffer = new();

    /// <summary>
    /// 「触发打开输入框的那个按键」产生的字符，下一个字符输入时要被丢弃。
    /// 见 <see cref="Open"/> 的 <paramref name="triggerChar"/> 说明。
    /// </summary>
    private char? _pendingSwallow;

    /// <summary>初值是否处于「全选中」状态（用户第一次输入会替换整段初值）。</summary>
    private bool _selectAll;

    /// <summary>输入框是否开着。</summary>
    public bool Active { get; private set; }

    /// <summary>当前文本。</summary>
    public string Text => _buffer.ToString();

    /// <summary>光标位置（字符数）。</summary>
    public int Cursor { get; private set; }

    /// <summary>
    /// 打开输入框（可选初值）。
    /// </summary>
    /// <param name="initial">初值（显示在框里）。</param>
    /// <param name="triggerChar">
    /// 触发打开输入框的那个按键所产生的字符：例如按 <c>A</c> 新增排除规则时是 <c>A</c>。
    /// Windows 会在按键消息之后**紧接着**送来该字符的字符消息；
    /// 不把它丢弃的话，它会混进用户输入的内容里（规则变成 <c>a*.tmp</c> 而不是 <c>*.tmp</c>）。
    /// 传 null 表示没有需要丢弃的字符。
    /// </param>
    /// <param name="selectAll">
    /// 是否「选中初值」：用户第一次输入会**替换**整段初值（编辑既有值时的常见预期），
    /// 而不是追加到末尾。默认 false = 按光标位置插入。
    /// </param>
    public void Open(string initial = "", char? triggerChar = null, bool selectAll = false)
    {
        _buffer.Clear();
        _buffer.Append(initial);
        Cursor = _buffer.Length;
        Active = true;
        _pendingSwallow = triggerChar;
        _selectAll = selectAll && _buffer.Length > 0;
    }

    /// <summary>关闭输入框（内容作废）。</summary>
    public void Close()
    {
        Active = false;
        _buffer.Clear();
        Cursor = 0;
        _pendingSwallow = null;
        _selectAll = false;
    }

    /// <summary>追加一个字符（光标处插入）。</summary>
    public void Append(char ch)
    {
        if (!Active || char.IsControl(ch))
        {
            return;
        }

        if (_pendingSwallow is { } trigger)
        {
            // 触发键的那一个字符先到：丢掉它，后面才是用户真正敲的内容。
            _pendingSwallow = null;

            if (char.ToUpperInvariant(ch) == char.ToUpperInvariant(trigger))
            {
                return;
            }
        }

        if (_selectAll)
        {
            // 初值全选中：第一次输入直接替换整段（与系统编辑框一致）。
            _selectAll = false;
            _buffer.Clear();
            Cursor = 0;
        }

        _buffer.Insert(Math.Clamp(Cursor, 0, _buffer.Length), ch);
        Cursor++;
    }

    /// <summary>整段插入文本（剪贴板粘贴）：过滤控制字符，沿用全选替换语义。</summary>
    public void Insert(string text)
    {
        if (!Active || string.IsNullOrEmpty(text))
        {
            return;
        }

        // 粘贴是用户的明确输入，不应被「触发打开输入框的按键」吞掉首字符。
        _pendingSwallow = null;

        if (_selectAll)
        {
            _selectAll = false;
            _buffer.Clear();
            Cursor = 0;
        }

        foreach (var ch in text)
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            _buffer.Insert(Math.Clamp(Cursor, 0, _buffer.Length), ch);
            Cursor++;
        }
    }

    /// <summary>删掉光标后一个字符（Delete）。</summary>
    public void DeleteForward()
    {
        if (!Active)
        {
            return;
        }

        if (_selectAll)
        {
            _selectAll = false;
            _buffer.Clear();
            Cursor = 0;
            return;
        }

        if (Cursor >= 0 && Cursor < _buffer.Length)
        {
            _buffer.Remove(Cursor, 1);
        }
    }

    /// <summary>光标移到行首（Home）。</summary>
    public void Home()
    {
        if (!Active)
        {
            return;
        }

        _selectAll = false;
        Cursor = 0;
    }

    /// <summary>光标移到行尾（End）。</summary>
    public void End()
    {
        if (!Active)
        {
            return;
        }

        _selectAll = false;
        Cursor = _buffer.Length;
    }

    /// <summary>删掉光标前一个字符。</summary>
    public void Backspace()
    {
        if (!Active || Cursor <= 0)
        {
            return;
        }

        if (_selectAll)
        {
            // 有选区时，退格删掉整个选区（与系统编辑框一致）。
            _selectAll = false;
            _buffer.Clear();
            Cursor = 0;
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

        // 用户手动挪光标 = 要精确编辑，不再整段替换。
        _selectAll = false;

        Cursor = Math.Clamp(Cursor + delta, 0, _buffer.Length);
    }

    /// <summary>清空内容。</summary>
    public void Clear()
    {
        _buffer.Clear();
        Cursor = 0;
    }
}
