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
}
