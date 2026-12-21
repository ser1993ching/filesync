using System.Globalization;

using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>任务列表的列。</summary>
public enum UiTaskColumn
{
    /// <summary>A 端同步目录（users 要求与 B 拆成两列）。</summary>
    RootA = 0,

    /// <summary>B 端同步目录。</summary>
    RootB,

    /// <summary>同步方向。</summary>
    Direction,

    /// <summary>A / B 两侧的可达性（取决于最近一轮同步观察到的结果）。</summary>
    Reachable,

    /// <summary>运行状态。</summary>
    State,

    /// <summary>自动同步（开/关 + 是否真的在跑）。</summary>
    AutoSync,

    /// <summary>待处理冲突数。</summary>
    Conflicts,

    /// <summary>待恢复项数。</summary>
    Recovery,

    /// <summary>上次完整扫描时间。</summary>
    Scanned,
}

/// <summary>一列在列表区里的位置（相对列表区左边界）。</summary>
/// <param name="Column">列种类。</param>
/// <param name="Left">列左边界（相对列表区左边界；绘制时先 <see cref="UiTaskColumns.Shift"/> 到客户区坐标）。</param>
/// <param name="Right">列右边界（相对列表区左边界）。</param>
/// <param name="RightAligned">内容是否右对齐（数字列右对齐才好扫读）。</param>
public readonly record struct UiTaskColumnSpec(
    UiTaskColumn Column,
    int Left,
    int Right,
    bool RightAligned);

/// <summary>
/// 任务列表的**列布局**（纯函数，无 Win32）。
///
/// ### 为什么要有这个
///
/// 之前一行任务是这么画的：
/// <code>
/// ui-check-task   [双向]   空闲   冲突 0   恢复 0
/// </code>
/// —— 用三个空格拼出来的<b>散文串</b>。列不对齐、不能扫读、超长就糊成一团。
///
/// 专业做法是**真表格**：固定列、固定列宽、数字右对齐、表头固定在顶部。
/// 但列宽必须随窗口宽度与 DPI 变化，所以单独抽成纯函数：
/// 这样「窄窗口下先丢哪一列」这类规则可以<b>离线穷举断言</b>，
/// 不用起窗口、不用截图。
/// </summary>
public sealed record UiTaskColumns(IReadOnlyList<UiTaskColumnSpec> Specs)
{
    /// <summary>方向列宽（96 DPI 基准）。要放得下「双向」/「A→B」。</summary>
    public const int DirectionWidthPx = 48;

    /// <summary>状态列宽（96 DPI 基准）。要放得下「● 恢复中」三个字。</summary>
    public const int StateWidthPx = 68;

    /// <summary>
    /// 数字列宽（96 DPI 基准，冲突 / 恢复共用）。
    ///
    /// ★ 这两列只会出现小整数（实测长期是 0~3 位数），42px 里有一大半是留给表头两个汉字的。
    /// 用户要求「有效控制状态/冲突/恢复/上次扫描的宽度，让 A/B 拓宽」，所以收到 36。
    /// 真出现 4 位以上会走 <c>DT_END_ELLIPSIS</c>，不会把邻列挤歪。
    /// </summary>
    public const int NumericWidthPx = 36;

    /// <summary>
    /// 可达性列宽（96 DPI 基准）。
    ///
    /// 要放得下最长的「A✓ B✗」（约 6 个半角单元）与表头「可达」2 个汉字。
    /// </summary>
    public const int ReachableWidthPx = 58;

    /// <summary>
    /// 自动同步列宽（96 DPI 基准）。
    ///
    /// 最长的取值是「开·停」/「开·限」（3 个字符 + 1 个间隔点），
    /// 表头「自动同步」4 个字比数据宽，所以约束来自表头 —— 按 9pt UI 字体的
    /// 半角 7px / 全角 14px 估，4 个汉字约 56px，留一点余量取 60
    /// （再窄表头会被 DT_END_ELLIPSIS 砍成「自动…」）。
    /// </summary>
    public const int AutoSyncWidthPx = 60;

    /// <summary>
    /// 上次扫描列宽（96 DPI 基准）。要放得下「12-18 13:20」（11 个半角字符）。
    ///
    /// 表头「上次扫描」比这个窄，数据才是列宽的约束；92 是 11 字符在 9pt UI 字体下的实测下限。
    /// </summary>
    public const int ScannedWidthPx = 92;

    /// <summary>
    /// 目录列（<see cref="UiTaskColumn.RootA"/> / <see cref="UiTaskColumn.RootB"/>）的最小宽度。
    ///
    /// ★ 用户要求路径「尽量不截断」，所以目录列吃**全部剩余宽度**（各占一半），
    /// 不做「固定窄列 + 省略号」那一套；只有窗口真窄到放不下时才按 <see cref="DropOrder"/> 让它们先走。
    /// </summary>
    public const int RootMinWidthPx = 160;

    /// <summary>列表区左右内边距（96 DPI 基准）。</summary>
    public const int PaddingPx = 10;

    /// <summary>列与列之间的间隔（96 DPI 基准）。</summary>
    public const int GapPx = 8;

    /// <summary>
    /// 窄到放不下时，**按这个顺序丢列**（先丢最不重要的）。
    ///
    /// ★ 目录列排在最后两位：用户明确要「尽量不截断路径」，所以宁可先丢状态 / 方向，
    ///   也不先丢路径；真窄到没救才砍目录列（先砍 B，再砍 A —— A 是主端）。
    /// </summary>
    private static readonly UiTaskColumn[] DropOrder =
    [
        UiTaskColumn.Scanned,
        UiTaskColumn.AutoSync,
        UiTaskColumn.Recovery,
        UiTaskColumn.Conflicts,
        UiTaskColumn.State,
        UiTaskColumn.Direction,

        // 可达性排在目录列**之前**丢：NAS 掉线时整列都在喊，比路径全一点更要紧。
        // 但也不能永不丢 —— 240px 这种极窄窗口下把它留着会把目录列挤没。
        UiTaskColumn.Reachable,
        UiTaskColumn.RootB,
        UiTaskColumn.RootA,
    ];

    /// <summary>有固定宽度的列（从宽到窄时按这些宽度扣）。目录列吃剩余宽度，不在这里。</summary>
    private static readonly UiTaskColumn[] FixedColumns =
    [
        UiTaskColumn.Direction,
        UiTaskColumn.Reachable,
        UiTaskColumn.State,
        UiTaskColumn.AutoSync,
        UiTaskColumn.Conflicts,
        UiTaskColumn.Recovery,
        UiTaskColumn.Scanned,
    ];

    /// <summary>标题顺序（也是绘制顺序）。</summary>
    private static readonly UiTaskColumn[] ColumnOrder =
    [
        UiTaskColumn.RootA,
        UiTaskColumn.RootB,
        UiTaskColumn.Direction,
        UiTaskColumn.Reachable,
        UiTaskColumn.State,
        UiTaskColumn.AutoSync,
        UiTaskColumn.Conflicts,
        UiTaskColumn.Recovery,
        UiTaskColumn.Scanned,
    ];

    /// <summary>列宽（96 DPI 基准）。目录列吃剩余宽度，这里返回 0。</summary>
    private static int WidthOf(UiTaskColumn column) => column switch
    {
        UiTaskColumn.Direction => DirectionWidthPx,
        UiTaskColumn.Reachable => ReachableWidthPx,
        UiTaskColumn.State => StateWidthPx,
        UiTaskColumn.AutoSync => AutoSyncWidthPx,
        UiTaskColumn.Conflicts => NumericWidthPx,
        UiTaskColumn.Recovery => NumericWidthPx,
        UiTaskColumn.Scanned => ScannedWidthPx,
        _ => 0,
    };

    /// <summary>
    /// 按可用宽度算列布局。
    /// </summary>
    /// <param name="availableWidth">列表区可用宽度（客户区像素，已扣内边距更稳）。</param>
    /// <param name="scalePercent">DPI 缩放百分比（100 = 96 DPI）。</param>
    /// <returns>列布局。</returns>
    public static UiTaskColumns Compute(int availableWidth, int scalePercent = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableWidth);
        ArgumentOutOfRangeException.ThrowIfLessThan(scalePercent, 100);

        var scale = scalePercent / 100.0;

        int Scaled(int px) => (int)Math.Round(px * scale);

        var dropped = new HashSet<UiTaskColumn>();

        while (true)
        {
            var remainder = RemainderAfterFixed(availableWidth, dropped, Scaled);
            var hasRootA = !dropped.Contains(UiTaskColumn.RootA);
            var hasRootB = !dropped.Contains(UiTaskColumn.RootB);

            var rootWidth = SplitRemainder(remainder, hasRootA, hasRootB);

            var rootOk = !hasRootA || rootWidth >= Scaled(RootMinWidthPx);

            if (rootOk)
            {
                return Build(availableWidth, dropped, Scaled);
            }

            // ★ 已经不能再丢了（DropOrder 用完）就停 —— 否则 dropped.Count 会越界，
            //   最后连目录列都丢掉，列表会变成一张空表（高 DPI 真机踩到过）。
            if (dropped.Count >= DropOrder.Length)
            {
                return Build(availableWidth, dropped, Scaled);
            }

            dropped.Add(DropOrder[dropped.Count]);
        }
    }

    /// <summary>
    /// 把剩余宽度平分给目录列（A / B 各一半；只留 A 时 A 独吞）。
    ///
    /// 单独抽出来是因为 <see cref="Compute"/> 的循环与 <see cref="Build"/> 必须用**同一套算法**，
    /// 否则“判够不够”与“真画多宽”会不一致（一个边界会让两处结果差 1px，表头与数据列错位）。
    /// </summary>
    private static int SplitRemainder(int remainder, bool hasRootA, bool hasRootB)
    {
        var positive = Math.Max(0, remainder);

        if (hasRootB)
        {
            return positive / 2;
        }

        return hasRootA ? positive : int.MaxValue;
    }

    /// <summary>扣掉固定列与间隔之后，留给「名称 + 目录」的宽度。</summary>
    private static int RemainderAfterFixed(int availableWidth, HashSet<UiTaskColumn> dropped, Func<int, int> scaled)
    {
        var fixedWidth = 0;

        foreach (var column in FixedColumns)
        {
            if (!dropped.Contains(column))
            {
                fixedWidth += scaled(WidthOf(column));
            }
        }

        var live = 0;

        foreach (var column in ColumnOrder)
        {
            if (!dropped.Contains(column))
            {
                live++;
            }
        }

        var gaps = scaled(GapPx) * Math.Max(0, live - 1);

        return Math.Max(0, availableWidth - fixedWidth - gaps - (scaled(PaddingPx) * 2));
    }

    /// <summary>按最终保留的列算出每列的左右边界。</summary>
    private static UiTaskColumns Build(int availableWidth, HashSet<UiTaskColumn> dropped, Func<int, int> scaled)
    {
        var remainder = RemainderAfterFixed(availableWidth, dropped, scaled);

        var hasRootA = !dropped.Contains(UiTaskColumn.RootA);
        var hasRootB = !dropped.Contains(UiTaskColumn.RootB);

        var rootWidth = SplitRemainder(remainder, hasRootA, hasRootB);

        int rootAWidth = 0;
        int rootBWidth = 0;

        if (hasRootB)
        {
            // A 拿偶数半边，余下 1px 给 B —— 两列加起来必须正好等于 remainder，不能漏 1px 留白。
            rootAWidth = Math.Max(0, remainder) / 2;
            rootBWidth = Math.Max(0, remainder) - rootAWidth;
        }
        else if (hasRootA)
        {
            rootAWidth = Math.Max(0, remainder);
        }

        var specs = new List<UiTaskColumnSpec>(ColumnOrder.Length);
        var left = scaled(PaddingPx);

        foreach (var column in ColumnOrder)
        {
            if (dropped.Contains(column))
            {
                continue;
            }

            var width = column switch
            {
                UiTaskColumn.RootA => Math.Max(0, rootAWidth),
                UiTaskColumn.RootB => Math.Max(0, rootBWidth),
                _ => scaled(WidthOf(column)),
            };

            specs.Add(new UiTaskColumnSpec(
                column,
                left,
                left + width,
                column is UiTaskColumn.Conflicts or UiTaskColumn.Recovery));

            left += width + scaled(GapPx);
        }

        return new UiTaskColumns(specs);
    }

    /// <summary>
    /// 把整套列坐标平移到客户区（加上列表区左边界）。
    ///
    /// ★ <see cref="Compute"/> 返回的是**相对列表区**的坐标：绘制与点击必须用同一个原点。
    /// 真机事故（WORKLOG §92）：绘制表头/行时直接用了相对坐标，而点击命中和选中底色
    /// 用的是 <c>DetailArea.Left</c> —— 表格画到左侧概要栏上、点可见行选不中。
    /// 所有绘制路径都必须先调本方法，再使用返回的 <see cref="UiTaskColumnSpec.Left"/>。
    /// </summary>
    /// <param name="deltaX">列表区左边界的客户区 x 坐标。</param>
    /// <returns>平移后的列布局。</returns>
    public UiTaskColumns Shift(int deltaX)
    {
        if (deltaX == 0)
        {
            return this;
        }

        var shifted = new List<UiTaskColumnSpec>(Specs.Count);

        foreach (var spec in Specs)
        {
            shifted.Add(spec with { Left = spec.Left + deltaX, Right = spec.Right + deltaX });
        }

        return new UiTaskColumns(shifted);
    }

    /// <summary>取某一列的规格；该列不存在（被丢弃）时返回 null。</summary>
    /// <param name="column">列种类。</param>
    /// <returns>列规格，或 null。</returns>
    public UiTaskColumnSpec? Find(UiTaskColumn column)
    {
        foreach (var spec in Specs)
        {
            if (spec.Column == column)
            {
                return spec;
            }
        }

        return null;
    }

    /// <summary>这一列在不在（没被丢弃）。</summary>
    /// <param name="column">列种类。</param>
    /// <returns>在则 true。</returns>
    public bool Has(UiTaskColumn column) => Find(column) is not null;

    /// <summary>列的显示名（表头用）。</summary>
    /// <param name="column">列种类。</param>
    /// <returns>表头文字。</returns>
    public static string HeaderOf(UiTaskColumn column) => column switch
    {
        UiTaskColumn.RootA => "文件夹 A",
        UiTaskColumn.RootB => "文件夹 B",
        UiTaskColumn.Direction => "方向",
        UiTaskColumn.Reachable => "可达",
        UiTaskColumn.State => "状态",
        UiTaskColumn.AutoSync => "自动同步",
        UiTaskColumn.Conflicts => "冲突",
        UiTaskColumn.Recovery => "恢复",
        UiTaskColumn.Scanned => "上次扫描",
        _ => "",
    };

    /// <summary>
    /// 取一条任务在某一列里的**文字**。
    ///
    /// 状态列**不带色点** —— 色点由绘制层单独画（见 <see cref="StateBadge"/>），
    /// 因为色点要按状态上色，而一段文字只能有一个颜色。
    /// </summary>
    /// <param name="column">列种类。</param>
    /// <param name="task">任务摘要。</param>
    /// <returns>该列要画的文字。</returns>
    public static string CellText(UiTaskColumn column, TaskSummary task)
    {
        ArgumentNullException.ThrowIfNull(task);

        return column switch
        {
            UiTaskColumn.RootA => RootText(task.RootA),
            UiTaskColumn.RootB => RootText(task.RootB),
            UiTaskColumn.Direction => DirectionText(task.Direction),
            UiTaskColumn.Reachable => ReachableText(task),
            UiTaskColumn.State => StateText(task.State),
            UiTaskColumn.AutoSync => AutoSyncText(task),
            UiTaskColumn.Conflicts => task.PendingConflicts.ToString(CultureInfo.InvariantCulture),
            UiTaskColumn.Recovery => task.PendingRecoveryItems.ToString(CultureInfo.InvariantCulture),

            // 固定宽度列：统一 MM-dd HH:mm，不随区域设置变（列宽是按这个格式算的）。
            UiTaskColumn.Scanned => task.LastCompleteScanAtUtc is { } scan
                ? scan.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "—",
            _ => "",
        };
    }

    /// <summary>
    /// 可达性列的文字：<c>A✓ B✗</c> 这种形式，一眼看出**哪一侧**掉了。
    ///
    /// ### 数据来源与它的诚实边界
    ///
    /// 判定完全来自**最近一轮同步观察到的结果**（<see cref="TaskSummary.AutoSyncWaitingSide"/>），
    /// 不做任何主动探测 —— 界面空闲时不碰网络、不碰磁盘（用户明确要求「只在操作时刷新」）。
    ///
    /// 由此带来的三条铁律：
    /// <list type="number">
    /// <item>**没在等 = 两侧都标 ✓** 是最诚实的表达：任务能正常跑完，说明两侧都读到了。
    ///       注意这是「最近一次真实 IO 成功了」，不是「我此刻 ping 通了」。</item>
    /// <item>**不知道是哪一侧**（<see cref="TaskSummary.AutoSyncWaitingSide"/> 为 null）时
    ///       两侧都标 <c>?</c>，绝不猜一个侧 —— 猜错比不说更糟。</item>
    /// <item>等待态下，非等待的那一侧标 <c>✓</c>：它确实是好的，
    ///       把它也标坏会让人以为两边都出事了。</item>
    /// </list>
    /// </summary>
    /// <param name="task">任务摘要。</param>
    /// <returns>该列要画的文字。</returns>
    public static string ReachableText(TaskSummary task)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (task.AutoSyncWaitingSinceUtc is null)
        {
            // 没在等：最近一轮跑通了（或从没跑过但也没报不可达）。
            return "A✓ B✓";
        }

        var side = task.AutoSyncWaitingSide;

        if (string.IsNullOrEmpty(side))
        {
            // 知道出事了，但不知道是哪一边 —— 不猜。
            return "A? B?";
        }

        return string.Equals(side, "b", StringComparison.OrdinalIgnoreCase)
            ? "A✓ B✗"
            : "A✗ B✓";
    }

    /// <summary>
    /// 自动同步列的文字。
    ///
    /// ### 为什么不是简单的「开 / 关」
    ///
    /// 配置说「开」和「真的在跑」是**两件事**（见 <see cref="TaskSummary.AutoSyncEnabled"/>
    /// 与 <see cref="TaskSummary.AutoSyncState"/> 分开的理由）。只显示「开」的话，
    /// 「配置开着但循环停了」这种最需要人管的状况在列表里完全隐形 ——
    /// 用户会以为它在同步，其实一个文件都没在动。
    ///
    /// 所以分三档，且**用字不用色**（列表里颜色已经承载状态色点，不再叠一层）：
    /// <list type="bullet">
    /// <item><c>关</c>：用户关了自动同步（只跑手动）；</item>
    /// <item><c>开</c>：开着且正在跑（<c>running</c>，或本 Host 没装配循环管理器、无从判断）；</item>
    /// <item><c>开·停</c> / <c>开·限</c>：开着但没跑起来，需要人看一眼（原因在详情区）。</item>
    /// </list>
    /// </summary>
    /// <param name="task">任务摘要。</param>
    /// <returns>该列要画的文字。</returns>
    public static string AutoSyncText(TaskSummary task)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (!task.AutoSyncEnabled)
        {
            return "关";
        }

        // 等待态必须单独一档：它以前被兜成「开」，于是
        // 「NAS 掉线已等 2 小时」和「一切正常在同步」在列表里长得一模一样 ——
        // 而这两件事对用户的意义完全相反。
        if (task.AutoSyncWaitingSinceUtc is not null)
        {
            return "开·等";
        }

        return task.AutoSyncState switch
        {
            "stopped" => "开·停",
            "over-limit" => "开·限",
            _ => "开",
        };
    }

    /// <summary>
    /// 目录列的文字：**按路径中间截断**后再画。
    ///
    /// ### 为什么是中间截断
    ///
    /// Win32 的三种省略都是「砍一头」：
    /// <list type="bullet">
    ///   <item><c>DT_END_ELLIPSIS</c> 砍尾（丢的是真正的目标目录）；</item>
    ///   <item><c>DT_PATH_ELLIPSIS</c> 砍头（丢的是盘符 / 服务器名）；</item>
    ///   <item><c>DT_WORD_ELLIPSIS</c> 按词砍尾，同样丢尾巴。</item>
    /// </list>
    ///
    /// 用户要的是「中间截断，让路径的最后部分显示出来」。所以这里自己做：
    /// **留住开头 1~2 个分段（盘符 / UNC 服务器） + 省略号 + 末尾若干分段**，
    /// 中间被丢掉的分段换成单个省略号。这样一眼能认出「哪个盘 / 哪台机器」
    /// 和「到底同步的是哪个目录」。
    ///
    /// 关键点：分段是**整段保留或整段丢弃**，不会切出半拉名字。
    /// </summary>
    /// <param name="root">目录路径。</param>
    /// <param name="maxSegments">
    /// 最多保留多少段（含头部与尾部）。默认 <see cref="MaxRootSegments"/>；
    /// 测试可以传小值穷举边界，不用造超长路径。
    /// </param>
    /// <returns>要画的文字。</returns>
    public static string RootText(string root, int maxSegments = MaxRootSegments)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return "—";
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegments, 3);

        var (separator, segments) = SplitSegments(root);

        // 段数够用就原样画 —— 不做任何改写，「尽量不截断」优先。
        if (segments.Count <= maxSegments)
        {
            return root;
        }

        // C: 这种盘符只占 1 段；UNC 的 \\server\share 占 2 段，要一起留住才有意义。
        var headCount = segments[0].EndsWith(':') ? 1 : 2;
        var tailCount = Math.Max(1, maxSegments - headCount - 1); // 减 1 是给省略号留位

        var head = string.Join(separator, segments.Take(headCount));
        var tail = string.Join(separator, segments.Skip(segments.Count - tailCount));

        return head + separator + Ellipsis + separator + tail;
    }

    /// <summary>中间截断用的省略号（单字符，宽度稳定，不随字体变成三个点）。</summary>
    public const string Ellipsis = "…";

    /// <summary>
    /// 目录列最多保留多少个路径分段（超过就走中间截断）。
    ///
    /// 取 5：`C:` + 省略号 + `a\b\c`，或 `\\server\share` + 省略号 + `a\b`。
    /// 再少就看不出层级，再多列里放不下。
    /// </summary>
    public const int MaxRootSegments = 5;

    /// <summary>
    /// 把路径按分隔符拆段，并识别是哪种分隔符。
    ///
    /// **两种分隔符都认**（Windows 收 `/` 也能用）；UNC 前缀 `\\` 不产生空段，
    /// 且第一段补回 `\\` 前缀 —— 判断「是不是 UNC」与「画出来长什么样」都要它。
    /// </summary>
    /// <param name="path">路径。</param>
    /// <returns>该路径使用的分隔符，以及非空分段。</returns>
    public static (string Separator, IReadOnlyList<string> Segments) SplitSegments(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var isUnc = path.StartsWith(@"\\", StringComparison.Ordinal);
        var separator = path.Contains('/') && !path.Contains('\\') ? "/" : "\\";

        var segments = new List<string>();

        foreach (var part in path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            segments.Add(part);
        }

        if (isUnc && segments.Count > 0)
        {
            segments[0] = @"\\" + segments[0];
        }

        return (separator, segments);
    }

    /// <summary>
    /// 这一列是否按**路径**处理（目录列）。绘制层据此决定对齐与提示。
    /// </summary>
    /// <param name="column">列种类。</param>
    /// <returns>是路径列则 true。</returns>
    public static bool IsPathColumn(UiTaskColumn column) =>
        column is UiTaskColumn.RootA or UiTaskColumn.RootB;

    /// <summary>
    /// 状态色点：一个字 + 一个颜色。
    ///
    /// ★ **颜色不是唯一线索**：进行中用实心 <c>●</c>、空闲/暂停用空心 <c>○</c>，
    /// 色觉障碍用户也能从字形区分「在忙」和「闲着」。文字列本身也在，所以是三重线索。
    /// </summary>
    /// <param name="state">运行状态。</param>
    /// <param name="color">色点的颜色。</param>
    /// <returns>色点字形与颜色，用不到色点时返回 null。</returns>
    public static (char Glyph, uint Color)? StateBadge(TaskRunState state) => state switch
    {
        // 在干活：品牌橙（填充色，不是文字色）。
        TaskRunState.Starting or TaskRunState.Scanning
            or TaskRunState.Planning or TaskRunState.Executing => ('●', UiTheme.Accent),

        // 恢复中：深琥珀，与橙在三种色觉下都可区分（见 WORKLOG §80.3）。
        TaskRunState.Recovering => ('●', UiTheme.Warning),

        // 失败：红。
        TaskRunState.Failed => ('●', UiTheme.Danger),

        // 空闲 / 暂停：空心灰点 —— 「没在动」。
        TaskRunState.Idle or TaskRunState.Paused => ('○', UiTheme.Muted),
        _ => null,
    };

    /// <summary>同步方向的人话（与详情区口径一致）。</summary>
    /// <param name="direction">方向。</param>
    /// <returns>显示文字。</returns>
    public static string DirectionText(SyncDirection direction) => direction switch
    {
        SyncDirection.OneWayToB => "A→B",
        SyncDirection.OneWayToA => "B→A",
        _ => "双向",
    };

    /// <summary>运行状态的人话（与详情区口径一致）。</summary>
    /// <param name="state">状态。</param>
    /// <returns>显示文字。</returns>
    public static string StateText(TaskRunState state) => state switch
    {
        TaskRunState.Idle => "空闲",
        TaskRunState.Starting => "启动中",
        TaskRunState.Scanning => "扫描中",
        TaskRunState.Planning => "计划中",
        TaskRunState.Executing => "执行中",
        TaskRunState.Recovering => "恢复中",
        TaskRunState.Paused => "已暂停",
        TaskRunState.Failed => "失败",
        _ => "未知",
    };

    /// <summary>
    /// 选中行左侧强调条的宽度（96 DPI 基准；0 表示不画）。
    ///
    /// 抽成常量是因为它要算进名称列的左偏移 —— 否则强调条会压在任务名上。
    /// </summary>
    public const int SelectionBarWidthPx = 3;
}
