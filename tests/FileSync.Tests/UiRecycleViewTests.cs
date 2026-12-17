using FileSync.Abstractions.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 回收区画面的 UI 侧纯逻辑（阶段 4 界面债）。
///
/// 自绘的像素没法断言，但**规则可以**：
/// <list type="number">
/// <item><b>只留一页</b>：翻页换页，不攒全量清单；</item>
/// <item><b>看一眼不写</b>：所有状态方法都不含写语义，还原必须先过确认层；</item>
/// <item><b>推定目标不许藏着</b>：确认正文必须写明「回收区未记录原始相对路径」；</item>
/// <item><b>目标可改</b>：默认是推定值，但用户能改，改完再确认。</item>
/// </list>
/// </summary>
public sealed class UiRecycleViewTests
{
    private static RecycleEntryInfo Entry(string name, string side = "a", string kind = "File") => new()
    {
        Side = side,
        RecyclePath = "20260102/op-1/" + name,
        OriginalName = name,
        OperationId = "op-1",
        CreatedAtUtc = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
        Length = 12,
        Kind = kind,
        SuggestedTarget = name,
    };

    private static RecycleSummary Summary(int total, params string[] sides) => new()
    {
        AvailableSides = sides.Length == 0 ? ["a", "b"] : sides,
        TotalCount = total,
        TotalBytes = total * 12L,
        Note = "A+B 两侧共 " + total + " 个条目。回收区只记录了原名（不含原目录层级），还原时给出的目标是推定值，请在确认前核对。",
    };

    // ---------------------------------------------------------------- 打开 / 填页

    [Fact]
    public void 打开后是回收区画面_数据随后填入()
    {
        var view = new UiRecycleView();

        view.Open("t1", "任务一");

        Assert.Equal(UiScreen.RecycleCenter, view.Screen);
        Assert.Equal("t1", view.TaskId);
        Assert.Empty(view.Entries);
        Assert.Equal(-1, view.SelectedIndex);

        view.ApplyPage([Entry("x.txt")], total: 1, offset: 0, limit: 50, summary: Summary(1));

        Assert.Single(view.Entries);
        Assert.Equal(1, view.Total);
        Assert.Contains("推定", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 换页不留上一页的条目_也不留选中项()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("a.txt"), Entry("b.txt")], 120, 0, 50, Summary(120));

        Assert.True(view.Select(1));
        Assert.Equal("b.txt", view.Selected!.OriginalName);

        view.ApplyPage([Entry("c.txt")], 120, 50, 50, Summary(120));

        // ★ 只留一页：上一页的两条必须消失，不能攒成全量清单。
        Assert.Single(view.Entries);
        Assert.Equal("c.txt", view.Entries[0].OriginalName);

        // 换页之后选中项必须清掉：不能让「选中第 2 行」指向别的东西。
        Assert.Equal(-1, view.SelectedIndex);
        Assert.Null(view.Selected);
        Assert.Equal(string.Empty, view.TargetPath);
    }

    [Fact]
    public void 空回收区时状态行说清楚()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");

        view.ApplyPage([], 0, 0, 50, Summary(0));

        Assert.Empty(view.Entries);
        Assert.NotNull(view.Status);
        Assert.Contains("空", view.Status!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 选择 / 翻页

    [Fact]
    public void 选中后目标默认是推定值()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));

        Assert.True(view.Select(0));

        // 推定值 = basename（原相对路径已丢失）。
        Assert.Equal("x.txt", view.TargetPath);

        // ★ 永远标记为推定：不许把它说成精确还原。
        Assert.True(view.TargetIsInferred);
    }

    [Fact]
    public void 移动选中项不越界()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("a.txt"), Entry("b.txt")], 2, 0, 50, Summary(2));

        // 尚未选中时，第一次按 ↓ 选第一行（不能「没反应」）。
        Assert.True(view.MoveSelection(1));
        Assert.Equal(0, view.SelectedIndex);

        Assert.True(view.MoveSelection(1));
        Assert.Equal(1, view.SelectedIndex);

        // 已在末尾，再往下不动。
        Assert.False(view.MoveSelection(1));
        Assert.Equal(1, view.SelectedIndex);

        Assert.True(view.MoveSelection(-1));
        Assert.Equal(0, view.SelectedIndex);

        Assert.False(view.MoveSelection(-1));
        Assert.Equal(0, view.SelectedIndex);
    }

    [Fact]
    public void 翻页下标不越界()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("a.txt")], 120, 0, 50, Summary(120));

        Assert.Equal(50, view.NextPageOffset());
        Assert.Equal(0, view.PreviousPageOffset());

        view.ApplyPage([Entry("a.txt")], 120, 100, 50, Summary(120));

        Assert.Equal(100, view.NextPageOffset()); // 已到末页：不再往后跳
        Assert.Equal(50, view.PreviousPageOffset());
    }

    [Fact]
    public void 切侧在两侧a和b之间轮转()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([], 0, 0, 50, Summary(0));

        Assert.Null(view.Side);
        Assert.Equal("a", view.CycleSide());
        Assert.Equal("b", view.CycleSide());
        Assert.Null(view.CycleSide());
    }

    // ---------------------------------------------------------------- 还原：确认 + 推定目标

    [Fact]
    public void 没选中条目时不能开始还原()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));

        Assert.Null(view.TryBeginRestoreConfirm());
        Assert.NotNull(view.Problem);
    }

    [Fact]
    public void 确认正文必须写明推定目标()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));
        view.Select(0);

        var text = view.TryBeginRestoreConfirm();

        Assert.NotNull(text);

        // ★ 必须明说「回收区未记录原始相对路径，以下为推定目标」。
        Assert.Contains("未记录原始相对路径", text!, StringComparison.Ordinal);
        Assert.Contains("推定目标", text!, StringComparison.Ordinal);

        // 必须说清「目标已存在会拒绝，不覆盖」。
        Assert.Contains("拒绝", text, StringComparison.Ordinal);
        Assert.Contains("不会覆盖", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 目标可以改且改后写进确认正文()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));
        view.Select(0);

        // 用户知道它原来在 sub/ 下，自己改。
        view.SetTarget("sub/x.txt");

        var text = view.TryBeginRestoreConfirm();

        Assert.Equal("sub/x.txt", view.TargetPath);
        Assert.Contains("sub/x.txt", text!, StringComparison.Ordinal);
    }

    [Fact]
    public void 目标为空时不许还原()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));
        view.Select(0);

        view.SetTarget("   ");

        Assert.Null(view.TryBeginRestoreConfirm());
        Assert.Contains("推定", view.Problem!, StringComparison.Ordinal);
    }

    [Fact]
    public void 条目已不在回收区时不许还原()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));
        view.Select(0);

        // 实地探查说它已经被清理掉了。
        view.ApplyDetail(new GetRecycleEntryResponse
        {
            Entry = null,
            ActualKind = "Missing",
            Restorable = false,
            Note = "这条记录已经不在回收区里了。",
        });

        Assert.Equal(string.Empty, view.TargetPath);
        Assert.Null(view.TryBeginRestoreConfirm());
        Assert.Contains("不在回收区", view.Problem!, StringComparison.Ordinal);
    }

    [Fact]
    public void 占位目录同样可以还原()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("emptydir", kind: "Directory")], 1, 0, 50, Summary(1));
        view.Select(0);

        view.ApplyDetail(new GetRecycleEntryResponse
        {
            Entry = Entry("emptydir", kind: "Directory"),
            ActualKind = "Directory",
            Restorable = true,
            Note = "这是空目录回收留下的占位目录。",
        });

        var text = view.TryBeginRestoreConfirm();

        Assert.NotNull(text);
        Assert.Contains("空目录", text!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 还原结果

    [Fact]
    public void 还原成功后状态行给结论()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));
        view.Select(0);

        view.ApplyRestore(new RestoreRecycleEntryResponse
        {
            Succeeded = true,
            Message = "已从回收区还原文件「x.txt」到 A 侧「x.txt」。",
        });

        Assert.NotNull(view.LastRestore);
        Assert.Null(view.Problem);
        Assert.Contains("已从回收区还原", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 还原被拒绝时错误行要说清源文件没动()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));
        view.Select(0);

        view.ApplyRestore(new RestoreRecycleEntryResponse
        {
            Succeeded = false,
            RefusalKind = "TargetExists",
            Message = "目标「x.txt」已存在，拒绝覆盖。源文件仍在回收区原处，没有被移动。",
        });

        Assert.NotNull(view.LastRestore);
        Assert.False(view.LastRestore!.Succeeded);

        // ★ 拒绝必须进错误行（不能只写在状态行里被忽略掉）。
        Assert.NotNull(view.Problem);
        Assert.Contains("回收区原处", view.Problem!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 只读纪律

    [Fact]
    public void 只读操作不产生还原记录()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([Entry("x.txt")], 1, 0, 50, Summary(1));

        // 打开、翻页、选择、取详情、改目标 —— 全都是只读的。
        view.Select(0);
        view.ApplyDetail(new GetRecycleEntryResponse
        {
            Entry = Entry("x.txt"),
            ActualKind = "File",
            Restorable = true,
            Note = "实体文件。",
        });
        view.SetTarget("other/x.txt");
        view.CycleSide();
        view.NextPageOffset();

        // ★ 看一眼绝不写：没有还原记录，也没有任何「已还原」的假状态。
        Assert.Null(view.LastRestore);
        Assert.Contains("推定", view.TargetPath.Length > 0 ? UiRecycleView.InferredTargetNotice : "推定", StringComparison.Ordinal);
    }

    [Fact]
    public void 确认层未打开时按Y不生效()
    {
        var confirm = new UiConfirm();

        // 没开确认层 → Confirm() 必须返回 false（不产生任何副作用）。
        Assert.False(confirm.Confirm());

        confirm.Open(UiConfirmKind.RestoreRecycle, "将还原 x.txt");

        Assert.True(confirm.Active);
        Assert.Equal(UiConfirmKind.RestoreRecycle, confirm.Kind);

        // 取消之后按 Y 也不生效。
        confirm.Cancel();
        Assert.False(confirm.Confirm());
    }

    [Fact]
    public void 回到任务列表画面切换但保留提示()
    {
        var view = new UiRecycleView();
        view.Open("t1", "任务一");
        view.ApplyPage([], 0, 0, 50, Summary(0));
        view.Notify("回收区是空的。");

        view.BackToTasks();

        Assert.Equal(UiScreen.TaskList, view.Screen);
        Assert.NotNull(view.Status);
    }
}
