namespace FileSync.Ui;

/// <summary>
/// 客户区像素矩形（纯几何，不依赖 Win32 <c>RECT</c>）。
///
/// 按钮的「画」和「点」必须用同一个矩形 —— 否则会出现「看到的位置点不到」。
/// 所以几何全部放在纯函数里，绘制与命中测试共用同一份结果。
/// </summary>
/// <param name="Left">左边界（含）。</param>
/// <param name="Top">上边界（含）。</param>
/// <param name="Right">右边界（不含）。</param>
/// <param name="Bottom">下边界（不含）。</param>
public readonly record struct UiRect(int Left, int Top, int Right, int Bottom)
{
    /// <summary>宽（可能为 0）。</summary>
    public int Width => Math.Max(0, Right - Left);

    /// <summary>高（可能为 0）。</summary>
    public int Height => Math.Max(0, Bottom - Top);

    /// <summary>点是否落在矩形内（右/下边界不含）。</summary>
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>
/// 操作按钮（可点击）。现在统一落在**顶部工具条**（标题行下方），不再堆在界面底部；
/// 底部只留一行状态 / 错误提示。
///
/// <see cref="Description"/> 只显示在右侧「快捷键与操作说明」板块里，不在按钮上；
/// 条件允许时按钮可以同簇显示图标，但**不再把键名印在按钮上**（面上不出现键盘操作说明）。
/// </summary>
/// <param name="Action">点击后执行的动作（与键盘走同一个 <see cref="UiAction"/>）。</param>
/// <param name="Label">按钮文字。</param>
/// <param name="Description">这个操作做什么（显示在说明板块）。</param>
/// <param name="Shortcut">等价快捷键的显示文本（只显示在说明 / 快捷键板块）。</param>
/// <param name="Enabled">当前状态下是否可执行。</param>
/// <param name="Destructive">是否破坏性操作（危险色）。</param>
/// <param name="Primary">是否主操作（强调色）。</param>
public sealed record UiCommand(
    UiAction Action,
    string Label,
    string Description,
    string Shortcut,
    bool Enabled = true,
    bool Destructive = false,
    bool Primary = false);

/// <summary>
/// 按钮可用性依赖的当前状态（由窗口给出，纯数据 —— 让「禁用态」能离线断言）。
/// </summary>
/// <param name="HasSelection">当前是否选中了一条任务 / 字段。</param>
/// <param name="HasTaskId">配置是否已有任务 id（已保存过）。</param>
/// <param name="OnExcludeRule">选中的字段是不是一条排除规则。</param>
/// <param name="LogsShowCompleted">日志页当前是否在「完成项」模式。</param>
/// <param name="DrawerOpen">文件双列的详细配置抽屉是否展开。</param>
/// <param name="HideExcluded">文件双列是否正在隐藏已排除项。</param>
public readonly record struct UiCommandState(
    bool HasSelection = false,
    bool HasTaskId = false,
    bool OnExcludeRule = false,
    bool LogsShowCompleted = false,
    bool DrawerOpen = false,
    bool HideExcluded = false);

/// <summary>一个按钮的落位（矩形 + 命令）。</summary>
/// <param name="Rect">客户区像素矩形。</param>
/// <param name="Command">命令。</param>
public readonly record struct UiCommandPlacement(UiRect Rect, UiCommand Command);

/// <summary>
/// 操作按钮的**目录 + 布局 + 命中**（纯函数，无 Win32）。
///
/// ### 为什么放在纯逻辑里
///
/// <list type="number">
/// <item>布局是「给定顶部工具条矩形算出每个按钮的矩形」，和 <see cref="UiLayout"/> 一样可穷举测试
/// （极小窗口、高 DPI 溢出、禁用态）；</item>
/// <item>绘制和命中都调 <see cref="Place"/>，不会出现两份几何各自漂移。</item>
/// </list>
///
/// ### 溢出规则
///
/// <c>返回</c>（Esc）与<c>帮助</c>（F1）**钉在右侧**，其余按钮从左往右排，
/// 排不下就停（后面的低优先级按钮不显示）—— 保证小窗口下仍然找得到返回与帮助。
/// </summary>
public static class UiCommandBar
{
    /// <summary>按钮高度（DPI 96）。</summary>
    public const int ButtonHeightPx = 28;

    /// <summary>按钮左右内边距（DPI 96）。</summary>
    public const int ButtonPaddingPx = 10;

    /// <summary>按钮间距（DPI 96）。</summary>
    public const int ButtonGapPx = 6;

    /// <summary>底栏左右边距（DPI 96）。</summary>
    public const int InsetPx = 12;

    /// <summary>文字宽度估算的单位宽（DPI 96）：半角 1 单位 ≈ 7px，全角 2 单位。</summary>
    public const int UnitWidthPx = 7;

    /// <summary>某画面的按钮目录（顺序 = 从左往右的优先级；返回 / 帮助会被钉到右侧）。</summary>
    /// <param name="screen">当前画面。</param>
    /// <param name="state">当前状态（决定禁用态与动态标签）。</param>
    public static IReadOnlyList<UiCommand> For(UiScreen screen, UiCommandState state) => screen switch
    {
        UiScreen.TaskList =>
        [
            new(UiAction.Confirm, "打开", "打开选中任务的文件双列对比画面，逐条看两侧差异。", "Enter", Enabled: state.HasSelection),
            new(UiAction.SyncNow, "立即同步", "马上对这选中的任务跑一轮真实同步：先只读预览算出差异，再按当前策略执行（会写文件）。", "Ctrl+Enter", Enabled: state.HasSelection, Primary: true),
            new(UiAction.NewTask, "新建", "新建任务：选择 A / B 两个目录即可，任务名自动生成，其余用默认值。", "N"),
            new(UiAction.OpenConfig, "编辑配置", "打开选中任务的配置详情，逐字段编辑（校验在 Host）。", "E", Enabled: state.HasSelection),
            new(UiAction.OpenLogs, "日志", "查看选中任务的日志文件与最近完成项。", "L", Enabled: state.HasSelection),
            new(UiAction.DeleteTask, "删除", "删除选中任务配置（只删配置，不删同步目录与状态数据），需二次确认。", "D", Enabled: state.HasSelection, Destructive: true),
            new(UiAction.Refresh, "刷新", "重新向 Host 取当前页数据。", "F5"),
            new(UiAction.Help, "帮助", "打开全部画面的快捷键与操作说明。", "F1"),
        ],

        UiScreen.ConfigDetail =>
        [
            new(UiAction.SaveConfig, "保存", "保存当前配置：由 Host 校验后写入，并把回读结果覆盖草稿。", "S", Primary: true),
            new(UiAction.Confirm, "编辑/切换", "编辑当前选中的字段：A/B 端目录打开文件夹选择框，文本打开输入框，枚举与开关切换取值（点该行同效）。", "Enter"),
            new(UiAction.AddRule, "新增规则", "新增一条排除规则（相对路径通配）。", "A"),
            new(UiAction.RemoveRule, "删除规则", "删除选中的排除规则。", "Delete", Enabled: state.OnExcludeRule, Destructive: true),
            new(UiAction.OpenLogs, "日志", "查看该任务的日志与完成项（需先保存配置）。", "L", Enabled: state.HasTaskId),
            new(UiAction.Refresh, "刷新", "从 Host 重新读取配置（有未保存修改时拒绝）。", "F5"),
            new(UiAction.Escape, "返回", "返回任务列表；有未保存修改时先二次确认。", "Esc"),
            new(UiAction.Help, "帮助", "打开全部画面的快捷键与操作说明。", "F1"),
        ],

        UiScreen.LogView =>
        [
            new(UiAction.ToggleCompleted, state.LogsShowCompleted ? "查看日志" : "查看完成项", state.LogsShowCompleted ? "切回日志文件列表与日志尾部。" : "查看最近完成的操作记录（只读）。", "C"),
            new(UiAction.Refresh, "刷新", "重新读取日志文件列表 / 日志尾部 / 完成项。", "F5"),
            new(UiAction.Escape, "返回", "返回上一层画面。", "Esc"),
            new(UiAction.Help, "帮助", "打开全部画面的快捷键与操作说明。", "F1"),
        ],

        UiScreen.FilePair =>
        [
            // 类别 / 筛选 / 详细配置 已由文件双列工具条上的控件直接承担（不重复摆按钮）。
            new(UiAction.SyncNow, "立即同步", "按当前差异执行一轮真实同步（会写文件）。", "Ctrl+Enter", Enabled: state.HasSelection, Primary: true),
            new(UiAction.ToggleHideExcluded, state.HideExcluded ? "显示已排除" : "隐藏已排除", "切换是否隐藏被排除规则跳过的文件。", "Space"),
            new(UiAction.Refresh, "重新分析", "重新发起只读预览，分析两侧差异。", "F5"),
            new(UiAction.Escape, "返回", "返回任务列表；抽屉展开时先收起抽屉。", "Esc"),
            new(UiAction.Help, "帮助", "打开全部画面的快捷键与操作说明。", "F1"),
        ],

        _ => [],
    };

    /// <summary>按动作找一个命令（说明板块据此显示「当前操作」）。</summary>
    /// <param name="screen">当前画面。</param>
    /// <param name="state">当前状态。</param>
    /// <param name="action">动作。</param>
    public static UiCommand? Find(UiScreen screen, UiCommandState state, UiAction action)
    {
        foreach (var command in For(screen, state))
        {
            if (command.Action == action)
            {
                return command;
            }
        }

        return null;
    }

    /// <summary>
    /// 把命令排进给定的工具条矩形（按钮垂直居中）。返回的矩形保证都在矩形内、互不重叠。
    /// </summary>
    /// <param name="commands">命令目录（<see cref="For"/> 的结果）。</param>
    /// <param name="bar">按钮所在矩形（窗口里传 <see cref="UiLayout.CommandBarArea"/>）。</param>
    /// <param name="rowHeight">正文行高（DPI 缩放后）。</param>
    /// <param name="dpi">窗口 DPI（绝对值，96 = 100%）。</param>
    public static IReadOnlyList<UiCommandPlacement> Place(
        IReadOnlyList<UiCommand> commands,
        UiRect bar,
        int rowHeight,
        int dpi)
    {
        ArgumentNullException.ThrowIfNull(commands);

        var scale = Math.Max(96, dpi) / 96.0;
        var padX = Math.Max(4, (int)Math.Round(ButtonPaddingPx * scale));
        var gap = Math.Max(2, (int)Math.Round(ButtonGapPx * scale));
        var inset = Math.Max(4, (int)Math.Round(InsetPx * scale));

        var verticalPad = Math.Max(2, (int)Math.Round(2 * scale));
        var height = Math.Min(
            Math.Max(12, (int)Math.Round(ButtonHeightPx * scale)),
            Math.Max(0, bar.Height - (2 * verticalPad)));

        var placements = new List<UiCommandPlacement>(commands.Count);

        if (height < 8 || bar.Width <= inset * 2 || bar.Height <= 0)
        {
            return placements;
        }

        var top = bar.Top + Math.Max(0, (bar.Height - height) / 2);

        // 1) 钉在右侧的按钮：帮助最右，返回在它左边。从后往前摆。
        var cursor = bar.Right - inset;

        for (var i = commands.Count - 1; i >= 0; i--)
        {
            var command = commands[i];

            if (!IsPinned(command))
            {
                continue;
            }

            var width = Measure(command.Label, scale, padX);

            if (cursor - width < bar.Left + inset)
            {
                continue;
            }

            placements.Add(new UiCommandPlacement(
                new UiRect(cursor - width, top, cursor, top + height),
                command));

            cursor -= width + gap;
        }

        var limit = cursor;

        // 2) 其余按钮从左往右排，排不下就停。
        var x = bar.Left + inset;

        foreach (var command in commands)
        {
            if (IsPinned(command))
            {
                continue;
            }

            var width = Measure(command.Label, scale, padX);

            if (x + width > limit)
            {
                break;
            }

            placements.Add(new UiCommandPlacement(
                new UiRect(x, top, x + width, top + height),
                command));

            x += width + gap;
        }

        return placements;
    }

    /// <summary>命中测试：返回点中的可点按钮（没有则 null）。禁用按钮不响应点击。</summary>
    /// <param name="placements"><see cref="Place"/> 的结果。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static UiCommand? Hit(IReadOnlyList<UiCommandPlacement> placements, int x, int y)
    {
        var command = HitAny(placements, x, y);

        return command is { Enabled: true } ? command : null;
    }

    /// <summary>
    /// 命中测试（含禁用按钮）：点灰掉的按钮也知道点的是哪一个 ——
    /// 不执行动作，只把说明显示到右侧板块（否则「点不动又不知道为什么」）。
    /// </summary>
    /// <param name="placements"><see cref="Place"/> 的结果。</param>
    /// <param name="x">客户区 x。</param>
    /// <param name="y">客户区 y。</param>
    public static UiCommand? HitAny(IReadOnlyList<UiCommandPlacement> placements, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(placements);

        foreach (var placement in placements)
        {
            if (placement.Rect.Contains(x, y))
            {
                return placement.Command;
            }
        }

        return null;
    }

    /// <summary>
    /// 这个按钮是不是「当前操作」（焦点环高亮 / 说明板块）。
    ///
    /// 要求同一画面 + 同一动作 + 同一标签：
    /// 动态标签（「日志」↔「完成项」）或收起抽屉后标签一变就不应再亮；
    /// 两个画面都有 Esc（返回 / 退出）也不能串到别的画面。
    ///
    /// ★ 这个函数**只回答「最近一次操作是不是它」**，不回答「现在焦点在不在它身上」。
    /// 高亮需要两者同时成立：调用方（<c>Win32Window.DrawCommandButton</c>）还要看
    /// 动作栏是否真的持有焦点。只看本函数会让「点过的按钮」永远亮着（现场反馈的橙黄色底色）。
    /// </summary>
    /// <param name="screen">当前画面。</param>
    /// <param name="command">待判断的按钮。</param>
    /// <param name="lastScreen">最近一次操作发生于哪个画面（未操作过则为 null）。</param>
    /// <param name="last">最近一次操作的命令。</param>
    public static bool IsCurrent(UiScreen screen, UiCommand command, UiScreen? lastScreen, UiCommand? last)
    {
        ArgumentNullException.ThrowIfNull(command);

        return last is not null
            && lastScreen == screen
            && command.Action == last.Action
            && string.Equals(command.Label, last.Label, StringComparison.Ordinal);
    }

    private static bool IsPinned(UiCommand command) =>
        command.Action is UiAction.Escape or UiAction.Help;

    private static int Measure(string text, double scale, int padX) =>
        (2 * padX) + (int)Math.Round(UiShortcuts.EstimateUnits(text) * UnitWidthPx * scale);
}

/// <summary>一条快捷键说明（键 + 这个键做什么）。</summary>
/// <param name="Key">键的显示文本（如 <c>↑ / ↓</c>、<c>F5</c>）。</param>
/// <param name="Description">这个键做什么。</param>
public sealed record UiShortcut(string Key, string Description);

/// <summary>
/// 快捷键目录：右侧「快捷键与操作说明」板块与帮助浮层的内容源（纯数据）。
///
/// 键位本身由 <see cref="UiKeyMap"/> 翻译；这里只负责「怎么讲清楚」。
/// </summary>
public static class UiShortcuts
{
    /// <summary>某个画面可用的快捷键。</summary>
    /// <param name="screen">画面。</param>
    public static IReadOnlyList<UiShortcut> For(UiScreen screen) => screen switch
    {
        UiScreen.TaskList =>
        [
            new("↑ / ↓", "选择任务"),
            new("PgUp / PgDn", "翻页"),
            new("Home / End", "跳到首行 / 末行"),
            new("Tab / Shift+Tab", "切换焦点区"),
            new("Enter", "打开选中任务的文件双列对比（双击同效）"),
            new("Ctrl+Enter", "立即同步选中任务（先预览再执行，会写文件）"),
            new("E", "编辑选中任务的配置"),
            new("N", "新建任务（选择两个目录，任务名自动生成）"),
            new("D", "删除选中任务配置"),
            new("L", "查看日志与完成项"),
            new("F5", "刷新当前页"),
            new("F1", "打开 / 关闭帮助"),
            new("Esc", "退出程序"),
        ],

        UiScreen.ConfigDetail =>
        [
            new("↑ / ↓", "选择字段"),
            new("PgUp / PgDn", "翻页"),
            new("Home / End", "跳到首行 / 末行"),
            new("Enter", "编辑 / 切换当前字段（A/B 端目录打开文件夹选择框；点该行同效）"),
            new("A", "新增排除规则"),
            new("Delete", "删除选中的排除规则"),
            new("S", "保存配置（Host 校验）"),
            new("L", "查看日志与完成项"),
            new("F5", "重新读取配置"),
            new("F1", "打开 / 关闭帮助"),
            new("Esc", "返回任务列表"),
        ],

        UiScreen.LogView =>
        [
            new("↑ / ↓", "选日志文件 / 滚动完成项"),
            new("PgUp / PgDn", "滚动一页"),
            new("Home / End", "跳到顶部 / 底部"),
            new("C", "在日志与完成项之间切换（点顶部标签同效）"),
            new("F5", "刷新"),
            new("F1", "打开 / 关闭帮助"),
            new("Esc", "返回上一层"),
        ],

        UiScreen.FilePair =>
        [
            new("↑ / ↓", "选择文件"),
            new("PgUp / PgDn", "翻页"),
            new("Home / End", "跳到首行 / 末行"),
            new("Tab", "展开 / 收起详细配置"),
            new("← / →", "切换筛选类别"),
            new("F", "输入路径筛选"),
            new("Space", "切换「隐藏已排除」"),
            new("Ctrl+Enter", "立即按当前差异执行同步（会写文件）"),
            new("抽屉内 ↑ / ↓", "选抽屉里的行"),
            new("抽屉内 ← / →", "并发数 −/+、切换冲突策略"),
            new("抽屉内 Enter", "输入并发数 / 切换策略 / 编辑或新增规则"),
            new("抽屉内 Delete", "删除当前排除规则"),
            new("抽屉内 A", "新增排除规则"),
            new("F5", "重新分析差异"),
            new("F1", "打开 / 关闭帮助"),
            new("Esc", "返回任务列表 / 收起抽屉"),
        ],

        _ => [],
    };

    /// <summary>确认层与输入层的快捷键说明（帮助浮层用）。</summary>
    public static IReadOnlyList<UiShortcut> Overlay =>
    [
        new("Y", "确认层：确认执行"),
        new("N / Esc", "确认层：取消"),
        new("↑ / ↓", "新建任务框：选择字段"),
        new("Enter", "新建任务框：浏览选中目录 / 在「创建」上确认；输入框：提交"),
        new("Esc", "输入框 / 帮助 / 新建任务框：取消 / 关闭"),
        new("← / →", "输入框：移动光标"),
    ];

    /// <summary>画面中文名（板块标题用）。</summary>
    /// <param name="screen">画面。</param>
    public static string ScreenName(UiScreen screen) => screen switch
    {
        UiScreen.TaskList => "任务列表",
        UiScreen.ConfigDetail => "配置详情",
        UiScreen.LogView => "日志与完成项",
        UiScreen.FilePair => "文件双列对比",
        _ => screen.ToString(),
    };

    /// <summary>
    /// 按列数把说明切成多行（纯函数）。
    ///
    /// 优先在标点 / 空格后断行，并避免下一行以句号、右括号等收尾标点开头 ——
    /// 老实现按固定字符数硬切，真机上出现「。单独一行」「把「保存」拆成两行」。
    /// </summary>
    /// <param name="text">说明文本。</param>
    /// <param name="columns">每行最多几个字符（至少 4）。</param>
    public static IEnumerable<string> Wrap(string text, int columns)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
        {
            yield break;
        }

        var size = Math.Max(4, columns);
        var start = 0;

        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + size);

            if (end < text.Length)
            {
                if (IsClosingPunctuation(text[end]) && end - start > 1)
                {
                    // 避免把收尾标点甩到下一行行首：把上一行最后一个字一起带下去。
                    end--;
                }
                else
                {
                    // 在最后一段里找最近的标点 / 空格断点。
                    var breakAt = -1;

                    for (var i = end; i > start + 1; i--)
                    {
                        if (IsBreakAfter(text[i - 1]))
                        {
                            breakAt = i;
                            break;
                        }
                    }

                    if (breakAt > start)
                    {
                        end = breakAt;
                    }
                }
            }

            yield return text.Substring(start, end - start);
            start = end;
        }
    }

    /// <summary>
    /// 按**显示宽度单位**把说明切成多行（纯函数）。
    ///
    /// 中文字符占 2 个单位、ASCII 占 1 个单位；与 <see cref="EstimateUnits"/> 同一口径。
    /// 确认框 / 右侧说明板按实际像素宽度换算成单位后调用，避免固定字符数在
    /// 中英混排时算得过宽导致 <c>DT_END_ELLIPSIS</c> 把句子截断。
    /// </summary>
    /// <param name="text">说明文本。</param>
    /// <param name="maxUnits">每行最多多少个宽度单位（至少 4）。</param>
    public static IEnumerable<string> WrapByUnits(string text, int maxUnits)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
        {
            yield break;
        }

        var limit = Math.Max(4, maxUnits);
        var start = 0;

        while (start < text.Length)
        {
            var units = 0;
            var end = start;
            var lastBreak = -1;

            while (end < text.Length)
            {
                var next = UnitOf(text[end]);

                if (units + next > limit)
                {
                    break;
                }

                units += next;
                end++;

                if (IsBreakAfter(text[end - 1]))
                {
                    lastBreak = end;
                }
            }

            if (end == start)
            {
                // 单个字符就超过上限（理论上不会发生，limit ≥ 4）：至少前进一个字符。
                end++;
            }
            else if (end < text.Length)
            {
                if (IsClosingPunctuation(text[end]) && end - start > 1)
                {
                    end--;
                }
                else if (lastBreak > start + 1)
                {
                    end = lastBreak;
                }
            }

            yield return text.Substring(start, end - start);
            start = end;
        }
    }

    /// <summary>
    /// 文字宽度估算：全角 / CJK / 箭头记 2 个单位，其余记 1 个单位。
    /// 只用于按钮宽度估算（绘制时仍用 <c>DT_END_ELLIPSIS</c> 兜底）。
    /// </summary>
    /// <param name="text">文本。</param>
    public static int EstimateUnits(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var units = 0;

        foreach (var ch in text)
        {
            units += UnitOf(ch);
        }

        return units;
    }

    private static int UnitOf(char ch) =>
        ch >= 0x2E80 || (ch >= 0x2190 && ch <= 0x21FF) ? 2 : 1;

    private static bool IsBreakAfter(char ch) =>
        ch is ' ' or '-' or '/' or '，' or '。' or '；' or '：' or '、' or '！' or '？' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}';

    private static bool IsClosingPunctuation(char ch) =>
        ch is '，' or '。' or '；' or '：' or '、' or '！' or '？' or '）' or '」' or '』' or '】' or '》' or '”' or '’'
            or ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}';
}

/// <summary>
/// 浮层（确认 / 输入 / 帮助）的几何：区域 + 按钮。
///
/// 绘制与命中都调这里 —— 浮层按钮和底栏按钮一样，不能有「画一套、点另一套」。
/// </summary>
public static class UiOverlays
{
    /// <summary>确认浮层的最大宽（DPI 96）。</summary>
    public const int ConfirmMaxWidthPx = 520;

    /// <summary>确认浮层的最大高（DPI 96）。</summary>
    public const int ConfirmMaxHeightPx = 240;

    /// <summary>输入浮层的最大宽（DPI 96）。</summary>
    public const int InputMaxWidthPx = 560;

    /// <summary>输入浮层的最大高（DPI 96）。</summary>
    public const int InputMaxHeightPx = 170;

    /// <summary>
    /// 帮助浮层的最大宽（DPI 96）。
    ///
    /// ★ 足够宽以放下两列（本画面快捷键 + 浮层快捷键）：帮助浮层与右侧说明板块
    /// 用同一份 <see cref="UiShortcuts"/> 内容源，浮层要把两段都显示全。
    /// </summary>
    public const int HelpMaxWidthPx = 760;

    /// <summary>帮助浮层的最大高（DPI 96）：标题 + 当前操作 + 两列快捷键目录。</summary>
    public const int HelpMaxHeightPx = 480;

    /// <summary>确认层矩形（居中偏上）。</summary>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="clientHeight">客户区高。</param>
    public static UiRect ConfirmArea(int clientWidth, int clientHeight)
    {
        var width = Math.Max(1, Math.Min(clientWidth - 40, ConfirmMaxWidthPx));
        var height = Math.Max(1, Math.Min(clientHeight - 40, ConfirmMaxHeightPx));
        var left = Math.Max(0, (clientWidth - width) / 2);
        var top = Math.Max(0, ((clientHeight - height) / 2) - 20);

        return new UiRect(left, top, left + width, top + height);
    }

    /// <summary>输入层矩形（底部居中）。</summary>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="clientHeight">客户区高。</param>
    public static UiRect InputArea(int clientWidth, int clientHeight)
    {
        var width = Math.Max(1, Math.Min(clientWidth - 40, InputMaxWidthPx));
        var height = Math.Max(1, Math.Min(clientHeight - 40, InputMaxHeightPx));
        var left = Math.Max(0, (clientWidth - width) / 2);
        var top = Math.Max(0, clientHeight - height - 24);

        return new UiRect(left, top, left + width, top + height);
    }

    /// <summary>帮助层矩形（居中偏上）。</summary>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="clientHeight">客户区高。</param>
    public static UiRect HelpArea(int clientWidth, int clientHeight)
    {
        var width = Math.Max(1, Math.Min(clientWidth - 40, HelpMaxWidthPx));
        var height = Math.Max(1, Math.Min(clientHeight - 40, HelpMaxHeightPx));
        var left = Math.Max(0, (clientWidth - width) / 2);
        var top = Math.Max(0, ((clientHeight - height) / 2) - 20);

        return new UiRect(left, top, left + width, top + height);
    }

    /// <summary>确认层的两个按钮：主（确认）在左，次（取消）在右。</summary>
    /// <param name="area">浮层矩形。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static (UiRect Primary, UiRect Secondary) ConfirmButtons(UiRect area, int dpi) =>
        PairButtons(area, dpi, "确认", "取消");

    /// <summary>输入层的两个按钮：确定在左，取消在右。</summary>
    /// <param name="area">浮层矩形。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static (UiRect Primary, UiRect Secondary) InputButtons(UiRect area, int dpi) =>
        PairButtons(area, dpi, "确定", "取消");

    /// <summary>新建任务对话框的两个按钮：创建在左，取消在右。</summary>
    /// <param name="area">对话框矩形。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static (UiRect Primary, UiRect Secondary) NewTaskButtons(UiRect area, int dpi) =>
        PairButtons(area, dpi, "创建", "取消");

    /// <summary>帮助层的「关闭」按钮（右下角）。</summary>
    /// <param name="area">浮层矩形。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static UiRect HelpCloseButton(UiRect area, int dpi) => BottomRightButton(area, dpi, "关闭");

    /// <summary>只读提示浮层的最大宽（DPI 96）。</summary>
    public const int ReadOnlyMaxWidthPx = 760;

    /// <summary>只读提示浮层的最大高（DPI 96）。</summary>
    public const int ReadOnlyMaxHeightPx = 480;

    /// <summary>只读提示浮层矩形（居中偏上，与帮助层同一套位置规则）。</summary>
    /// <param name="clientWidth">客户区宽。</param>
    /// <param name="clientHeight">客户区高。</param>
    public static UiRect ReadOnlyArea(int clientWidth, int clientHeight)
    {
        var width = Math.Max(1, Math.Min(clientWidth - 40, ReadOnlyMaxWidthPx));
        var height = Math.Max(1, Math.Min(clientHeight - 40, ReadOnlyMaxHeightPx));
        var left = Math.Max(0, (clientWidth - width) / 2);
        var top = Math.Max(0, ((clientHeight - height) / 2) - 20);

        return new UiRect(left, top, left + width, top + height);
    }

    /// <summary>只读提示浮层的「关闭」按钮（右下角）。</summary>
    /// <param name="area">浮层矩形。</param>
    /// <param name="dpi">窗口 DPI。</param>
    public static UiRect ReadOnlyCloseButton(UiRect area, int dpi) => BottomRightButton(area, dpi, "关闭");

    private static UiRect BottomRightButton(UiRect area, int dpi, string label)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var padX = Math.Max(4, (int)Math.Round(UiCommandBar.ButtonPaddingPx * scale));
        var pad = Math.Max(4, (int)Math.Round(12 * scale));
        var height = Math.Max(12, (int)Math.Round(UiCommandBar.ButtonHeightPx * scale));
        var width = (2 * padX) + (int)Math.Round(UiShortcuts.EstimateUnits(label) * UiCommandBar.UnitWidthPx * scale);

        var bottom = Math.Max(area.Top + height, area.Bottom - pad);
        var top = Math.Max(area.Top, bottom - height);
        var right = Math.Max(area.Left + width, area.Right - pad);

        return new UiRect(right - width, top, right, top + (bottom - top));
    }

    private static (UiRect Primary, UiRect Secondary) PairButtons(UiRect area, int dpi, string primaryLabel, string secondaryLabel)
    {
        var scale = Math.Max(96, dpi) / 96.0;
        var padX = Math.Max(4, (int)Math.Round(UiCommandBar.ButtonPaddingPx * scale));
        var pad = Math.Max(4, (int)Math.Round(12 * scale));
        var gap = Math.Max(2, (int)Math.Round(UiCommandBar.ButtonGapPx * scale));
        var height = Math.Max(12, (int)Math.Round(UiCommandBar.ButtonHeightPx * scale));

        var secondaryWidth = (2 * padX) + (int)Math.Round(UiShortcuts.EstimateUnits(secondaryLabel) * UiCommandBar.UnitWidthPx * scale);
        var primaryWidth = (2 * padX) + (int)Math.Round(UiShortcuts.EstimateUnits(primaryLabel) * UiCommandBar.UnitWidthPx * scale);

        var bottom = Math.Max(area.Top + height, area.Bottom - pad);
        var top = Math.Max(area.Top, bottom - height);
        var secondaryRight = Math.Max(area.Left + secondaryWidth, area.Right - pad);
        var secondary = new UiRect(secondaryRight - secondaryWidth, top, secondaryRight, top + (bottom - top));
        var primaryRight = Math.Max(area.Left + primaryWidth, secondary.Left - gap);
        var primary = new UiRect(primaryRight - primaryWidth, top, primaryRight, top + (bottom - top));

        return (primary, secondary);
    }
}
