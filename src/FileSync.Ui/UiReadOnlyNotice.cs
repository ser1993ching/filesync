using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>只读提示浮层里的一行（<see cref="Emphasis"/> 用于侧别标题行）。</summary>
/// <param name="Text">行文本。</param>
/// <param name="Emphasis">是否加粗强调（侧别 / 根路径标题）。</param>
public sealed record UiReadOnlyLine(string Text, bool Emphasis = false);

/// <summary>
/// 「只读文件」提示浮层的纯状态：把 Host 的只读诊断
/// （<see cref="RunProgress.ReadOnlyAccess"/>：哪些文件能访问但没有写入权限）
/// 变成可滚动的行，供模态浮层显示。
///
/// 为什么要有这个提示：运行因为权限不足失败时，用户要知道的不仅是「失败了」，
/// 而是**到底哪个文件可访问却写不了**（用户明确要求）。
///
/// 纯状态、无 Win32：滚动 / 关闭 / 摘要文案都能离线断言。
/// </summary>
public sealed class UiReadOnlyNotice
{
    /// <summary>浮层标题。</summary>
    public const string DefaultTitle = "以下文件可访问但没有写入权限";

    /// <summary>浮层是否开着（开着时独占键盘）。</summary>
    public bool Active { get; private set; }

    /// <summary>标题（固定文案，测试可断言）。</summary>
    public string Title { get; private set; } = DefaultTitle;

    /// <summary>可滚动的正文行。</summary>
    public IReadOnlyList<UiReadOnlyLine> Lines { get; private set; } = [];

    /// <summary>当前滚动到的首行下标。</summary>
    public int Scroll { get; private set; }

    /// <summary>打开浮层（报告为空时直接关掉，不弹空提示）。</summary>
    /// <param name="reports">Host 返回的只读诊断报告。</param>
    /// <param name="context">正文前的引导语（可空）。</param>
    public void Open(IReadOnlyList<ReadOnlyAccessReport> reports, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(reports);

        if (reports.Count == 0)
        {
            Close();
            return;
        }

        var lines = new List<UiReadOnlyLine>();

        if (!string.IsNullOrWhiteSpace(context))
        {
            lines.Add(new UiReadOnlyLine(context));
            lines.Add(new UiReadOnlyLine(string.Empty));
        }

        foreach (var report in reports)
        {
            lines.Add(new UiReadOnlyLine($"{SideLabel(report.Side)}：{report.Root}", Emphasis: true));

            if (!report.RootReadable)
            {
                lines.Add(new UiReadOnlyLine("    同步根不可访问（无法列出内容）"));
                continue;
            }

            if (!report.RootWritable)
            {
                lines.Add(new UiReadOnlyLine("    同步根不可写入（目录权限不足）"));
            }

            if (report.Files.Count == 0)
            {
                lines.Add(new UiReadOnlyLine("    目录内没有逐个列出的只读文件"));
            }
            else
            {
                foreach (var file in report.Files)
                {
                    lines.Add(new UiReadOnlyLine($"    {file.Path}  ——  {file.Reason}"));
                }

                if (report.Truncated)
                {
                    lines.Add(new UiReadOnlyLine("    …（只列出了前若干项，其余未显示）"));
                }
            }
        }

        Title = DefaultTitle;
        Lines = lines;
        Scroll = 0;
        Active = true;
    }

    /// <summary>关闭浮层（下次打开会重新从第一行开始）。</summary>
    public void Close()
    {
        Active = false;
        Scroll = 0;
    }

    /// <summary>按行滚动（自动夹在合法范围内）。</summary>
    /// <param name="delta">正数向下、负数向上。</param>
    /// <param name="visibleRows">当前可见行数（至少 1）。</param>
    public void ScrollBy(int delta, int visibleRows)
    {
        if (!Active)
        {
            return;
        }

        Scroll = Math.Clamp(Scroll + delta, 0, MaxScroll(visibleRows));
    }

    /// <summary>滚到第一行。</summary>
    public void ScrollToStart()
    {
        if (Active)
        {
            Scroll = 0;
        }
    }

    /// <summary>滚到最后一行。</summary>
    /// <param name="visibleRows">当前可见行数（至少 1）。</param>
    public void ScrollToEnd(int visibleRows)
    {
        if (Active)
        {
            Scroll = MaxScroll(visibleRows);
        }
    }

    private int MaxScroll(int visibleRows) =>
        Math.Max(0, Lines.Count - Math.Max(1, visibleRows));

    /// <summary>侧别中文名（a → A 侧、b → B 侧，其它原样）。</summary>
    public static string SideLabel(string side) => side switch
    {
        "a" => "A 侧",
        "b" => "B 侧",
        _ => side,
    };

    /// <summary>
    /// 底栏 / 错误文案用的一行摘要（没有报告返回 null）。
    /// 例：<c>只读提示：A 侧有 2 个文件可访问但没有写入权限（draft.txt 等）</c>
    /// </summary>
    public static string? Summarize(IReadOnlyList<ReadOnlyAccessReport>? reports)
    {
        if (reports is null || reports.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();

        foreach (var report in reports)
        {
            var side = SideLabel(report.Side);

            if (!report.RootReadable)
            {
                parts.Add($"{side} 同步根不可访问");
            }
            else if (report.Files.Count > 0)
            {
                parts.Add(report.Files.Count == 1
                    ? $"{side} 有 1 个文件可访问但没有写入权限（{report.Files[0].Path}）"
                    : $"{side} 有 {report.Files.Count} 个文件可访问但没有写入权限（如 {report.Files[0].Path}）");
            }
            else if (!report.RootWritable)
            {
                parts.Add($"{side} 同步根不可写入");
            }
        }

        return parts.Count == 0 ? null : "只读提示：" + string.Join("；", parts) + "。";
    }
}
