using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Commands;
using FileSync.Host.Ipc;

namespace FileSync.Tests;

/// <summary>
/// 排除规则的 Host 侧验收（T4.5）：设置服务、CLI、预览分类、管道。
///
/// 三条纪律：
/// <list type="number">
/// <item><b>写入前校验</b>：写法非法 → 拒绝且**什么都不写</b>；</item>
/// <item><b>写完回读确认</b>：读回来的规则必须与写进去的一致；</item>
/// <item><b>排除项在预览里如实列出</b>（分类 = 排除项），不能静默消失。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class ExcludeSettingsTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public ExcludeSettingsTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-excludes-" + Guid.NewGuid().ToString("N"));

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

    // ---------------------------------------------------------------- 设置服务

    [Fact]
    public void 设置服务_新增规则_写进任务清单并能读回来()
    {
        CreateTask("t1");

        var service = new TaskSettingsService(_dataRoot);

        var (settings, error) = service.AddExcludeRule("t1", "*.tmp");

        Assert.Null(error);
        Assert.NotNull(settings);
        Assert.Equal(["*.tmp"], settings!.ExcludeRules);

        // 回读确认：清单里真的有。
        Assert.Equal(["*.tmp"], new TaskStore(_dataRoot).Find("t1")!.Exclude);
    }

    [Fact]
    public void 设置服务_非法写法_拒绝且什么都不写()
    {
        CreateTask("t1");

        var service = new TaskSettingsService(_dataRoot);

        var (settings, error) = service.AddExcludeRule("t1", "../escape");

        Assert.Null(settings);
        Assert.NotNull(error);
        Assert.Contains("'.' 或 '..'", error!, StringComparison.Ordinal);

        // ★ 拒绝时**不能**有任何写入。
        Assert.Empty(new TaskStore(_dataRoot).Find("t1")!.Exclude);
    }

    [Fact]
    public void 设置服务_重复新增是幂等的()
    {
        CreateTask("t1");

        var service = new TaskSettingsService(_dataRoot);

        service.AddExcludeRule("t1", "build/");
        var (settings, error) = service.AddExcludeRule("t1", "build/");

        Assert.Null(error);
        Assert.Single(settings!.ExcludeRules);
    }

    [Fact]
    public void 设置服务_删除规则_只删指定的那条()
    {
        CreateTask("t1");

        var service = new TaskSettingsService(_dataRoot);

        service.AddExcludeRule("t1", "*.tmp");
        service.AddExcludeRule("t1", "build/");

        var (settings, error) = service.RemoveExcludeRule("t1", "*.tmp");

        Assert.Null(error);
        Assert.Equal(["build/"], settings!.ExcludeRules);

        // 删不存在的规则 → 可读失败，**不写**。
        var (missing, missingError) = service.RemoveExcludeRule("t1", "不存在");

        Assert.Null(missing);
        Assert.NotNull(missingError);
        Assert.Equal(["build/"], new TaskStore(_dataRoot).Find("t1")!.Exclude);
    }

    [Fact]
    public void 设置服务_读设置_包含排除规则()
    {
        CreateTask("t1");

        var service = new TaskSettingsService(_dataRoot);
        service.AddExcludeRule("t1", "node_modules/");

        var settings = service.GetSettings("t1");

        Assert.Equal("t1", settings.TaskId);
        Assert.Equal(["node_modules/"], settings.ExcludeRules);
    }

    // ---------------------------------------------------------------- CLI

    [Fact]
    public void CLI_建任务时可以带排除规则()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(output, error, json: false, _dataRoot);

        var exit = TaskCommands.Run(context,
        [
            "add",
            "--name", "带排除的任务",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--exclude", "*.tmp",
            "--exclude", "build/",
        ]);

        Assert.Equal(0, exit);

        var definition = new TaskStore(_dataRoot).Load().Single();

        Assert.Equal(["*.tmp", "build/"], definition.Exclude);
    }

    [Fact]
    public void CLI_排除规则写法非法_退出码2且不建任务()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(output, error, json: false, _dataRoot);

        var exit = TaskCommands.Run(context,
        [
            "add",
            "--name", "坏规则",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--exclude", "../escape",
        ]);

        Assert.Equal(2, exit);
        Assert.Empty(new TaskStore(_dataRoot).Load());
    }

    // ---------------------------------------------------------------- 预览分类

    [Fact]
    public async Task 预览_排除项进排除项分类_不静默消失()
    {
        File.WriteAllText(Path.Combine(_rootA, "keep.txt"), "keep", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_rootA, "skip.tmp"), "skip", new System.Text.UTF8Encoding(false));

        CreateTask("t1");
        new TaskSettingsService(_dataRoot).AddExcludeRule("t1", "*.tmp");

        using var manager = new SyncRunManager(_dataRoot);

        var started = manager.StartPreview("t1");
        Assert.True(started.Ok, started.Error);

        RunProgress progress = null!;

        for (var attempt = 0; attempt < 600; attempt++)
        {
            progress = manager.GetProgress(started.RunId!)!;

            if (progress.Finished)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.Equal(IpcRunPhase.Completed, progress.Phase);

        var summary = progress.Preview!;

        Assert.Equal(1, summary.ExcludedCount);
        Assert.Equal(1, summary.OnlyOnACount);

        // 差异页里要能看见那条被排除的路径。
        var page = await manager.GetPreviewPageAsync(started.RunId!, 0, 50, CancellationToken.None);

        Assert.NotNull(page);

        var excluded = Assert.Single(page!.Value.Page.Items, item => item.Category == PreviewCategory.Excluded);

        Assert.Equal("skip.tmp", excluded.Path);
    }

    // ---------------------------------------------------------------- 管道

    [Fact]
    public async Task 管道_增删排除规则能往返()
    {
        CreateTask("t1");

        var settings = new TaskSettingsService(_dataRoot);
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, null, null, settings);

        var (added, _) = await host.DispatchAsync(
            "{\"kind\":\"AddExcludeRule\",\"taskId\":\"t1\",\"pattern\":\"*.tmp\"}",
            CancellationToken.None);

        Assert.True(added.Ok, added.Error);
        Assert.Equal(["*.tmp"], new TaskStore(_dataRoot).Find("t1")!.Exclude);

        var (removed, _) = await host.DispatchAsync(
            "{\"kind\":\"RemoveExcludeRule\",\"taskId\":\"t1\",\"pattern\":\"*.tmp\"}",
            CancellationToken.None);

        Assert.True(removed.Ok, removed.Error);
        Assert.Empty(new TaskStore(_dataRoot).Find("t1")!.Exclude);
    }

    [Fact]
    public async Task 管道_非法规则_回可读失败()
    {
        CreateTask("t1");

        var settings = new TaskSettingsService(_dataRoot);
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, null, null, settings);

        var (response, _) = await host.DispatchAsync(
            "{\"kind\":\"AddExcludeRule\",\"taskId\":\"t1\",\"pattern\":\"../escape\"}",
            CancellationToken.None);

        Assert.False(response.Ok);
        Assert.Contains("排除规则", response.Error!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 夹具

    private void CreateTask(string taskId)
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = "排除规则测试",
            RootA = _rootA,
            RootB = _rootB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
    }
}
