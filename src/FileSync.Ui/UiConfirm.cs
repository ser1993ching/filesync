namespace FileSync.Ui;

/// <summary>二次确认的种类（精简 UI 只保留两个会丢东西的动作）。</summary>
public enum UiConfirmKind
{
    /// <summary>没有待确认的事。</summary>
    None = 0,

    /// <summary>删除一条任务配置。</summary>
    DeleteTask,

    /// <summary>放弃配置页里未保存的修改并返回任务列表。</summary>
    DiscardChanges,
}

/// <summary>
/// 二次确认浮层的状态。
///
/// ### 为什么单独拎出来
///
/// 「破坏性操作要二次确认，确认层独占键盘」。
/// 精简后仍有两处需要：删除任务配置、放弃未保存的配置修改。
///
/// ### 语义
///
/// <list type="bullet">
/// <item><see cref="Open"/>：打开确认层（独占键盘）；</item>
/// <item><see cref="Confirm"/>：按 Y —— 返回 true 表示「确实要执行」；</item>
/// <item><see cref="Cancel"/>：按 N / Esc —— 什么都不做。</item>
/// </list>
///
/// 纯状态、无 Win32，所以「按 Y 才会执行」这条规则能被离线断言。
/// </summary>
public sealed class UiConfirm
{
    /// <summary>确认层是否开着。</summary>
    public bool Active { get; private set; }

    /// <summary>确认的种类。</summary>
    public UiConfirmKind Kind { get; private set; }

    /// <summary>确认层上显示的正文（要写清「将要发生什么」）。</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>打开确认层。</summary>
    /// <param name="kind">确认的种类。</param>
    /// <param name="text">正文。</param>
    public void Open(UiConfirmKind kind, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        Kind = kind;
        Text = text;
        Active = true;
    }

    /// <summary>确认（Y）。</summary>
    /// <returns>确实处于待确认状态才返回 true（否则按 Y 不该有任何副作用）。</returns>
    public bool Confirm()
    {
        if (!Active)
        {
            return false;
        }

        Active = false;

        return true;
    }

    /// <summary>取消（N / Esc）。</summary>
    public void Cancel() => Active = false;
}
