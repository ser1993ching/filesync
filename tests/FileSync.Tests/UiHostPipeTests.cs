using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// UI ↔ Host 的**真实命名管道往返**（T4.3）。
///
/// 前面那些用例走的是 <c>SessionHost.DispatchAsync</c>（进程内），
/// 这一组走**真的管道**：UI 侧用 <see cref="HostBridge"/>（客户端），
/// Host 侧用 <see cref="SessionHost.RunAsync"/>（服务端）。
///
/// 为什么非要这一层：管道这一段有它自己的坑（连接是短连接、逐行读、连接后立刻关闭），
/// 进程内测不出来 —— 「Host 能解析」不等于「UI 能连上并读到应答」。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class UiHostPipeTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public UiHostPipeTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-pipe-" + Guid.NewGuid().ToString("N"));

        _dataRoot = Path.Combine(_basePath, "data");
        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_basePath))
            {
                Directory.Delete(_basePath, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 管道_任务列表能往返()
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = "t1",
            Name = "管道测试",
            RootA = _rootA,
            RootB = _rootB,
        });

        var pipeName = "FileSync.Test." + Guid.NewGuid().ToString("N");

        using var manager = new SyncRunManager(_dataRoot);
        using var stopping = new CancellationTokenSource();

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), stopping.Cancel, manager);
        var serving = host.RunAsync(pipeName, stopping.Token);

        try
        {
            var call = HostBridge.Call(new ListTasksRequest { Offset = 0, Limit = 50 }, pipeName);

            Assert.True(call.Ok, call.Error);

            var response = JsonSerializer.Deserialize<ListTasksResponse>(call.Line!, HostBridge.Json);

            Assert.NotNull(response);
            Assert.True(response!.Ok, response.Error);
            Assert.Single(response.Page.Items);
            Assert.Equal("t1", response.Page.Items[0].TaskId);
        }
        finally
        {
            await stopping.CancelAsync();
            await serving;
        }
    }

    [Fact]
    public async Task 管道_预览能往返_并拿到运行号()
    {
        File.WriteAllText(Path.Combine(_rootA, "a1.txt"), "alpha", new System.Text.UTF8Encoding(false));

        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = "t1",
            Name = "管道测试",
            RootA = _rootA,
            RootB = _rootB,
        });

        var pipeName = "FileSync.Test." + Guid.NewGuid().ToString("N");

        using var manager = new SyncRunManager(_dataRoot);
        using var stopping = new CancellationTokenSource();

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), stopping.Cancel, manager);
        var serving = host.RunAsync(pipeName, stopping.Token);

        try
        {
            var (response, error) = HostBridge.Send<StartPreviewResponse>(
                new StartPreviewRequest { TaskId = "t1" },
                pipeName);

            Assert.Null(error);
            Assert.NotNull(response);
            Assert.True(response!.Accepted);
            Assert.False(string.IsNullOrEmpty(response.RunId));

            // 进度轮询也要能走通（UI 就是这么刷新画面的）。
            RunProgress? progress = null;

            for (var attempt = 0; attempt < 200; attempt++)
            {
                var (poll, pollError) = HostBridge.Send<GetRunProgressResponse>(
                    new GetRunProgressRequest { RunId = response.RunId! },
                    pipeName);

                Assert.Null(pollError);
                Assert.NotNull(poll);

                progress = poll!.Progress;

                if (progress is { Finished: true })
                {
                    break;
                }

                await Task.Delay(50);
            }

            Assert.NotNull(progress);
            Assert.Equal(IpcRunPhase.Completed, progress!.Phase);
            Assert.NotNull(progress.Preview);
            Assert.Equal(1, progress.Preview!.OnlyOnACount);
        }
        finally
        {
            await stopping.CancelAsync();
            await serving;
        }
    }

    [Fact]
    public async Task 客户端读完就断开_服务端不能死_后续请求仍然通()
    {
        // ★ 回归用例（T4.3 发现的真 bug）：
        // UI 的连接是短连接（读完应答就关）。服务端在释放写缓冲时会再刷一次，
        // 而管道已被对端关闭 → IOException → 整个 IPC 服务死掉。
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = "t1",
            Name = "管道测试",
            RootA = _rootA,
            RootB = _rootB,
        });

        var pipeName = "FileSync.Test." + Guid.NewGuid().ToString("N");

        using var manager = new SyncRunManager(_dataRoot);
        using var stopping = new CancellationTokenSource();

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), stopping.Cancel, manager);
        var serving = host.RunAsync(pipeName, stopping.Token);

        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var call = HostBridge.Call(new ListTasksRequest { Offset = 0, Limit = 50 }, pipeName);

                Assert.True(call.Ok, call.Error);
            }
        }
        finally
        {
            await stopping.CancelAsync();
            await serving;
        }
    }

    [Fact]
    public async Task 管道_连不上时_UI拿到的是可读失败而不是崩溃()
    {
        // 故意用一条不存在的管道名。
        var call = HostBridge.Call(
            new ListTasksRequest { Offset = 0, Limit = 50 },
            "FileSync.Test." + Guid.NewGuid().ToString("N"),
            timeoutMs: 500);

        Assert.False(call.Ok);
        Assert.NotNull(call.Error);
        Assert.Contains("连不上", call.Error!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 连不上时，错误里必须写清「UI 找的是哪个管道名」和「怎么对齐」，
    /// 而不只是一句 <c>The operation has timed out</c>。
    ///
    /// ### 为什么值得专门测
    ///
    /// 「管道名对不上」「Host 根本没起」「Host 崩了」三种情况下，
    /// 底层异常全是 <c>The operation has timed out</c> —— **一字不差**。
    /// 人在调试时看到它，第一反应是去查 Host，而实际最常见的是用了 <c>--pipe</c>
    /// 却只给了一边。所以错误文案把名字拼出来就是可操作的线索。
    /// </summary>
    [Fact]
    public void 连不上时的错误包含管道名和解决方法()
    {
        var pipeName = "FileSync.Test." + Guid.NewGuid().ToString("N");

        var call = HostBridge.Call(
            new ListTasksRequest { Offset = 0, Limit = 50 },
            pipeName,
            timeoutMs: 300);

        Assert.False(call.Ok);

        // ① 把实际尝试的管道名说出来（不是笼统的「连不上 Host」）。
        Assert.Contains(pipeName, call.Error!, StringComparison.Ordinal);

        // ② 给出照着能做的下一步（ipc serve / --pipe 对齐）。
        Assert.Contains("ipc serve", call.Error!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 默认名（不传 <c>--pipe</c>）时，错误里要提示两边都不加 <c>--pipe</c> 是对的，
    /// 并给出 Host 侧的启动命令 —— 这是调试时最常见的入口。
    /// </summary>
    [Fact]
    public void 默认名连不上时提示先确认Host在跑()
    {
        // 默认名在这种情况下必然没人监听：这条测试独占一个临时用户名是不可能的，
        // 所以只断言文案，不断言「一定连不上」（真有机上恰好有 Host 时不至于假红）。
        var call = HostBridge.Call(new ListTasksRequest { Offset = 0, Limit = 50 }, null, timeoutMs: 300);

        if (call.Ok)
        {
            return;
        }

        Assert.Contains("ipc serve", call.Error!, StringComparison.Ordinal);
        Assert.Contains("--pipe", call.Error!, StringComparison.Ordinal);
    }

    /// <summary>
    /// ★ 同一条管道名起第二个 Host 时必须**给出人话**，而不是抛原始堆栈。
    ///
    /// 修之前：<c>SessionHost.RunAsync</c> 只 catch <c>UnauthorizedAccessException</c>，
    /// 而「名字已占用」抛的是 <c>IOException</c>（ERROR_PIPE_BUSY 231），
    /// 于是第二个 Host **未处理异常直接崩**，还先打了一句假的「已就绪」。
    /// </summary>
    [Fact]
    public async Task 同名管道起第二个Host_给出可读错误而不是崩溃()
    {
        var pipeName = "FileSync.Test." + Guid.NewGuid().ToString("N");

        using var manager = new SyncRunManager(_dataRoot);
        using var stopping = new CancellationTokenSource();

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), stopping.Cancel, manager);
        var serving = host.RunAsync(pipeName, stopping.Token);

        try
        {
            // 第二个 Host 去建同一条管道：必须是「可读异常」而不是崩。
            var ex = Assert.Throws<InvalidOperationException>(() => SessionHost.CreateServer(pipeName));

            Assert.Contains(pipeName, ex.Message, StringComparison.Ordinal);

            // 说清「谁占着」和「怎么办」，而不是只把英文内部消息丢出来。
            Assert.Contains("占用", ex.Message, StringComparison.Ordinal);
            Assert.Contains("--pipe", ex.Message, StringComparison.Ordinal);

            // 原来的服务不能因此受影响。
            var call = HostBridge.Call(new ListTasksRequest { Offset = 0, Limit = 50 }, pipeName);

            Assert.True(call.Ok, call.Error);
        }
        finally
        {
            await stopping.CancelAsync();
            await serving;
        }
    }

    /// <summary>
    /// <c>CreateServer</c> 建出来的管道必须真能接客（「先建管道、再宣布就绪」的前提）。
    ///
    /// 这是 <c>ipc serve</c> 新顺序的基础：只有能建成功的管道才配得上「已就绪」三个字。
    /// </summary>
    [Fact]
    public async Task CreateServer建出的管道可以服务_取消后不挂住()
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = "t1",
            Name = "先建管道",
            RootA = _rootA,
            RootB = _rootB,
        });

        var pipeName = "FileSync.Test." + Guid.NewGuid().ToString("N");

        using var manager = new SyncRunManager(_dataRoot);
        using var stopping = new CancellationTokenSource();

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), stopping.Cancel, manager);

        // 先建好（相当于 ipc serve 在宣布「已就绪」之前的动作）。
        var first = SessionHost.CreateServer(pipeName);
        var serving = host.RunAsync(pipeName, stopping.Token, first);

        try
        {
            var call = HostBridge.Call(new ListTasksRequest { Offset = 0, Limit = 50 }, pipeName);

            Assert.True(call.Ok, call.Error);

            var response = JsonSerializer.Deserialize<ListTasksResponse>(call.Line!, HostBridge.Json);

            Assert.NotNull(response);
            Assert.Single(response!.Page.Items);
        }
        finally
        {
            await stopping.CancelAsync();
            await serving;
        }
    }

    /// <summary>非法管道名在 <c>CreateServer</c> 这一层就被拦住（不必等到 accept）。</summary>
    [Fact]
    public void CreateServer拒绝非法管道名()
    {
        Assert.ThrowsAny<ArgumentException>(() => SessionHost.CreateServer(""));
        Assert.ThrowsAny<ArgumentException>(() => SessionHost.CreateServer("bad\\name"));
    }
}
