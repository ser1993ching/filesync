using System.Text;
using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 精简 UI 的 Host 侧契约：任务配置读写 + 完成项只读查询。
///
/// 重点守住：
/// <list type="number">
/// <item><b>写入前校验</b>：与 CLI 同一套 <see cref="TaskValidation"/>，非法配置不落盘；</item>
/// <item><b>写后回读</b>：保存成功后返回的是 Host 认可并回读确认的配置；</item>
/// <item><b>删除只删配置</b>：不删同步目录与任务状态数据；</item>
/// <item><b>完成项只读有界</b>：只重放 journal 的 OperationCompleted，最多返回 limit 条。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class HostTaskConfigTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public HostTaskConfigTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-taskconfig-" + Guid.NewGuid().ToString("N"));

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

    private TaskConfig NewConfig(string? taskId = null) => new()
    {
        TaskId = taskId ?? string.Empty,
        Name = "任务一",
        RootA = _rootA,
        RootB = _rootB,
        Direction = SyncDirection.TwoWay,
        ConflictPolicy = ConflictPolicy.KeepBoth,
        DeleteModeA = DeleteMode.Recycle,
        DeleteModeB = DeleteMode.Recycle,
        MaxTransferConcurrency = 2,
        AuditIntervalText = "24h",
        AuditMaxRuns = 24,
        Exclude = ["*.tmp", "build/"],
    };

    // ---------------------------------------------------------------- 保存 / 读取

    [Fact]
    public void 保存新配置_生成任务id并回读一致()
    {
        var service = new TaskConfigService(_dataRoot);

        var saved = service.Save(NewConfig(), out var created);

        Assert.True(created);
        Assert.False(string.IsNullOrWhiteSpace(saved.TaskId));
        Assert.Equal("任务一", saved.Name);
        Assert.Equal(Path.GetFullPath(_rootA), saved.RootA);
        Assert.Equal(Path.GetFullPath(_rootB), saved.RootB);
        Assert.Equal(2, saved.MaxTransferConcurrency);
        Assert.Equal("24h", saved.AuditIntervalText);
        Assert.Equal(24, saved.AuditMaxRuns);
        Assert.Equal(["*.tmp", "build/"], saved.Exclude);

        var loaded = service.Get(saved.TaskId);

        Assert.Equal(saved.TaskId, loaded.TaskId);
        Assert.Equal(saved.Name, loaded.Name);
        Assert.Equal(saved.RootA, loaded.RootA);
        Assert.Equal(saved.RootB, loaded.RootB);
        Assert.Equal(saved.Direction, loaded.Direction);
        Assert.Equal(saved.ConflictPolicy, loaded.ConflictPolicy);
        Assert.Equal(saved.MaxTransferConcurrency, loaded.MaxTransferConcurrency);
        Assert.Equal(saved.AuditIntervalText, loaded.AuditIntervalText);
        Assert.Equal(saved.AuditMaxRuns, loaded.AuditMaxRuns);
        Assert.Equal(saved.Exclude, loaded.Exclude);
        Assert.Single(new TaskStore(_dataRoot).Load());
    }

    [Fact]
    public void 更新已有配置_保留任务id并落盘()
    {
        var service = new TaskConfigService(_dataRoot);
        var saved = service.Save(NewConfig(), out _);

        var updated = service.Save(
            saved with
            {
                Name = "改名",
                Direction = SyncDirection.OneWayToB,
                DeleteModeA = DeleteMode.Permanent,
                AcknowledgeUnrecoverableDeletes = true,
                Exclude = ["*.log"],
            },
            out var created);

        Assert.False(created);
        Assert.Equal(saved.TaskId, updated.TaskId);
        Assert.Equal("改名", updated.Name);
        Assert.Equal(SyncDirection.OneWayToB, updated.Direction);
        Assert.Equal(DeleteMode.Permanent, updated.DeleteModeA);
        Assert.True(updated.AcknowledgeUnrecoverableDeletes);
        Assert.Equal(["*.log"], updated.Exclude);
    }

    [Fact]
    public void 非法配置被拒绝_且不落盘()
    {
        var service = new TaskConfigService(_dataRoot);

        var bad = NewConfig() with { Exclude = ["../escape"] };

        Assert.Throws<TaskConfigurationException>(() => service.Save(bad, out _));
        Assert.Empty(new TaskStore(_dataRoot).Load());
    }

    [Fact]
    public void 永久删除未承认被拒绝()
    {
        var service = new TaskConfigService(_dataRoot);

        var bad = NewConfig() with
        {
            DeleteModeA = DeleteMode.Permanent,
            AcknowledgeUnrecoverableDeletes = false,
        };

        var error = Assert.Throws<TaskConfigurationException>(() => service.Save(bad, out _));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.Empty(new TaskStore(_dataRoot).Load());
    }

    [Fact]
    public void 审计间隔非法被拒绝()
    {
        var service = new TaskConfigService(_dataRoot);

        var bad = NewConfig() with { AuditIntervalText = "不是时间" };

        Assert.Throws<TaskConfigurationException>(() => service.Save(bad, out _));
        Assert.Empty(new TaskStore(_dataRoot).Load());
    }

    [Fact]
    public void 本地路径不允许设凭据目标()
    {
        var service = new TaskConfigService(_dataRoot);

        var bad = NewConfig() with { CredentialTargetA = "\\\\server\\share" };

        var error = Assert.Throws<TaskConfigurationException>(() => service.Save(bad, out _));
        Assert.Contains("凭据", error.Message, StringComparison.Ordinal);
        Assert.Empty(new TaskStore(_dataRoot).Load());
    }

    [Fact]
    public void 读取不存在的任务报可读错误()
    {
        var service = new TaskConfigService(_dataRoot);

        var error = Assert.Throws<TaskConfigurationException>(() => service.Get("nope"));
        Assert.Contains("任务不存在", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 删除只删配置_不删同步目录()
    {
        var service = new TaskConfigService(_dataRoot);
        var saved = service.Save(NewConfig(), out _);
        var file = Path.Combine(_rootA, "keep.txt");
        File.WriteAllText(file, "keep", new UTF8Encoding(false));

        var message = service.Delete(saved.TaskId);

        Assert.Contains("同步目录", message, StringComparison.Ordinal);
        Assert.Null(new TaskStore(_dataRoot).Find(saved.TaskId));
        Assert.True(File.Exists(file));
        Assert.Throws<TaskConfigurationException>(() => service.Delete(saved.TaskId));
    }

    // ---------------------------------------------------------------- 完成项

    [Fact]
    public async Task 完成项_从journal读最近记录_新到旧且有界()
    {
        var service = new TaskConfigService(_dataRoot);
        var saved = service.Save(NewConfig(), out _);

        var journalPath = Path.Combine(_dataRoot, "tasks", saved.TaskId, "journal", "state.log");
        using (var journal = new JournalStateStore(journalPath))
        {
            await journal.InitializeAsync(CancellationToken.None);

            for (var i = 1; i <= 3; i++)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Action = "Copy",
                    OperationId = "op-" + i,
                    Path = "f" + i + ".txt",
                    Side = "b",
                });

                await journal.AppendAsync(
                    StateRecordType.OperationCompleted,
                    saved.TaskId,
                    payload,
                    CancellationToken.None);
            }
        }

        var centers = new TaskCenterService(_dataRoot);

        var (items, total, truncated, note) = await centers.ListCompletedItemsAsync(
            saved.TaskId,
            limit: 2,
            CancellationToken.None);

        Assert.Equal(3, total);
        Assert.True(truncated);
        Assert.Equal(2, items.Count);
        Assert.Equal("op-3", items[0].OperationId);
        Assert.Equal("op-2", items[1].OperationId);
        Assert.Equal("f3.txt", items[0].Path);
        Assert.Equal("Copy", items[0].Action);
        Assert.Equal("b", items[0].Side);
        Assert.Contains("2", note, StringComparison.Ordinal);
        Assert.Contains("3", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 完成项_没有journal时返回空列表()
    {
        var service = new TaskConfigService(_dataRoot);
        var saved = service.Save(NewConfig(), out _);
        var centers = new TaskCenterService(_dataRoot);

        var (items, total, truncated, note) = await centers.ListCompletedItemsAsync(
            saved.TaskId,
            limit: 10,
            CancellationToken.None);

        Assert.Empty(items);
        Assert.Equal(0, total);
        Assert.False(truncated);
        Assert.Contains("还没有完成项", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 完成项_任务不存在时报错而不是返回空()
    {
        var centers = new TaskCenterService(_dataRoot);

        await Assert.ThrowsAsync<TaskConfigurationException>(
            async () => await centers.ListCompletedItemsAsync("nope", 10, CancellationToken.None));
    }

    // ---------------------------------------------------------------- IPC 分发

    [Fact]
    public async Task IPC_保存读取删除配置与列完成项()
    {
        var host = new SessionHost(
            PagedTaskQuery.ForDataRoot(_dataRoot),
            onShutdownRequested: null,
            runs: null,
            centers: new TaskCenterService(_dataRoot),
            settings: null,
            recycle: null,
            configs: new TaskConfigService(_dataRoot));

        var save = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig() }),
            CancellationToken.None);

        var saveResponse = Assert.IsType<SaveTaskConfigResponse>(save.Response);
        Assert.True(saveResponse.Ok);
        Assert.True(saveResponse.Created);
        Assert.NotNull(saveResponse.Config);
        var taskId = saveResponse.Config!.TaskId;

        var get = await host.DispatchAsync(
            IpcProtocol.Serialize(new GetTaskConfigRequest { TaskId = taskId }),
            CancellationToken.None);

        var getResponse = Assert.IsType<GetTaskConfigResponse>(get.Response);
        Assert.True(getResponse.Ok);
        Assert.Equal(taskId, getResponse.Config!.TaskId);

        var completed = await host.DispatchAsync(
            IpcProtocol.Serialize(new ListCompletedItemsRequest { TaskId = taskId, Limit = 10 }),
            CancellationToken.None);

        var completedResponse = Assert.IsType<ListCompletedItemsResponse>(completed.Response);
        Assert.True(completedResponse.Ok);
        Assert.Empty(completedResponse.Items);

        var delete = await host.DispatchAsync(
            IpcProtocol.Serialize(new DeleteTaskRequest { TaskId = taskId }),
            CancellationToken.None);

        var deleteResponse = Assert.IsType<DeleteTaskResponse>(delete.Response);
        Assert.True(deleteResponse.Ok);
        Assert.Null(new TaskStore(_dataRoot).Find(taskId));
    }

    [Fact]
    public async Task IPC_未装配服务时明确回不支持()
    {
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot));

        var response = await host.DispatchAsync(
            IpcProtocol.Serialize(new SaveTaskConfigRequest { Config = NewConfig() }),
            CancellationToken.None);

        var saveResponse = Assert.IsType<SaveTaskConfigResponse>(response.Response);
        Assert.False(saveResponse.Ok);
        Assert.Contains("未装配", saveResponse.Error!, StringComparison.Ordinal);
    }
}
