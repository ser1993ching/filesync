using FileSync.Abstractions.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// T4.3 的 UI 侧纯逻辑：预览 / 进度状态机与按键映射。
///
/// 自绘窗口的像素没法在 CI 里断言，但**规则可以**：
/// <list type="number">
/// <item><b>决策面</b>：没选策略不能进确认；预览没跑完不能提交；确认层要 Y 才提交；</item>
/// <item><b>画面切换</b>：任务列表 → 预览 → 进度 → 回任务列表；</item>
/// <item><b>按键映射</b>：Enter / 1–5 / Y / N 各自对应哪个动作。</item>
/// </list>
///
/// 特别要守住的一条：**UI 不自己判断策略能不能执行**。
/// 「以 A 为准」等策略引擎尚未实现，这件事必须由 Host 回答（它会明确拒绝），
/// UI 若自己先拦一道，用户永远看不到「为什么不行」。
/// </summary>
public sealed class UiRunViewTests
{
    // ---------------------------------------------------------------- 决策面

    [Fact]
    public void 没选策略时按确认_不能进入确认层()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");

        Assert.Null(view.TryBeginDecisionConfirm());
    }

    [Fact]
    public void 预览没完成时不能提交决策()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");
        view.SelectDecision(IpcDecision.KeepBoth);

        // 没有摘要 = 预览还没给出结果。
        Assert.Null(view.TryBeginDecisionConfirm());
        Assert.Contains("预览还没完成", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 预览完成后_选策略再确认_可以提交()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");
        view.ApplyProgress(new RunProgress
        {
            RunId = "run-1",
            TaskId = "t1",
            Kind = IpcRunKind.Preview,
            Phase = IpcRunPhase.Completed,
            Finished = true,
            StartedAtUtc = DateTimeOffset.UtcNow,
            Preview = new PreviewSummary { Fingerprint = "abc", TotalPaths = 3 },
        });

        view.SelectDecision(IpcDecision.KeepBoth);

        var text = view.TryBeginDecisionConfirm();

        Assert.NotNull(text);
        Assert.Contains("全保留", text!, StringComparison.Ordinal);

        // 确认层本身是共享的一份（UiConfirm）：按 Y 才会真的提交。
        var confirm = new UiConfirm();
        confirm.Open(UiConfirmKind.Decision, text!);

        Assert.True(confirm.Active);
        Assert.True(confirm.Confirm());
        Assert.False(confirm.Active);
    }

    [Fact]
    public void 确认层按取消_不提交()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");
        view.ApplyProgress(new RunProgress
        {
            RunId = "run-1",
            TaskId = "t1",
            Kind = IpcRunKind.Preview,
            Phase = IpcRunPhase.Completed,
            Finished = true,
            StartedAtUtc = DateTimeOffset.UtcNow,
            Preview = new PreviewSummary { Fingerprint = "abc" },
        });

        view.SelectDecision(IpcDecision.KeepBoth);

        var text = view.TryBeginDecisionConfirm();
        Assert.NotNull(text);

        var confirm = new UiConfirm();
        confirm.Open(UiConfirmKind.Decision, text!);

        confirm.Cancel();

        Assert.False(confirm.Active);

        // 取消之后按 Y 什么也不会发生（确认层已关）。
        Assert.False(confirm.Confirm());
    }

    [Fact]
    public void 未实现的策略_界面照样显示_但不假装能执行()
    {
        var view = new UiRunView();

        view.SelectDecision(IpcDecision.PreferA);

        // 界面只负责「记下用户选了什么」，不负责「替 Host 判断能不能执行」。
        Assert.Equal(IpcDecision.PreferA, view.Decision);
        Assert.Null(view.Problem);
    }

    // ---------------------------------------------------------------- 画面切换

    [Fact]
    public void 画面流转_任务列表到预览到进度再回来()
    {
        var view = new UiRunView();

        Assert.Equal(UiScreen.TaskList, view.Screen);

        view.BeginPreview("run-1");
        Assert.Equal(UiScreen.Preview, view.Screen);

        view.BeginExecute("run-2");
        Assert.Equal(UiScreen.Progress, view.Screen);
        Assert.Equal("run-2", view.RunId);

        view.BackToTasks();
        Assert.Equal(UiScreen.TaskList, view.Screen);
        Assert.Null(view.Decision);
    }

    [Fact]
    public void 回到任务列表_保留提示_否则用户看不到已放弃的结果()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");
        view.BackToTasks();
        view.Notify("已按「不同步」放弃本轮（未做任何写操作）。");

        Assert.Equal(UiScreen.TaskList, view.Screen);
        Assert.Contains("不同步", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 出错时_错误行优先于状态行()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");
        view.Notify("预览中…");
        view.Fail("Host 拒绝了决策请求。");

        Assert.NotNull(view.Problem);
        Assert.Null(view.Status);
    }

    [Fact]
    public void 进度快照_会更新阶段与计数()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");

        view.ApplyProgress(new RunProgress
        {
            RunId = "run-1",
            TaskId = "t1",
            Kind = IpcRunKind.Preview,
            Phase = IpcRunPhase.Planning,
            Completed = 120,
            Total = 0,
            StartedAtUtc = DateTimeOffset.UtcNow,
        });

        Assert.Equal(IpcRunPhase.Planning, view.Phase);
        Assert.Equal(120, view.Completed);
        Assert.False(view.Finished);
    }

    [Fact]
    public void 差异页只保留当前页_不累积全量()
    {
        var view = new UiRunView();
        view.BeginPreview("run-1");

        var entries = new List<PreviewEntry>
        {
            new() { Path = "a.txt", Category = PreviewCategory.OnlyOnA, LengthA = 3 },
        };

        view.ApplyPreviewPage(new PreviewSummary { Fingerprint = "x" }, entries, 1000, 0);

        Assert.Single(view.Entries);
        Assert.Equal(1000, view.TotalEntries);
        Assert.Equal(0, view.Offset);
    }

    // ---------------------------------------------------------------- 按键映射

    [Theory]
    [InlineData(UiKeyMap.VkReturn, UiAction.Confirm)]
    [InlineData(UiKeyMap.Vk1, UiAction.Select1)]
    [InlineData(UiKeyMap.Vk2, UiAction.Select2)]
    [InlineData(UiKeyMap.Vk3, UiAction.Select3)]
    [InlineData(UiKeyMap.Vk4, UiAction.Select4)]
    [InlineData(UiKeyMap.Vk5, UiAction.Select5)]
    [InlineData(UiKeyMap.VkY, UiAction.Yes)]
    [InlineData(UiKeyMap.VkN, UiAction.No)]
    public void 决策相关的键都有动作(int key, UiAction expected)
    {
        Assert.Equal(expected, UiKeyMap.Translate(key));
    }

    [Fact]
    public void 策略序号与枚举一一对应()
    {
        var decisions = new[]
        {
            (UiKeyMap.Vk1, IpcDecision.KeepBoth),
            (UiKeyMap.Vk2, IpcDecision.PreferA),
            (UiKeyMap.Vk3, IpcDecision.PreferB),
            (UiKeyMap.Vk4, IpcDecision.NewOnly),
            (UiKeyMap.Vk5, IpcDecision.Skip),
        };

        foreach (var (key, decision) in decisions)
        {
            var action = UiKeyMap.Translate(key);

            var mapped = action switch
            {
                UiAction.Select1 => IpcDecision.KeepBoth,
                UiAction.Select2 => IpcDecision.PreferA,
                UiAction.Select3 => IpcDecision.PreferB,
                UiAction.Select4 => IpcDecision.NewOnly,
                UiAction.Select5 => IpcDecision.Skip,
                _ => throw new InvalidOperationException($"意外的按键动作：{action}"),
            };

            Assert.Equal(decision, mapped);
        }
    }
}
