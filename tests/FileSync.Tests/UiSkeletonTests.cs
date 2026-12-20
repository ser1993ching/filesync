using System.Reflection;
using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// T4.2 窗口骨架（三区 + 底栏 + 全键盘可达）的可自动化部分。
///
/// 自绘窗口的像素没法在 CI 里断言，但**能被错的地方都能**：
/// <list type="number">
/// <item><b>布局几何</b>：三区互不重叠且拼满客户区，极小窗口 / 高 DPI 也不出负数；</item>
/// <item><b>键盘映射</b>：规范要求的每个键都有动作，Tab 切区是环；</item>
/// <item><b>虚拟列表</b>：越过页边界只发「要换页」，绝不预取；</item>
/// <item><b>分页应答解析</b>：Host 的一行 JSON → 当前页，包括错误与超长；</item>
/// <item><b>分层门禁</b>：UI 的引用集合里**没有** Host —— 也就是说 UI 不可能绕过 IPC。</item>
/// </list>
/// </summary>
public sealed class UiSkeletonTests
{
    // ---------------------------------------------------------------- 布局几何

    [Fact]
    public void 布局_三区拼满客户区_互不重叠()
    {
        var layout = UiLayout.Compute(1100, 720);

        // 左栏 + 右栏 + 右侧说明板块的宽度 == 客户区宽度
        Assert.Equal(layout.ClientWidth, layout.SummaryWidth + layout.DetailWidth + layout.HelpWidth);

        // 说明板块紧跟在明细区右边（不叠在明细上）
        Assert.Equal(layout.DetailLeft + layout.DetailWidth, layout.HelpLeft);
        Assert.Equal(layout.ClientWidth, layout.HelpLeft + layout.HelpWidth);

        // 右栏：列表 + 详情 == 正文高度
        Assert.Equal(layout.SummaryHeight, layout.DetailHeight + layout.DetailInfoHeight);

        // 正文 + 顶部工具条 + 底部状态行 == 客户区高度
        Assert.Equal(layout.ClientHeight, layout.ToolbarHeight + layout.SummaryHeight + layout.ActionBarHeight);

        // 工具条在最上方，正文紧跟在它下面
        Assert.Equal(layout.ToolbarTop + layout.ToolbarHeight, layout.SummaryTop);
        Assert.Equal(layout.ToolbarTop + layout.ToolbarHeight, layout.DetailTop);

        // 列表区不与详情区重叠（详情从列表底部开始）
        Assert.Equal(layout.DetailTop + layout.DetailHeight, layout.DetailInfoTop);

        // 底栏在正文之下
        Assert.Equal(layout.ToolbarTop + layout.ToolbarHeight + layout.SummaryHeight, layout.ActionBarTop);
        Assert.Equal(layout.ActionBarTop + layout.ActionBarHeight, layout.ClientHeight);
    }

    [Theory]
    [InlineData(480, 320)]
    [InlineData(720, 360)]
    [InlineData(1024, 768)]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    public void 布局_常见窗口尺寸下_每块都是正数(int width, int height)
    {
        var layout = UiLayout.Compute(width, height);

        Assert.True(layout.SummaryWidth > 0);
        Assert.True(layout.DetailWidth > 0);
        Assert.True(layout.SummaryHeight > 0);
        Assert.True(layout.DetailHeight > 0);
        Assert.True(layout.DetailInfoHeight >= 0);
        Assert.True(layout.ActionBarHeight > 0);
        Assert.True(layout.RowHeight > 0);
        Assert.True(layout.VisibleRows >= 1);

        // ★ 右侧「快捷键与操作说明」板块已整体下线（用户明确要求），所以不再是「> 0」；
        //   改成钉「正好为 0，而且省下来的宽度真的给了正文区」。
        Assert.Equal(0, layout.HelpWidth);
        Assert.Equal(width, layout.SummaryWidth + layout.DetailWidth);
    }

    [Fact]
    public void 布局_窗口小到病态_也不出负尺寸()
    {
        // 不 clamp 的话 1x1 客户区会算出负的详情高度；这种窗口现实里会出现
        // （最小化恢复、拖边框拖到极限），自绘代码崩在这里很难查。
        foreach (var (w, h) in new[] { (1, 1), (10, 10), (160, 40), (200, 100) })
        {
            var layout = UiLayout.Compute(w, h);

            Assert.True(layout.SummaryWidth >= 1, $"{w}x{h}");
            Assert.True(layout.DetailWidth >= 1, $"{w}x{h}");
            Assert.True(layout.DetailHeight >= 1, $"{w}x{h}");
            Assert.True(layout.DetailInfoHeight >= 0, $"{w}x{h}");
            Assert.True(layout.ActionBarHeight >= 0, $"{w}x{h}");
        }
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void 布局_高DPI下_行高与底栏按比例放大(int dpi)
    {
        var layout = UiLayout.Compute(1200, 800, dpi);
        var scale = dpi / 96.0;

        Assert.True(layout.RowHeight >= UiLayout.BaseRowHeightPx);
        Assert.True(layout.ActionBarHeight >= UiLayout.ActionBarHeightPx);

        if (dpi > 96)
        {
            Assert.True(
                layout.RowHeight >= (int)(UiLayout.BaseRowHeightPx * scale * 0.95),
                $"{dpi} DPI 下行高 {layout.RowHeight} 没有按 {scale} 放大");
        }
    }

    [Fact]
    public void 布局_窄窗口切紧凑模式_抽屉先让路()
    {
        var wide = UiLayout.Compute(1200, 700);
        var narrow = UiLayout.Compute(600, 700);

        Assert.False(wide.IsCompact);
        Assert.True(narrow.IsCompact);

        // 明细区的宽度必须始终留够，不能被抽屉吃掉。
        Assert.True(wide.DetailWidth >= UiLayout.MinDetailWidthPx);
        Assert.True(narrow.DetailWidth >= 1);
        Assert.True(narrow.SummaryWidth < wide.SummaryWidth);
    }

    [Fact]
    public void 布局_可见行数与页容量一致_虚拟列表的根()
    {
        var layout = UiLayout.Compute(1100, 720);

        Assert.Equal(layout.PageSize, layout.VisibleRows);
        Assert.Equal(Math.Max(1, layout.DetailHeight / layout.RowHeight), layout.VisibleRows);
    }

    // ---------------------------------------------------------------- 键盘可达

    [Theory]
    [InlineData(UiKeyMap.VkUp, false, UiAction.MoveUp)]
    [InlineData(UiKeyMap.VkDown, false, UiAction.MoveDown)]
    [InlineData(UiKeyMap.VkPageUp, false, UiAction.PageUp)]
    [InlineData(UiKeyMap.VkPageDown, false, UiAction.PageDown)]
    [InlineData(UiKeyMap.VkHome, false, UiAction.Home)]
    [InlineData(UiKeyMap.VkEnd, false, UiAction.End)]
    [InlineData(UiKeyMap.VkTab, false, UiAction.FocusNext)]
    [InlineData(UiKeyMap.VkTab, true, UiAction.FocusPrevious)]
    [InlineData(UiKeyMap.VkF1, false, UiAction.Help)]
    [InlineData(UiKeyMap.VkF5, false, UiAction.Refresh)]
    [InlineData(UiKeyMap.VkEscape, false, UiAction.Escape)]
    public void 键盘映射_规范要求的键都有动作(int key, bool shift, UiAction expected)
    {
        Assert.Equal(expected, UiKeyMap.Translate(key, shift));
    }

    [Fact]
    public void 键盘映射_未绑定的键返回None_不吞键也不乱动()
    {
        // 'Z' = 0x5A（没绑任何动作）
        Assert.Equal(UiAction.None, UiKeyMap.Translate(0x5A));
    }

    [Fact]
    public void 切区是环_正反两个方向都闭合()
    {
        var forward = new List<UiRegion> { UiRegion.Summary };

        for (var i = 0; i < 3; i++)
        {
            forward.Add(UiKeyMap.NextRegion(forward[^1]));
        }

        Assert.Equal(
            [UiRegion.Summary, UiRegion.Detail, UiRegion.ActionBar, UiRegion.Summary],
            forward);

        Assert.Equal(UiRegion.ActionBar, UiKeyMap.NextRegion(UiRegion.Summary, backwards: true));
        Assert.Equal(UiRegion.Summary, UiKeyMap.NextRegion(UiRegion.Detail, backwards: true));
    }

    // ---------------------------------------------------------------- 虚拟列表

    [Fact]
    public void 选中_初始落在页首_绝对下标等于页起点()
    {
        var selection = new UiSelection();
        selection.Load(offset: 20, count: 10, total: 100);

        Assert.Equal(0, selection.SelectedIndex);
        Assert.Equal(20, selection.AbsoluteIndex);
        Assert.Equal("21 / 100", selection.PositionText);
    }

    [Fact]
    public void 选中_页内移动不触发换页()
    {
        var selection = new UiSelection();
        selection.Load(offset: 0, count: 10, total: 100);

        selection.Move(3);

        Assert.Equal(3, selection.SelectedIndex);
        Assert.False(selection.NeedsPageReload);
    }

    [Fact]
    public void 选中_顶上回卷时只是停住_不换页()
    {
        var selection = new UiSelection();
        selection.Load(offset: 0, count: 10, total: 100);

        selection.Move(-1);

        Assert.Equal(0, selection.SelectedIndex);
        Assert.False(selection.NeedsPageReload);
    }

    [Fact]
    public void 选中_底下回卷时只是停住_不换页()
    {
        var selection = new UiSelection();
        // Load 在 keepAbsolute 为 -1 时把选中放在**页首**，这里显式落在最后一页的最后一行。
        selection.Load(90, 10, 100, keepAbsolute: 99);

        selection.Move(1);

        Assert.Equal(9, selection.SelectedIndex);
        Assert.False(selection.NeedsPageReload);
    }

    [Fact]
    public void 选中_越过页边界只发换页请求_不预取()
    {
        var selection = new UiSelection();
        selection.Load(offset: 0, count: 10, total: 100);

        selection.Move(10);

        // 关键断言：**没有**自动把下一页塞进来（那就是在持有更多清单）。
        Assert.True(selection.NeedsPageReload);
        Assert.Equal(10, selection.PageCount);
        Assert.Equal(1, selection.ReloadDirection);
    }

    [Fact]
    public void 选中_往上越过页边界_换页方向是上一页()
    {
        var selection = new UiSelection();
        selection.Load(offset: 10, count: 10, total: 100);
        selection.Move(-1);

        Assert.True(selection.NeedsPageReload);
        Assert.Equal(-1, selection.ReloadDirection);
    }

    [Fact]
    public void 选中_换页后按方向接续_上翻选页尾下翻选页首()
    {
        // 上翻：在第二页按 ↑ 越过页首 —— 换回来应该落在上一页的最后一行。
        var up = new UiSelection();
        up.Load(offset: 10, count: 10, total: 100);
        up.Move(-1);
        Assert.Equal(-1, up.ReloadDirection);

        up.Load(offset: 0, count: 10, total: 100);
        up.LoadFollowing();

        Assert.Equal(9, up.SelectedIndex);
        Assert.Equal(9, up.AbsoluteIndex);

        // 下翻：在第一页按 ↓ 越过页尾 —— 换过来应该落在下一页的第一行。
        var down = new UiSelection();
        down.Load(offset: 0, count: 10, total: 100);
        down.Move(10);
        Assert.Equal(1, down.ReloadDirection);

        down.Load(offset: 10, count: 10, total: 100);
        down.LoadFollowing();

        Assert.Equal(0, down.SelectedIndex);
        Assert.Equal(10, down.AbsoluteIndex);
    }

    [Fact]
    public void 选中_空页没有选中项_也不崩()
    {
        var selection = new UiSelection();
        selection.Load(offset: 0, count: 0, total: 0);

        selection.Move(1);
        selection.Move(-1);

        Assert.Equal(-1, selection.SelectedIndex);
        Assert.Equal(-1, selection.AbsoluteIndex);
        Assert.Equal("0 项", selection.PositionText);
    }

    // ---------------------------------------------------------------- 分页应答

    [Fact]
    public void 解析分页应答_拿到本页与总数()
    {
        var page = HostBridge.ParsePage(ResponseJson(ok: true, total: 120, offset: 50), offset: 50, limit: 10);

        Assert.True(page.Available);
        Assert.Equal(120, page.TotalCount);
        Assert.Equal(50, page.Offset);
        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.Problem);
        Assert.Equal("第 51–52 项 / 共 120 项", page.RangeText);
    }

    [Fact]
    public void 解析分页应答_Host报错时明确不可用()
    {
        var page = HostBridge.ParsePage(ResponseJson(ok: false, total: 0, offset: 0), offset: 0, limit: 10);

        Assert.False(page.Available);
        Assert.NotNull(page.Problem);
        Assert.Contains("Host 拒绝了列表请求", page.Problem!, StringComparison.Ordinal);
    }

    [Fact]
    public void 解析分页应答_不是JSON时抛JsonException_由调用方兜住()
    {
        Assert.ThrowsAny<JsonException>(() => HostBridge.ParsePage("这不是 JSON", 0, 10));
    }

    [Fact]
    public void 空页的文本形状_不显示第1到0项()
    {
        var page = TaskPage.Unavailable("没连上");

        Assert.False(page.Available);
        Assert.Equal("共 0 项", page.RangeText);
    }

    [Fact]
    public void 管道名_与Host同前缀_且不含非法字符()
    {
        var name = HostBridge.DefaultPipeName();

        Assert.StartsWith(HostBridge.PipePrefix + ".", name, StringComparison.Ordinal);

        foreach (var ch in new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' })
        {
            Assert.DoesNotContain(ch, name);
        }
    }

    // ---------------------------------------------------------------- 分层门禁

    [Fact]
    public void Ui_不引用_Host_只能走IPC()
    {
        // 这是 T4.2 最重要的一条：UI 的引用集合里没有 FileSync.Host，
        // 物理上就不可能绕过 IPC 去读 tasks.json / journal。
        var referenced = Assembly.Load("FileSync.Ui").GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("FileSync.", StringComparison.Ordinal))
            .ToArray();

        Assert.DoesNotContain("FileSync.Host", referenced);
        Assert.DoesNotContain("FileSync.Engine", referenced);
        Assert.DoesNotContain("FileSync.Storage", referenced);
        Assert.DoesNotContain("FileSync.Core", referenced);
        Assert.Contains("FileSync.Abstractions", referenced);
    }

    [Fact]
    public void Ui_不引用WinForms与WPF_保持零框架()
    {
        var referenced = Assembly.Load("FileSync.Ui").GetReferencedAssemblies()
            .Select(a => a.Name!)
            .ToArray();

        Assert.DoesNotContain("System.Windows.Forms", referenced);
        Assert.DoesNotContain("PresentationFramework", referenced);
        Assert.DoesNotContain("PresentationCore", referenced);
    }

    [Fact]
    public void Ui_源码里没有任何写文件的API()
    {
        // 「UI 不直接改基线或文件」不能只靠人记：这里把 UI 模块的源码扫一遍，
        // 出现 File.Write*/Directory.Create*/File.Delete 之类就红。
        // 读文件同样禁止 —— 分页数据只能来自 IPC。
        var directory = LocateUiSourceDirectory();
        var offenders = new List<string>();

        foreach (var file in Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);

            foreach (var pattern in ForbiddenFileApis)
            {
                if (text.Contains(pattern, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)}: {pattern}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    private static readonly string[] ForbiddenFileApis =
    [
        "File.WriteAll",
        "File.AppendAll",
        "File.Create(",
        "File.Delete(",
        "File.Move(",
        "File.Copy(",
        "File.ReadAll",
        "File.Open",
        "Directory.CreateDirectory",
        "Directory.Delete",
        "Directory.Enumerate",
        "Directory.GetFiles",
    ];

    private static string LocateUiSourceDirectory()
    {
        // 测试从 artifacts/bin/FileSync.Tests 跑，仓库根要往上找。
        var current = new DirectoryInfo(AppContext.BaseDirectory);

        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "src", "FileSync.Ui");

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("找不到 src/FileSync.Ui（测试应在仓库内运行）。");
    }

    private static string ResponseJson(bool ok, int total, int offset)
    {
        var response = new ListTasksResponse
        {
            Ok = ok,
            Error = ok ? null : "数据目录不可读",
            Page = new PagedResult<TaskSummary>
            {
                Offset = offset,
                Limit = 10,
                TotalCount = total,
                Items = ok
                    ?
                    [
                        Summary("t1", "任务一"),
                        Summary("t2", "任务二"),
                    ]
                    : [],
            },
        };

        return JsonSerializer.Serialize(response, HostBridge.Json);
    }

    private static TaskSummary Summary(string id, string name) => new()
    {
        TaskId = id,
        Name = name,
        RootA = @"C:\a",
        RootB = @"D:\b",
        Direction = SyncDirection.TwoWay,
        ConflictPolicy = ConflictPolicy.KeepBoth,
        State = TaskRunState.Idle,
    };
}
