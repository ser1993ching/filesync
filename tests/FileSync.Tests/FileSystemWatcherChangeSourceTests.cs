using FileSync.Abstractions.Changes;
using FileSync.Platform.Windows.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// FSW 变化源（阶段 3 T3.1）。
///
/// 用真实目录 + 真实 FileSystemWatcher：合成事件源「通过」而真实实现收不到事件，
/// 这种退化在别处已经发生过（WORKLOG 坑 #14）。
///
/// 这些用例守两条纪律：
/// <list type="bullet">
/// <item>事件**能**到达消费者（提示不是「发出去就没了」）；</item>
/// <item>事件**塞不下**时必须变成 Overflow 提示（丢事件可以，假装没丢不行）。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class FileSystemWatcherChangeSourceTests : IDisposable
{
    private readonly string _root;

    public FileSystemWatcherChangeSourceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-fsw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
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
            // 清理失败不影响结论。
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 新建文件_产出_created_提示_路径是端点内相对路径()
    {
        using var source = new FileSystemWatcherChangeSource(new FileSystemWatcherChangeSourceOptions
        {
            RootPath = _root,
        });

        await source.StartAsync(CancellationToken.None);

        await File.WriteAllTextAsync(Path.Combine(_root, "hello.txt"), "hi");

        var hints = await CollectAsync(source, count: 1, timeout: TimeSpan.FromSeconds(20));

        Assert.Contains(hints, hint => hint.Kind == ChangeHintKind.Created && hint.Path.Value == "hello.txt");
        Assert.Equal("fsw:" + Path.GetFullPath(_root), hints[0].Source);
    }

    [Fact]
    public async Task 事件塞不下时_必须产出_overflow_提示_不许静默丢弃()
    {
        using var source = new FileSystemWatcherChangeSource(new FileSystemWatcherChangeSourceOptions
        {
            RootPath = _root,

            // 容量 1：第二个事件就塞不下 → 必然溢出。
            QueueCapacity = 1,
        });

        await source.StartAsync(CancellationToken.None);

        // 先造事件、**不消费**：队列塞满后再来的事件只能走溢出路径。
        for (var i = 0; i < 8; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_root, $"f{i}.txt"), "x");
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);

        while (source.DroppedCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(source.DroppedCount > 0, "队列应当溢出（容量 1、8 个事件、无人消费）。");

        var hints = await CollectAsync(source, count: 1, timeout: TimeSpan.FromSeconds(20));

        Assert.Contains(hints, hint => hint.Kind == ChangeHintKind.Overflow);

        // 溢出的含义是「必须对账」——这是上层强制全量扫描的唯一依据。
        Assert.All(
            hints.Where(hint => hint.Kind == ChangeHintKind.Overflow),
            hint => Assert.True(hint.RequiresReconcile));
    }

    [Fact]
    public void unc_路径被明确拒绝_不给用户一个看着在监控其实可能一直丢事件的东西()
    {
        var exception = Assert.Throws<NotSupportedException>(
            () => new FileSystemWatcherChangeSource(new FileSystemWatcherChangeSourceOptions
            {
                RootPath = @"\\192.168.1.101\filesync\none",
            }));

        Assert.Contains("T3.3", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 事件源自报不可信()
    {
        using var source = new FileSystemWatcherChangeSource(new FileSystemWatcherChangeSourceOptions
        {
            RootPath = _root,
        });

        // FSW 会丢事件（缓冲区溢出、网络路径不支持、监视被系统撤销），
        // 因此引擎永远不能靠它推断「没有变化」。
        Assert.False(source.IsReliable);
    }

    /// <summary>在超时内收集若干条提示。</summary>
    private static async Task<List<ChangeHint>> CollectAsync(
        FileSystemWatcherChangeSource source,
        int count,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var hints = new List<ChangeHint>();

        try
        {
            await foreach (var hint in source.WatchAsync(cts.Token))
            {
                hints.Add(hint);

                if (hints.Count >= count)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 超时：把已经收到的交回去，断言会自己说明问题。
        }

        return hints;
    }

    [Fact]
    public void 默认内部缓冲是16KB_L3收窄_且仍是可配的()
    {
        // L3（WORKLOG §151.5）：缓冲是常驻非托管提交，64 KB → 16 KB；
        // 溢出方向是安全的（Overflow 提示 → 对账），需要更大缓冲的调用方显式给。
        Assert.Equal(16 * 1024, new FileSystemWatcherChangeSourceOptions { RootPath = _root }.InternalBufferSize);
        Assert.Equal(64 * 1024, new FileSystemWatcherChangeSourceOptions { RootPath = _root, InternalBufferSize = 64 * 1024 }.InternalBufferSize);
    }
}
