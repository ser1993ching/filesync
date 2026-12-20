using System.Globalization;

using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>
/// 主界面「同一文件左右对齐」的一行要显示什么（纯函数，无 Win32）。
///
/// ### 这个类解决什么
///
/// 之前 UI 只有任务列表，看的是「任务」层面的数字（冲突几项、恢复几项）。
/// 用户要的是**文件层面**：一个文件在 A 侧多少字节、B 侧多少字节，
/// 这一轮会往哪边同步 —— 左右两列对齐，中间一个箭头指出方向。
///
/// ### 数据从哪来（这是关键）
///
/// 全部来自 Host 的 <see cref="PreviewEntry"/>（一次预览的一页）。
/// UI **不自己算差异、不读文件系统**：
/// <list type="bullet">
/// <item><c>LengthA/LengthB</c> → 左右两列的大小；</item>
/// <item><c>ModifiedA/ModifiedB</c> → 左右两列的时间；</item>
/// <item><c>Category</c> → 中间的方向箭头 + 状态色。</item>
/// </list>
///
/// ### 为什么方向要从 <see cref="PreviewCategory"/> 推、而不是读任务设置
///
/// 任务是 <c>TwoWay</c> 并不代表**这一行**要双向同步 —— 一个「只在 A 侧存在」的文件，
/// 这一轮的实际动作是 A→B。箭头要反映**这一行的真实动作**，
/// 否则用户看到箭头指着 B，而实际推的是 A，那是会误导人的。
/// </summary>
public static class UiFilePair
{
    /// <summary>筛选下拉框里「不筛状态」那一项的文字。
    ///
    /// 抽成常量是因为它**同时**被两处用：下拉框的第一项、以及 <see cref="Matches"/> 里
    /// 「这一项等于不筛」的判断。两处各自写一个字面量，就会出现
    /// 「下拉选「全部」反而筛出 0 条」这种一打开窗口就空白的经典 bug。
    /// </summary>
    public const string AllStates = "全部";

    /// <summary>某一行的方向箭头语义。</summary>
    public enum PairDirection
    {
        /// <summary>不涉及传输（两侧一致，或已排除）。</summary>
        None = 0,

        /// <summary>A → B。</summary>
        AtoB,

        /// <summary>B → A。</summary>
        BtoA,

        /// <summary>两侧都有、内容不同：方向未定（要等冲突策略或人工决定）。</summary>
        Conflict,
    }

    /// <summary>
    /// 一行在主界面上需要显示的**全部**文本。
    ///
    /// 做成一个 record 而不是让绘制代码现拼：这样「显示什么」可以在没有窗口的机器上
    /// 穷举断言（与 <see cref="UiTaskColumns"/> 同一套路）。
    /// </summary>
    /// <param name="Path">相对路径（完整路径，筛选与提示用）。</param>
    /// <param name="Name">**只画这一格的名字**（文件名或目录名，不带上级目录）。</param>
    /// <param name="Depth">在同步 root 下的层级（直接位于 root 下 = 0）。</param>
    /// <param name="IsDirectory">是不是目录（绘制时加尾部斜杠 / 图标）。</param>
    /// <param name="TextA">A 侧那一格（大小 + 时间）。</param>
    /// <param name="TextB">B 侧那一格。</param>
    /// <param name="Arrow">中间那一格的方向符号。</param>
    /// <param name="StateText">状态短标签（新增 / 变更 / 冲突 / 仅A / 仅B …）。</param>
    /// <param name="Direction">箭头语义（绘制时决定颜色）。</param>
    /// <param name="IsExcluded">是否被排除规则命中（画成淡色并标注）。</param>
    public readonly record struct Row(
        string Path,
        string Name,
        int Depth,
        bool IsDirectory,
        string TextA,
        string TextB,
        string Arrow,
        string StateText,
        PairDirection Direction,
        bool IsExcluded);

    /// <summary>
    /// 把相对路径拆成「层级 + 名字」。
    ///
    /// ### 为什么必须拆
    ///
    /// 之前整行画的是**完整相对路径**（<c>docs\sub\note.md</c>）。层级一深，用户看到的全是
    /// 一长串斜杠分隔的字符串，**分不清哪些是 root 下的文件、哪些是子目录里的文件**。
    /// 现在只画名字，层级用缩进表达（资源管理器同款）。
    ///
    /// ### 路径分隔符
    ///
    /// Host 给的是 Windows 风格相对路径（<c>\</c>）。但为了不依赖单个分隔符，
    /// 两种都认；末尾的 <c>\</c> 不算一层（目录条目不能因此多算一级）。
    /// </summary>
    /// <param name="path">相对路径。</param>
    /// <returns>层级（root 下直接子项 = 0）、名字、是否目录。</returns>
    public static (int Depth, string Name, bool IsDirectory) SplitPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return (0, string.Empty, false);
        }

        // 统一成 '/' 再拆：两种分隔符混用时（UNC / 跨平台测试数据）也能算对层级。
        var normalized = path.Replace('\\', '/');
        var isDirectory = normalized.EndsWith('/');
        var trimmed = normalized.Trim('/');

        if (trimmed.Length == 0)
        {
            return (0, path.Trim('/', '\\'), isDirectory);
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // 一段都没有（如「.」这种）当作 root 下的一项。
        if (segments.Length == 0)
        {
            return (0, path, isDirectory);
        }

        return (segments.Length - 1, segments[^1], isDirectory);
    }

    /// <summary>
    /// 把一条预览差异翻译成一行显示。
    ///
    /// <paramref name="excluded"/> 为 true 时**不改变**数据（大小/时间照实显示），
    /// 只在状态里加一句「已排除」：用户要能看见「这个文件为什么没同步」，
    /// 而不是它从列表里凭空消失。这也是「看得出哪些被排除了」的实现方式。
    /// </summary>
    public static Row Build(PreviewEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var direction = DirectionOf(entry.Category);
        var (depth, name, isDirectory) = SplitPath(entry.Path);

        return new Row(
            entry.Path,
            name,
            depth,
            isDirectory || entry.IsDirectory,
            SideText(entry.LengthA, entry.ModifiedA),
            SideText(entry.LengthB, entry.ModifiedB),
            ArrowOf(direction),
            StateTextOf(entry.Category),
            direction,
            entry.Category == PreviewCategory.Excluded);
    }

    /// <summary>
    /// 这一行的实际传输方向。
    ///
    /// ★ <c>Different</c>（两侧都有、内容不同）刻意**不**当成某个固定方向：
    /// 它到底往哪边走取决于任务的冲突策略（KeepBoth 会两边都留、以 A 为准会覆盖 B）。
    /// 在这里硬选一个方向就是在猜，而猜错的代价是用户以为文件会保持他想的那个版本。
    /// 所以标成「冲突」，把决定权留给人 / 留给 Host。
    /// </summary>
    public static PairDirection DirectionOf(PreviewCategory category) => category switch
    {
        PreviewCategory.OnlyOnA => PairDirection.AtoB,
        PreviewCategory.OnlyOnB => PairDirection.BtoA,
        PreviewCategory.Different => PairDirection.Conflict,
        PreviewCategory.Conflict => PairDirection.Conflict,
        _ => PairDirection.None,
    };

    /// <summary>中间的箭头符号。用纯 ASCII 箭头，避免字体缺字变成方块。</summary>
    public static string ArrowOf(PairDirection direction) => direction switch
    {
        PairDirection.AtoB => "-->",
        PairDirection.BtoA => "<--",
        PairDirection.Conflict => "<->",
        _ => "=",
    };

    /// <summary>
    /// 状态短标签。要短（列宽有限），但**不能靠颜色单独表达** ——
    /// 色盲用户和截图里都要能读出来。
    /// </summary>
    public static string StateTextOf(PreviewCategory category) => category switch
    {
        PreviewCategory.Same => "一致",
        PreviewCategory.OnlyOnA => "仅 A 有",
        PreviewCategory.OnlyOnB => "仅 B 有",
        PreviewCategory.Different => "两侧不同",
        PreviewCategory.Conflict => "冲突",
        PreviewCategory.Delete => "待删除",
        PreviewCategory.Attention => "需人工",
        PreviewCategory.Excluded => "已排除",
        _ => "-",
    };

    /// <summary>筛选下拉框的可选项，直接从枚举全量生成（不手抄，避免漏项）。</summary>
    public static IReadOnlyList<string> AllStateTexts { get; } =
        Enum.GetValues<PreviewCategory>()
            .Select(StateTextOf)
            .Where(static t => !string.Equals(t, "-", StringComparison.Ordinal))
            .ToArray();

    /// <summary>
    /// 一侧的「大小 · 时间」文字。那一侧不存在时返回一个明确的占位符，
    /// 而不是 0 字节 —— 「没有这个文件」和「有一个 0 字节的文件」是两件不同的事。
    /// </summary>
    public static string SideText(long length, DateTimeOffset? modified)
    {
        if (modified is null && length == 0)
        {
            return "—";
        }

        return SizeText(length) + "  " + TimeText(modified);
    }

    /// <summary>人类可读的大小（B / KB / MB / GB，一位小数）。</summary>
    public static string SizeText(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var unit = -1;

        do
        {
            value /= 1024;
            unit++;
        }
        while (value >= 1024 && unit < units.Length - 1);

        return value.ToString("0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>
    /// 时间的短格式（用户看的是「哪边更新」，不是精确到秒的时间戳）。
    ///
    /// **本地时间**：用户在自己机器上比较两个文件的新旧，看 UTC 会算错。
    /// 传进来的时间是 UTC，这里转成本地。
    /// </summary>
    public static string TimeText(DateTimeOffset? modified) =>
        modified is null
            ? "—"
            : modified.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// 每层缩进的宽度（96 DPI 像素基准；绘制时再按 DPI 放大）。
    ///
    /// 抽成常量是因为它同时被**绘制**（算文字左边界）和**测试**（断言层级差）用；
    /// 两处各写一份数字，就会出现「缩进看着有、但层级算错一行」的错位。
    /// </summary>
    public const int IndentPerLevelPx = 14;

    /// <summary>最大缩进层级：再深就封顶，否则深层文件会被挤到看不见。</summary>
    public const int MaxIndentLevel = 8;

    /// <summary>某一层的缩进宽度（96 DPI 基准）。</summary>
    /// <param name="depth">层级（root 下直接子项 = 0）。</param>
    /// <returns>像素宽度。</returns>
    public static int IndentFor(int depth) =>
        Math.Clamp(depth, 0, MaxIndentLevel) * IndentPerLevelPx;

    /// <summary>
    /// 这一行在名字前面要画的**树形前缀**：用 ConnectorLine 把层级画出来。
    ///
    /// 只靠空白缩进时，深层列表看起来像「无缘无故右移」；加一条竖线后
    /// 一眼能看出「这一项属于上面那个目录」。
    /// </summary>
    /// <param name="depth">层级。</param>
    /// <param name="isLastInFolder">是否是同级最后一项（决定角标形状）。</param>
    /// <returns>画在缩进里的前缀字符。</returns>
    public static string TreePrefix(int depth, bool isLastInFolder = false)
    {
        var level = Math.Clamp(depth, 0, MaxIndentLevel);

        // root 直下不加前缀：它们本来就是第一层，加了反而看不清「谁是根本」。
        if (level == 0)
        {
            return string.Empty;
        }

        // 只画一条竖线 + 角标，不堆满坑（避免中文半角混排把宽度算飞）。
        return new string(' ', (level - 1) * 2) + (isLastInFolder ? "└ " : "├ ");
    }

    /// <summary>
    /// 按筛选条件决定这一行要不要显示。
    ///
    /// ★ 空字符串 = 不筛（显示全部）。**不要**把「空筛选」实现成「筛出 0 条」——
    /// 那是刚打开窗口就一片空白的最常见来源。
    /// </summary>
    public static bool Matches(Row row, UiFileFilter? filter)
    {
        if (filter is null)
        {
            return true;
        }

        if (filter.ExcludedOnly && !row.IsExcluded)
        {
            return false;
        }

        if (filter.HideExcluded && row.IsExcluded)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(filter.Category)
            && !string.Equals(filter.Category, AllStates, StringComparison.Ordinal)
            && !string.Equals(filter.Category, CategoryKeyOf(row.StateText), StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrEmpty(filter.PathContains))
        {
            return true;
        }

        return row.Path.Contains(filter.PathContains, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>状态标签 → 稳定的筛选键（筛选下拉框里存的是这个，不是显示文字）。</summary>
    public static string CategoryKeyOf(string stateText)
    {
        var index = stateText.IndexOf(" · ", StringComparison.Ordinal);
        return index < 0 ? stateText : stateText[..index];
    }
}

/// <summary>
/// 主界面的筛选条件（对应界面上的「筛选框」控件，而不是靠按键循环）。
///
/// 做成可变的小对象是因为绘制时它就是「控件当前值」；纯函数 <see cref="UiFilePair.Matches"/>
/// 只读它，所以仍然可以在没有窗口的地方断言。
/// </summary>
public sealed class UiFileFilter
{
    /// <summary>只看某个状态（<c>null</c> = 全部状态）。</summary>
    public string? Category { get; set; }

    /// <summary>路径包含这段文字（空 = 不按路径筛）。</summary>
    public string PathContains { get; set; } = string.Empty;

    /// <summary>只看被排除的。</summary>
    public bool ExcludedOnly { get; set; }

    /// <summary>隐藏被排除的（默认开：主界面先看「真正要动的东西」）。</summary>
    public bool HideExcluded { get; set; }

    /// <summary>筛选下拉框的可选项（「全部」+ <see cref="UiFilePair.AllStateTexts"/>）。</summary>
    public static IReadOnlyList<string> CategoryOptions { get; } =
        [UiFilePair.AllStates, .. UiFilePair.AllStateTexts];

    /// <summary>当前是否有任何筛选生效（底栏据此显示「已筛选 N 项」）。</summary>
    public bool IsActive =>
        (!string.IsNullOrEmpty(Category) && !string.Equals(Category, UiFilePair.AllStates, StringComparison.Ordinal))
        || !string.IsNullOrEmpty(PathContains)
        || ExcludedOnly
        || HideExcluded;
}
