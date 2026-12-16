using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;

namespace FileSync.Tests;

/// <summary>
/// T4.3 首次同步三段式（预览 → 决策 → 执行）的 Host 侧验收。
///
/// 覆盖三条主线：
/// <list type="number">
/// <item><b>预览</b>：只读跑一轮，给出分类统计与分页差异；</item>
/// <item><b>闸门</b>：预览之后数据变了 → <b>拒绝执行</b>，一个字节都不写；</item>
/// <item><b>策略面</b>：引擎尚未实现的策略必须<b>明确拒绝</b>，不能假装执行。</item>
/// </list>
///
/// 用真实 NTFS 临时目录 + 真实端点：假端点「通过」而真实实现失败已经发生过（WORKLOG 坑 #14）。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class HostPreviewRunTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public HostPreviewRunTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-preview-" + Guid.NewGuid().ToString("N"));

        _dataRoot = Path.Combine(_basePath, "data");
        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_basePath))
                {
                    Directory.Delete(_basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 预览

    [Fact]
    public async Task 预览_只读跑完_给出分类统计与差异页()
    {
        WriteFile(_rootA, "a1.txt", "alpha");
        WriteFile(_rootA, "a2.txt", "beta");
        WriteFile(_rootB, "b1.txt", "gamma");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        Assert.True(started.Ok, started.Error);
        Assert.True(started.Accepted);
        Assert.NotNull(started.RunId);

        var progress = await WaitForFinishAsync(manager, started.RunId!);

        Assert.Equal(IpcRunPhase.Completed, progress.Phase);
        Assert.Null(progress.Error);

        var summary = Assert.IsType<PreviewSummary>(progress.Preview);
        Assert.Equal(2, summary.OnlyOnACount);
        Assert.Equal(1, summary.OnlyOnBCount);
        Assert.Equal(3, summary.TotalPaths);
        Assert.False(string.IsNullOrEmpty(summary.Fingerprint));

        // 差异页：只给一页，但总数是全量的。
        var page = await manager.GetPreviewPageAsync(started.RunId!, 0, 50, CancellationToken.None);
        Assert.NotNull(page);
        Assert.Equal(3, page!.Value.Page.TotalCount);
        Assert.Equal(3, page.Value.Page.Items.Count);

        // ★ 预览是只读的：B 侧一个文件都不该多。
        Assert.False(File.Exists(Path.Combine(_rootB, "a1.txt")));
        Assert.False(File.Exists(Path.Combine(_rootB, "a2.txt")));
    }

    [Fact]
    public async Task 预览_分页只给一页_不给全量()
    {
        for (var i = 0; i < 7; i++)
        {
            WriteFile(_rootA, $"f{i}.txt", "x" + i);
        }

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        await WaitForFinishAsync(manager, started.RunId!);

        var page = await manager.GetPreviewPageAsync(started.RunId!, 0, 2, CancellationToken.None);

        Assert.NotNull(page);
        Assert.Equal(2, page!.Value.Page.Items.Count);
        Assert.Equal(7, page.Value.Page.TotalCount);
    }

    [Fact]
    public async Task 数据没变_两次预览的指纹相同_否则执行会被永远拒绝()
    {
        WriteFile(_rootA, "a1.txt", "alpha");
        WriteFile(_rootB, "b1.txt", "beta");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var first = manager.StartPreview("t1");
        var firstProgress = await WaitForFinishAsync(manager, first.RunId!);

        var second = manager.StartPreview("t1");
        var secondProgress = await WaitForFinishAsync(manager, second.RunId!);

        // ★ 指纹必须只由**内容**决定：否则「预览 → 执行」永远会被过期闸门挡住。
        Assert.Equal(
            firstProgress.Preview!.Fingerprint,
            secondProgress.Preview!.Fingerprint);
    }

    [Fact]
    public async Task 内容变了_指纹必须变()
    {
        WriteFile(_rootA, "a1.txt", "alpha");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var first = manager.StartPreview("t1");
        var firstProgress = await WaitForFinishAsync(manager, first.RunId!);

        WriteFile(_rootA, "a1.txt", "alpha-改过了");

        var second = manager.StartPreview("t1");
        var secondProgress = await WaitForFinishAsync(manager, second.RunId!);

        Assert.NotEqual(
            firstProgress.Preview!.Fingerprint,
            secondProgress.Preview!.Fingerprint);
    }

    // ---------------------------------------------------------------- 闸门

    [Fact]
    public async Task 预览之后数据变了_执行被拒绝_一个字节都不写()
    {
        WriteFile(_rootA, "a1.txt", "alpha");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        var progress = await WaitForFinishAsync(manager, started.RunId!);

        var fingerprint = progress.Preview!.Fingerprint;

        // 预览之后数据变了：这就是「按旧清单执行破坏性操作」的场景。
        WriteFile(_rootA, "a2.txt", "beta");

        var sync = manager.StartSync("t1", started.RunId!, fingerprint, IpcDecision.KeepBoth);
        Assert.True(sync.Ok, sync.Error);
        Assert.NotNull(sync.RunId);

        var executed = await WaitForFinishAsync(manager, sync.RunId!);

        Assert.Equal(IpcRunPhase.Failed, executed.Phase);
        Assert.Contains("预览已过期", executed.Error!, StringComparison.Ordinal);

        // ★ 最关键的一条：被拒绝的这一轮不许写任何东西。
        Assert.False(File.Exists(Path.Combine(_rootB, "a1.txt")));
        Assert.False(File.Exists(Path.Combine(_rootB, "a2.txt")));
    }

    [Fact]
    public async Task 预览之后数据没变_执行成功_文件落到对侧()
    {
        WriteFile(_rootA, "a1.txt", "alpha");
        WriteFile(_rootB, "b1.txt", "beta");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        var progress = await WaitForFinishAsync(manager, started.RunId!);

        var sync = manager.StartSync("t1", started.RunId!, progress.Preview!.Fingerprint, IpcDecision.KeepBoth);
        Assert.True(sync.Ok, sync.Error);

        var executed = await WaitForFinishAsync(manager, sync.RunId!);

        Assert.Equal(IpcRunPhase.Completed, executed.Phase);
        Assert.Null(executed.Error);
        Assert.True(File.Exists(Path.Combine(_rootB, "a1.txt")));
        Assert.True(File.Exists(Path.Combine(_rootA, "b1.txt")));
    }

    [Fact]
    public async Task 提交的指纹与预览不一致_直接拒绝_不启动运行()
    {
        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        Assert.True(started.Ok);

        // 等预览跑完：否则拒的理由会是「预览尚未完成」而不是指纹不符。
        await WaitForFinishAsync(manager, started.RunId!);

        var sync = manager.StartSync("t1", started.RunId!, "不是本次预览的指纹", IpcDecision.KeepBoth);

        Assert.False(sync.Ok);
        Assert.Contains("指纹", sync.Error!, StringComparison.Ordinal);
        Assert.Null(sync.RunId);
    }

    // ---------------------------------------------------------------- 策略面

    [Theory]
    [InlineData(IpcDecision.PreferA)]
    [InlineData(IpcDecision.PreferB)]
    [InlineData(IpcDecision.NewOnly)]
    public void 引擎尚未实现的策略_明确拒绝_不假装执行(IpcDecision decision)
    {
        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        var sync = manager.StartSync("t1", started.RunId!, "whatever", decision);

        Assert.False(sync.Ok);
        Assert.Contains("尚未在引擎中实现", sync.Error!, StringComparison.Ordinal);
        Assert.Null(sync.RunId);
    }

    [Fact]
    public void 不同步_不启动运行_也不写任何东西()
    {
        WriteFile(_rootA, "a1.txt", "alpha");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        var sync = manager.StartSync("t1", started.RunId!, "whatever", IpcDecision.Skip);

        Assert.True(sync.Ok);
        Assert.False(sync.Accepted);
        Assert.Null(sync.RunId);
        Assert.False(File.Exists(Path.Combine(_rootB, "a1.txt")));
    }

    // ---------------------------------------------------------------- IPC 层

    [Fact]
    public async Task 管道_不认识的任务_回可读应答而不是断连接()
    {
        using var manager = new SyncRunManager(_dataRoot);
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, manager);

        var (response, shutdown) = await host.DispatchAsync(
            "{\"kind\":\"StartPreview\",\"taskId\":\"不存在\"}",
            CancellationToken.None);

        Assert.False(shutdown);
        Assert.False(response.Ok);
        Assert.Contains("不存在", response.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 管道_未知运行号_回可读应答()
    {
        using var manager = new SyncRunManager(_dataRoot);
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, manager);

        var (progress, _) = await host.DispatchAsync(
            "{\"kind\":\"GetRunProgress\",\"runId\":\"run-nope\"}",
            CancellationToken.None);

        Assert.False(progress.Ok);
        Assert.Contains("run-nope", progress.Error!, StringComparison.Ordinal);

        var (page, _) = await host.DispatchAsync(
            "{\"kind\":\"GetPreviewPage\",\"runId\":\"run-nope\",\"offset\":0,\"limit\":10}",
            CancellationToken.None);

        Assert.False(page.Ok);
    }

    [Fact]
    public async Task 管道_预览命令的应答带运行号()
    {
        WriteFile(_rootA, "a1.txt", "alpha");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, manager);

        var (response, _) = await host.DispatchAsync(
            "{\"kind\":\"StartPreview\",\"taskId\":\"t1\"}",
            CancellationToken.None);

        Assert.True(response.Ok, response.Error);

        var preview = JsonSerializer.Deserialize<StartPreviewResponse>(
            IpcProtocol.Serialize(response),
            IpcProtocol.Options);

        Assert.NotNull(preview);
        Assert.True(preview!.Accepted);
        Assert.False(string.IsNullOrEmpty(preview.RunId));
    }

    // ---------------------------------------------------------------- 夹具

    private void CreateTask(string taskId)
    {
        var store = new TaskStore(_dataRoot);

        store.Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = "预览测试",
            RootA = _rootA,
            RootB = _rootB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
    }

    private static async Task<RunProgress> WaitForFinishAsync(SyncRunManager manager, string runId)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            var progress = manager.GetProgress(runId);

            if (progress is not null && progress.Finished)
            {
                return progress;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"运行 {runId} 在 30 秒内没有结束。");
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new System.Text.UTF8Encoding(false));
        File.SetLastWriteTimeUtc(absolute, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }
}
