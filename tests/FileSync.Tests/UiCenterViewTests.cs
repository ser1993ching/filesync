using FileSync.Abstractions.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// T4.4 三个中心的 UI 侧纯逻辑：冲突中心 / 恢复中心 / 日志。
///
/// 自绘的像素没法断言，但**规则可以**：
/// <list type="number">
/// <item><b>只留一页</b>：冲突 / 恢复条目是分页拿的，翻页换页；</item>
/// <item><b>不暗示不存在的策略</b>：策略说明完全来自 Host，UI 不自己编；</item>
/// <item><b>日志选择与滚动</b>：选中项不越界，滚动不越界。</item>
/// </list>
/// </summary>
public sealed class UiCenterViewTests
{
    // ---------------------------------------------------------------- 冲突中心

    [Fact]
    public void 冲突中心_打开后是冲突画面_数据随后填入()
    {
        var view = new UiCenterView();

        view.OpenConflicts("t1", "任务一");

        Assert.Equal(UiScreen.ConflictCenter, view.Screen);
        Assert.Equal("t1", view.TaskId);
        Assert.Empty(view.Conflicts);

        view.ApplyConflicts(
            [new ConflictEntry
            {
                Path = "x.txt",
                TargetSide = "b",
                ConflictCopyName = "x.txt.filesync-conflict-b",
                ActualAction = "B 侧旧版本改名为「x.txt.filesync-conflict-b」",
            }],
            total: 1,
            offset: 0,
            policy: new ConflictPolicyInfo
            {
                Name = "全保留（KeepBoth）",
                Available = true,
                Note = "引擎当前只实现了这一种策略。",
            });

        Assert.Single(view.Conflicts);
        Assert.Equal(1, view.ConflictTotal);
        Assert.NotNull(view.Policy);
        Assert.Contains("KeepBoth", view.Policy!.Name, StringComparison.Ordinal);
    }

    [Fact]
    public void 冲突中心_没有冲突时状态行要说清楚()
    {
        var view = new UiCenterView();
        view.OpenConflicts("t1", "任务一");

        view.ApplyConflicts([], total: 0, offset: 0, policy: null);

        Assert.Contains("没有", view.Status!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 恢复中心

    [Fact]
    public void 恢复中心_打开后是恢复画面_摘要来自Host()
    {
        var view = new UiCenterView();

        view.OpenRecovery("t1", "任务一");

        Assert.Equal(UiScreen.RecoveryCenter, view.Screen);
        Assert.Empty(view.Recoveries);

        view.ApplyRecovery(
            [new RecoveryEntry
            {
                OperationId = "op-1",
                Path = "a.txt",
                Side = "b",
                Action = "Copy",
                LastRecord = "OperationTempCreated",
                Note = "临时文件已建立，尚未提交。",
            }],
            total: 1,
            offset: 0,
            summary: new RecoverySummary
            {
                PendingCount = 1,
                UnreadableRecordCount = 0,
                QuarantineCount = 2,
                Note = "下次同步启动时会自动恢复。",
            });

        Assert.Single(view.Recoveries);
        Assert.Equal(1, view.RecoveryTotal);
        Assert.Equal(2, view.RecoverySummary!.QuarantineCount);
    }

    [Fact]
    public void 恢复中心_立即恢复的报告要显示需人工的项()
    {
        var view = new UiCenterView();
        view.OpenRecovery("t1", "任务一");

        view.ApplyRecoveryReport(new RecoveryRunReport
        {
            JournalHealthy = true,
            PendingCount = 3,
            ResolvedCount = 1,
            RetryableCount = 1,
            ManualCount = 1,
            BaseAdvanced = false,
            Message = "恢复完成，但有 1 项需人工处理（系统不猜、不自动写）。",
        });

        Assert.NotNull(view.LastRecoveryReport);
        Assert.Equal(1, view.LastRecoveryReport!.ManualCount);

        // 需人工时错误行要有内容（不能只写在状态行里被忽略掉）。
        Assert.NotNull(view.Problem);
        Assert.Contains("人工", view.Problem!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 日志

    [Fact]
    public void 日志_打开后列出文件_默认选中第一个()
    {
        var view = new UiCenterView();

        view.OpenLogs("t1", "任务一");

        Assert.Equal(UiScreen.LogView, view.Screen);
        Assert.Empty(view.LogFiles);

        view.ApplyLogFiles(
        [
            new LogFileInfo { Name = "monitor.log", LengthBytes = 10, LastWriteTimeUtc = DateTimeOffset.UtcNow },
            new LogFileInfo { Name = "monitor.log.1", LengthBytes = 20, LastWriteTimeUtc = DateTimeOffset.UtcNow.AddHours(-1) },
        ]);

        Assert.Equal(2, view.LogFiles.Count);
        Assert.Equal(0, view.LogFileIndex);
    }

    [Fact]
    public void 日志_移动选中项不越界()
    {
        var view = new UiCenterView();
        view.OpenLogs("t1", "任务一");
        view.ApplyLogFiles(
        [
            new LogFileInfo { Name = "a.log", LengthBytes = 1, LastWriteTimeUtc = DateTimeOffset.UtcNow },
            new LogFileInfo { Name = "b.log", LengthBytes = 1, LastWriteTimeUtc = DateTimeOffset.UtcNow },
        ]);

        Assert.True(view.MoveLogFile(1));
        Assert.Equal(1, view.LogFileIndex);

        // 已在末尾，再往下不动。
        Assert.False(view.MoveLogFile(1));
        Assert.Equal(1, view.LogFileIndex);

        Assert.True(view.MoveLogFile(-1));
        Assert.Equal(0, view.LogFileIndex);

        Assert.False(view.MoveLogFile(-1));
        Assert.Equal(0, view.LogFileIndex);
    }

    [Fact]
    public void 日志_滚动不越界()
    {
        var view = new UiCenterView();
        view.OpenLogs("t1", "任务一");

        var lines = Enumerable.Range(1, 30).Select(i => "第 " + i + " 行").ToArray();
        view.ApplyLogLines(lines);

        // 可视 10 行：起点 0 → 显示第 1–10 行。
        Assert.Equal(10, view.ScrollLogLines(0, 10));

        // 往下滚到底：起点 = 30 - 10 = 20。
        view.ScrollLogLines(100, 10);
        Assert.Equal(20, view.LogLineOffset);

        // 再往下也不越界。
        view.ScrollLogLines(100, 10);
        Assert.Equal(20, view.LogLineOffset);

        view.ScrollLogLines(-100, 10);
        Assert.Equal(0, view.LogLineOffset);
    }

    // ---------------------------------------------------------------- 通用

    [Fact]
    public void 回到任务列表_画面切换_但保留提示()
    {
        var view = new UiCenterView();
        view.OpenLogs("t1", "任务一");
        view.Notify("这个任务还没有日志文件。");

        view.BackToTasks();

        Assert.Equal(UiScreen.TaskList, view.Screen);
        Assert.NotNull(view.Status);
    }
}
