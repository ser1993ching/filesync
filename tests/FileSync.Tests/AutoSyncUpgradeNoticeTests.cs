using FileSync.Host;
using FileSync.Host.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// 首次升级提示（#40 第 10 步）。
///
/// 盯三件事：
/// <list type="number">
/// <item>只在「真的有老任务」时提示（全是用户自己配的任务就不用教）；</item>
/// <item><b>只提示一次</b>（标记文件），每次启动都弹是骚扰；</item>
/// <item>标记写不了不许抛异常（功能不受影响，只是可能多提示一次）。</item>
/// </list>
/// </summary>
[Trait("Category", "UnitTests")]
public sealed class AutoSyncUpgradeNoticeTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;

    public AutoSyncUpgradeNoticeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-notice-" + Guid.NewGuid().ToString("N")[..12]);
        _dataRoot = Path.Combine(_root, "data");

        Directory.CreateDirectory(_dataRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响断言。
        }
    }

    [Fact]
    public void 没有任务_不提示()
    {
        var notice = new AutoSyncUpgradeNotice(_dataRoot);

        Assert.Null(notice.Prepare([]));
    }

    [Fact]
    public void 全是用户自己配的任务_不提示()
    {
        var notice = new AutoSyncUpgradeNotice(_dataRoot);

        // 全是显式配置（true / false 都不是老任务）。
        Assert.Null(notice.Prepare([Task("t1", true), Task("t2", false)]));
    }

    [Fact]
    public void 有老任务_提示一次并说明几个()
    {
        var notice = new AutoSyncUpgradeNotice(_dataRoot);

        var text = notice.Prepare([Task("t1", null), Task("t2", null), Task("t3", true)]);

        Assert.NotNull(text);
        Assert.Contains("2", text!, StringComparison.Ordinal);
        Assert.Contains("自动同步", text!, StringComparison.Ordinal);

        // ★ 立刻就写了标记：即使托盘气泡没弹出来（没托盘），也不再反复尝试。
        Assert.True(notice.AlreadyNotified());
    }

    [Fact]
    public void 第二次调用_不再提示()
    {
        var notice = new AutoSyncUpgradeNotice(_dataRoot);

        Assert.NotNull(notice.Prepare([Task("t1", null)]));

        // 新进程（新的 notice 实例，读同一个标记文件）。
        var again = new AutoSyncUpgradeNotice(_dataRoot);

        Assert.Null(again.Prepare([Task("t1", null)]));
    }

    [Fact]
    public void 标记文件存在时_直接判定为已提示()
    {
        var notice = new AutoSyncUpgradeNotice(_dataRoot);

        Assert.False(notice.AlreadyNotified());

        notice.Prepare([Task("t1", null)]);

        Assert.True(notice.AlreadyNotified());
    }

    [Fact]
    public void 标记内容是人能看的_不是二进制()
    {
        var notice = new AutoSyncUpgradeNotice(_dataRoot);

        notice.Prepare([Task("t1", null)]);

        var marker = Path.Combine(_dataRoot, AutoSyncUpgradeNotice.MarkerFileName);

        Assert.True(File.Exists(marker));

        var content = File.ReadAllText(marker);

        Assert.Contains("1", content, StringComparison.Ordinal);
    }

    private static TaskDefinition Task(string taskId, bool? autoSync) => new()
    {
        TaskId = taskId,
        Name = taskId,
        RootA = "C:\\A",
        RootB = "C:\\B",
        AutoSync = autoSync,
    };
}
