using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;

namespace FileSync.Tests;

/// <summary>
/// T4.4 三个中心的 Host 侧验收：冲突中心 / 恢复中心 / 日志。
///
/// 三条主线：
/// <list type="number">
/// <item><b>冲突中心</b>：给出冲突清单 +「当前策略下实际会怎么做」，
/// 并说清哪些策略引擎没实现（不许暗示 PreferA 可用）；</item>
/// <item><b>恢复中心</b>：<b>只读</b> —— 看一下不能改变任何东西；</item>
/// <item><b>日志</b>：列文件、读尾部，并且**不许越界读文件</b>。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class HostCenterTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public HostCenterTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-centers-" + Guid.NewGuid().ToString("N"));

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

    // ---------------------------------------------------------------- 冲突中心

    [Fact]
    public async Task 冲突中心_给出冲突与实际会怎么做()
    {
        // 两侧同名不同内容、且没有基线 → 首轮冲突（KeepBoth 语义）。
        WriteFile(_rootA, "x.txt", "alpha");
        WriteFile(_rootB, "x.txt", "beta");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        var progress = await WaitForFinishAsync(manager, started.RunId!);

        Assert.Equal(1, progress.Preview!.ConflictCount);

        var conflicts = await manager.GetConflictsAsync(started.RunId!, 0, 50, CancellationToken.None);

        Assert.NotNull(conflicts);

        var entry = Assert.Single(conflicts!.Value.Page.Items);

        Assert.Equal("x.txt", entry.Path);
        Assert.Equal("b", entry.TargetSide);

        // ★ 冲突副本的名字要具体：用户要能自己去找那个文件。
        Assert.Equal("x.txt.filesync-conflict-b", entry.ConflictCopyName);
        Assert.Contains("x.txt.filesync-conflict-b", entry.ActualAction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 冲突中心_策略说明必须写清哪些不可用()
    {
        WriteFile(_rootA, "x.txt", "alpha");
        WriteFile(_rootB, "x.txt", "beta");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        await WaitForFinishAsync(manager, started.RunId!);

        var conflicts = await manager.GetConflictsAsync(started.RunId!, 0, 50, CancellationToken.None);

        Assert.NotNull(conflicts);

        var policy = conflicts!.Value.Policy;

        Assert.NotNull(policy);
        Assert.True(policy!.Available);
        Assert.Contains("KeepBoth", policy.Name, StringComparison.Ordinal);

        // ★ 不能暗示「以 A 为准」可用：引擎没实现，必须写明。
        Assert.Contains("以 A 为准", policy.Note, StringComparison.Ordinal);
        Assert.Contains("无语义", policy.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 冲突中心_没有冲突时给空页而不是报错()
    {
        WriteFile(_rootA, "only-a.txt", "alpha");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var started = manager.StartPreview("t1");
        await WaitForFinishAsync(manager, started.RunId!);

        var conflicts = await manager.GetConflictsAsync(started.RunId!, 0, 50, CancellationToken.None);

        Assert.NotNull(conflicts);
        Assert.Empty(conflicts!.Value.Page.Items);
        Assert.Equal(0, conflicts.Value.Page.TotalCount);
    }

    // ---------------------------------------------------------------- 恢复中心

    [Fact]
    public async Task 恢复中心_只读_看一下不会创建任何东西()
    {
        CreateTask("t1");

        var service = new TaskCenterService(_dataRoot);

        var (page, summary) = await service.GetRecoveryAsync("t1", 0, 50, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Equal(0, summary.PendingCount);

        // ★ 只读：查一次之后，任务状态目录**不应该**被凭空建出来。
        var stateRoot = Path.Combine(_dataRoot, "tasks", "t1");
        Assert.False(Directory.Exists(stateRoot));
    }

    [Fact]
    public async Task 恢复中心_没有遗留操作时_立即恢复是空操作()
    {
        CreateTask("t1");

        var service = new TaskCenterService(_dataRoot);

        var report = await service.RunRecoveryAsync("t1", CancellationToken.None);

        Assert.True(report.JournalHealthy);
        Assert.Equal(0, report.PendingCount);
        Assert.Equal(0, report.ManualCount);
        Assert.False(report.BaseAdvanced);
        Assert.Contains("恢复完成", report.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 恢复中心_未知任务_给可读失败()
    {
        var service = new TaskCenterService(_dataRoot);

        var error = await Assert.ThrowsAsync<TaskConfigurationException>(
            () => service.GetRecoveryAsync("不存在", 0, 50, CancellationToken.None));

        Assert.Contains("不存在", error.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 日志

    [Fact]
    public void 日志_列文件并读尾部()
    {
        CreateTask("t1");

        var logsDirectory = Path.Combine(_dataRoot, "tasks", "t1", "logs");
        Directory.CreateDirectory(logsDirectory);

        var lines = Enumerable.Range(1, 50).Select(i => "第 " + i + " 行").ToArray();
        File.WriteAllLines(Path.Combine(logsDirectory, "monitor.log"), lines, new System.Text.UTF8Encoding(false));

        var service = new TaskCenterService(_dataRoot);

        var (files, error) = service.ListLogs("t1");

        Assert.Null(error);
        Assert.Single(files);
        Assert.Equal("monitor.log", files[0].Name);
        Assert.True(files[0].LengthBytes > 0);

        var (tail, truncated, tailError) = service.GetLogTail("t1", "monitor.log", 10, CancellationToken.None);

        Assert.Null(tailError);
        Assert.Equal(10, tail.Count);
        Assert.Equal("第 41 行", tail[0]);
        Assert.Equal("第 50 行", tail[^1]);
        Assert.True(truncated);
    }

    [Fact]
    public void 日志_越界文件名一律拒绝()
    {
        CreateTask("t1");

        var secret = Path.Combine(_basePath, "secret.txt");
        File.WriteAllText(secret, "不该被读到", new System.Text.UTF8Encoding(false));

        var service = new TaskCenterService(_dataRoot);

        foreach (var name in new[] { "..\\..\\secret.txt", "../secret.txt", "sub\\monitor.log", "..", "." })
        {
            var (lines, truncated, error) = service.GetLogTail("t1", name, 10, CancellationToken.None);

            Assert.NotNull(error);
            Assert.Empty(lines);
            Assert.False(truncated);
        }
    }

    [Fact]
    public void 日志_不存在的文件给可读失败()
    {
        CreateTask("t1");

        var service = new TaskCenterService(_dataRoot);

        var (lines, truncated, error) = service.GetLogTail("t1", "nope.log", 10, CancellationToken.None);

        Assert.NotNull(error);
        Assert.Empty(lines);
        Assert.False(truncated);
    }

    // ---------------------------------------------------------------- IPC 层

    [Fact]
    public async Task 管道_冲突命令能往返()
    {
        WriteFile(_rootA, "x.txt", "alpha");
        WriteFile(_rootB, "x.txt", "beta");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1");

        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, manager);

        var (started, _) = await host.DispatchAsync(
            "{\"kind\":\"StartPreview\",\"taskId\":\"t1\"}",
            CancellationToken.None);

        Assert.True(started.Ok);

        var runId = JsonSerializer.Deserialize<StartPreviewResponse>(
            IpcProtocol.Serialize(started),
            IpcProtocol.Options)!.RunId;

        await WaitForFinishAsync(manager, runId!);

        var (conflicts, _) = await host.DispatchAsync(
            "{\"kind\":\"ListConflicts\",\"runId\":\"" + runId + "\",\"offset\":0,\"limit\":50}",
            CancellationToken.None);

        Assert.True(conflicts.Ok, conflicts.Error);
    }

    [Fact]
    public async Task 管道_日志命令能往返()
    {
        CreateTask("t1");

        var logsDirectory = Path.Combine(_dataRoot, "tasks", "t1", "logs");
        Directory.CreateDirectory(logsDirectory);
        File.WriteAllText(Path.Combine(logsDirectory, "a.log"), "hello", new System.Text.UTF8Encoding(false));

        var centers = new TaskCenterService(_dataRoot);
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot), null, null, centers);

        var (logs, _) = await host.DispatchAsync(
            "{\"kind\":\"ListLogs\",\"taskId\":\"t1\"}",
            CancellationToken.None);

        Assert.True(logs.Ok, logs.Error);

        var (tail, _) = await host.DispatchAsync(
            "{\"kind\":\"GetLogTail\",\"taskId\":\"t1\",\"fileName\":\"a.log\",\"lines\":10}",
            CancellationToken.None);

        Assert.True(tail.Ok, tail.Error);
    }

    // ---------------------------------------------------------------- 夹具

    private void CreateTask(string taskId)
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = "中心测试",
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
