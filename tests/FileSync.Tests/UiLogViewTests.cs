using FileSync.Abstractions.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 精简 UI 的日志与完成项画面（<see cref="UiLogView"/>）纯逻辑。
///
/// 重点守住：
/// <list type="number">
/// <item>只读：所有状态方法都不含写语义；</item>
/// <item>日志文件选择与滚动不越界；</item>
/// <item>完成项只保留 Host 给的有界列表（新 → 旧），不攒全量。</item>
/// </list>
/// </summary>
public sealed class UiLogViewTests
{
    private static LogFileInfo File(string name, long length = 10) => new()
    {
        Name = name,
        LengthBytes = length,
        LastWriteTimeUtc = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public void 打开后是日志画面_默认日志模式()
    {
        var view = new UiLogView();

        view.Open("t1", "任务一");

        Assert.Equal(UiScreen.LogView, view.Screen);
        Assert.Equal("t1", view.TaskId);
        Assert.Equal("任务一", view.TaskName);
        Assert.Equal(UiLogMode.Logs, view.Mode);
        Assert.Empty(view.LogFiles);
        Assert.Equal(-1, view.LogFileIndex);
    }

    [Fact]
    public void 日志文件默认选第一个_移动不越界()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");
        view.ApplyLogFiles([File("a.log"), File("b.log")]);

        Assert.Equal(0, view.LogFileIndex);
        Assert.Equal("a.log", view.SelectedLogFile!.Name);

        Assert.True(view.MoveLogFile(1));
        Assert.Equal(1, view.LogFileIndex);

        Assert.False(view.MoveLogFile(1));
        Assert.Equal(1, view.LogFileIndex);

        Assert.True(view.MoveLogFile(-1));
        Assert.Equal(0, view.LogFileIndex);

        Assert.False(view.MoveLogFile(-1));
        Assert.Equal(0, view.LogFileIndex);
    }

    [Fact]
    public void 日志尾部填入后说明截断()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");
        view.ApplyLogFiles([File("monitor.log")]);

        view.ApplyLogTail("monitor.log", ["line1", "line2"], truncated: true, totalLines: 500);

        Assert.Equal(2, view.LogLines.Count);
        Assert.Contains("尾部", view.Status!, StringComparison.Ordinal);
        Assert.Contains("500", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 日志行滚动不越界()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");
        view.ApplyLogFiles([File("a.log")]);
        view.ApplyLogTail("a.log", Enumerable.Range(1, 30).Select(i => "第 " + i + " 行").ToArray(), false, 30);

        Assert.True(view.ScrollLogLines(1, 10));
        Assert.Equal(10, view.LogLineOffset);

        Assert.True(view.ScrollLogLines(100, 10));
        Assert.Equal(29, view.LogLineOffset);

        Assert.False(view.ScrollLogLines(100, 10));
        Assert.Equal(29, view.LogLineOffset);

        Assert.True(view.ScrollLogLines(-100, 10));
        Assert.Equal(0, view.LogLineOffset);
    }

    [Fact]
    public void 完成项模式切换与填入()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");

        Assert.Equal(UiLogMode.Completed, view.ToggleMode());

        var items = new[]
        {
            new CompletedItem
            {
                OperationId = "op-2",
                Path = "b.txt",
                Side = "b",
                Action = "Copy",
                CompletedAtUtc = new DateTimeOffset(2026, 1, 2, 1, 0, 0, TimeSpan.Zero),
            },
            new CompletedItem
            {
                OperationId = "op-1",
                Path = "a.txt",
                Side = "a",
                Action = "DeleteToRecycle",
                CompletedAtUtc = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
            },
        };

        view.ApplyCompleted(items, totalCount: 12, truncated: true, note: "最近完成 2 项 / 共 12 项。");

        Assert.Equal(2, view.CompletedItems.Count);
        Assert.Equal(12, view.CompletedTotal);
        Assert.True(view.CompletedTruncated);
        Assert.Contains("12", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 完成项滚动不越界()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");
        view.ToggleMode();

        var items = Enumerable.Range(0, 30).Select(i => new CompletedItem
        {
            OperationId = "op-" + i,
            Path = "f" + i,
            Side = "a",
            Action = "Copy",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        }).ToArray();

        view.ApplyCompleted(items, 30, false, null);

        Assert.True(view.ScrollCompleted(1, 10));
        Assert.Equal(10, view.CompletedOffset);

        Assert.True(view.ScrollCompleted(100, 10));
        Assert.Equal(29, view.CompletedOffset);

        Assert.False(view.ScrollCompleted(100, 10));
        Assert.Equal(29, view.CompletedOffset);

        Assert.True(view.ScrollCompleted(-100, 10));
        Assert.Equal(0, view.CompletedOffset);
    }

    [Fact]
    public void 切回日志模式保留原模式状态()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");

        view.ToggleMode();
        Assert.Equal(UiLogMode.Completed, view.Mode);

        view.ToggleMode();
        Assert.Equal(UiLogMode.Logs, view.Mode);
    }

    [Fact]
    public void Host拒绝时错误行有内容()
    {
        var view = new UiLogView();
        view.Open("t1", "任务一");

        view.SetProblem("任务不存在：t1");

        Assert.Contains("任务不存在", view.Problem!, StringComparison.Ordinal);
        Assert.Null(view.Status);
    }
}
