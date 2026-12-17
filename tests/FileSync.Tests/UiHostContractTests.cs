using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host.Ipc;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// UI 与 Host 之间的**协议一致性**（T4.3）。
///
/// 两边各写各的序列化代码（UI 不引用 Host，Host 不引用 UI —— 分层门禁卡着），
/// 所以「字段名对不上」这种漂移**只能靠测试抓**，靠人看是看不出来的。
///
/// 这里做两个方向的往返：
/// <list type="number">
/// <item>UI 序列化的请求 → Host 的信封解析 → 必须是同一个请求类型、同一组字段；</item>
/// <item>Host 序列化的应答 → UI 的反序列化 → 字段必须原样回来。</item>
/// </list>
/// </summary>
public sealed class UiHostContractTests
{
    [Fact]
    public void 预览请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new StartPreviewRequest { TaskId = "t1" },
            typeof(StartPreviewRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var preview = Assert.IsType<StartPreviewRequest>(request);
        Assert.Equal("t1", preview.TaskId);
    }

    [Fact]
    public void 进度请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new GetRunProgressRequest { RunId = "run-1" },
            typeof(GetRunProgressRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var progress = Assert.IsType<GetRunProgressRequest>(request);
        Assert.Equal("run-1", progress.RunId);
    }

    [Fact]
    public void 预览页请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new GetPreviewPageRequest { RunId = "run-1", Offset = 20, Limit = 30 },
            typeof(GetPreviewPageRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var page = Assert.IsType<GetPreviewPageRequest>(request);
        Assert.Equal("run-1", page.RunId);
        Assert.Equal(20, page.Offset);
        Assert.Equal(30, page.Limit);
    }

    [Fact]
    public void 决策请求_UI序列化后Host能认出来_且策略不丢()
    {
        var json = JsonSerializer.Serialize(
            new StartSyncRequest
            {
                TaskId = "t1",
                PreviewRunId = "run-1",
                Fingerprint = "abc123",
                Decision = IpcDecision.KeepBoth,
            },
            typeof(StartSyncRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var sync = Assert.IsType<StartSyncRequest>(request);
        Assert.Equal("t1", sync.TaskId);
        Assert.Equal("run-1", sync.PreviewRunId);
        Assert.Equal("abc123", sync.Fingerprint);
        Assert.Equal(IpcDecision.KeepBoth, sync.Decision);
    }

    [Fact]
    public void 任务列表请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new ListTasksRequest { Offset = 0, Limit = 50 },
            typeof(ListTasksRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var list = Assert.IsType<ListTasksRequest>(request);
        Assert.Equal(0, list.Offset);
        Assert.Equal(50, list.Limit);
    }

    [Fact]
    public void 设置请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new GetTaskSettingsRequest { TaskId = "t1" },
            typeof(GetTaskSettingsRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var settings = Assert.IsType<GetTaskSettingsRequest>(request);
        Assert.Equal("t1", settings.TaskId);
    }

    [Fact]
    public void 增删排除规则请求_UI序列化后Host能认出来_且规则原文不丢()
    {
        var add = JsonSerializer.Serialize(
            new AddExcludeRuleRequest { TaskId = "t1", Pattern = "*.tmp" },
            typeof(AddExcludeRuleRequest),
            HostBridge.Json);

        var addRequest = Assert.IsType<AddExcludeRuleRequest>(ParseHost(add));

        Assert.Equal("t1", addRequest.TaskId);
        Assert.Equal("*.tmp", addRequest.Pattern);

        var remove = JsonSerializer.Serialize(
            new RemoveExcludeRuleRequest { TaskId = "t1", Pattern = "build/" },
            typeof(RemoveExcludeRuleRequest),
            HostBridge.Json);

        var removeRequest = Assert.IsType<RemoveExcludeRuleRequest>(ParseHost(remove));

        Assert.Equal("build/", removeRequest.Pattern);
    }

    [Fact]
    public void 设置应答_Host序列化后UI能读回来_排除规则不丢()
    {
        var response = new GetTaskSettingsResponse
        {
            Settings = new TaskSettings
            {
                TaskId = "t1",
                Name = "任务一",
                RootA = "C:\\A",
                RootB = "D:\\B",
                Direction = SyncDirection.TwoWay,
                ConflictPolicy = ConflictPolicy.KeepBoth,
                DeleteModeA = DeleteMode.Recycle,
                DeleteModeB = DeleteMode.Recycle,
                ExcludeRules = ["*.tmp", "build/"],
            },
        };

        var json = IpcProtocol.Serialize(response);

        var parsed = JsonSerializer.Deserialize<GetTaskSettingsResponse>(json, HostBridge.Json);

        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Settings);
        Assert.Equal(["*.tmp", "build/"], parsed.Settings!.ExcludeRules);
        Assert.Equal(SyncDirection.TwoWay, parsed.Settings.Direction);
    }

    [Fact]
    public void 冲突请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new ListConflictsRequest { RunId = "run-1", Offset = 10, Limit = 20 },
            typeof(ListConflictsRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var conflicts = Assert.IsType<ListConflictsRequest>(request);
        Assert.Equal("run-1", conflicts.RunId);
        Assert.Equal(10, conflicts.Offset);
        Assert.Equal(20, conflicts.Limit);
    }

    [Fact]
    public void 恢复请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new GetRecoveryRequest { TaskId = "t1", Offset = 0, Limit = 30 },
            typeof(GetRecoveryRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var recovery = Assert.IsType<GetRecoveryRequest>(request);
        Assert.Equal("t1", recovery.TaskId);
        Assert.Equal(30, recovery.Limit);
    }

    [Fact]
    public void 立即恢复请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new RunRecoveryRequest { TaskId = "t1" },
            typeof(RunRecoveryRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var recovery = Assert.IsType<RunRecoveryRequest>(request);
        Assert.Equal("t1", recovery.TaskId);
    }

    [Fact]
    public void 日志请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new GetLogTailRequest { TaskId = "t1", FileName = "monitor.log", Lines = 100 },
            typeof(GetLogTailRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var tail = Assert.IsType<GetLogTailRequest>(request);
        Assert.Equal("t1", tail.TaskId);
        Assert.Equal("monitor.log", tail.FileName);
        Assert.Equal(100, tail.Lines);
    }

    [Fact]
    public void 冲突应答_Host序列化后UI能读回来()
    {
        var response = new ListConflictsResponse
        {
            Policy = new ConflictPolicyInfo
            {
                Name = "全保留（KeepBoth）",
                Available = true,
                Note = "引擎当前只实现了这一种策略。",
            },
            Page = new PagedResult<ConflictEntry>
            {
                Items =
                [
                    new ConflictEntry
                    {
                        Path = "x.txt",
                        TargetSide = "b",
                        ConflictCopyName = "x.txt.filesync-conflict-b",
                        ActualAction = "B 侧旧版本改名为「x.txt.filesync-conflict-b」",
                        LengthA = 5,
                        LengthB = 4,
                    },
                ],
                TotalCount = 1,
                Offset = 0,
                Limit = 50,
            },
        };

        var json = IpcProtocol.Serialize(response);

        var parsed = JsonSerializer.Deserialize<ListConflictsResponse>(json, HostBridge.Json);

        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Policy);
        Assert.Contains("KeepBoth", parsed.Policy!.Name, StringComparison.Ordinal);
        Assert.Single(parsed.Page.Items);
        Assert.Equal("x.txt.filesync-conflict-b", parsed.Page.Items[0].ConflictCopyName);
    }

    [Fact]
    public void 预览页应答_Host序列化后UI能读回来()
    {
        var response = new GetPreviewPageResponse
        {
            Summary = new PreviewSummary
            {
                Fingerprint = "fp",
                SameCount = 1,
                OnlyOnACount = 2,
                OnlyOnBCount = 3,
                TotalPaths = 6,
            },
            Page = new PagedResult<PreviewEntry>
            {
                Items =
                [
                    new PreviewEntry
                    {
                        Path = "docs\\a.txt",
                        Category = PreviewCategory.OnlyOnA,
                        LengthA = 10,
                        HashA = "abcdef01",
                    },
                ],
                TotalCount = 1,
                Offset = 0,
                Limit = 50,
            },
        };

        var json = IpcProtocol.Serialize(response);

        var parsed = JsonSerializer.Deserialize<GetPreviewPageResponse>(json, HostBridge.Json);

        Assert.NotNull(parsed);
        Assert.True(parsed!.Ok);
        Assert.NotNull(parsed.Summary);
        Assert.Equal(2, parsed.Summary!.OnlyOnACount);
        Assert.Single(parsed.Page.Items);
        Assert.Equal("docs\\a.txt", parsed.Page.Items[0].Path);
        Assert.Equal(PreviewCategory.OnlyOnA, parsed.Page.Items[0].Category);
        Assert.Equal(10, parsed.Page.Items[0].LengthA);
    }

    [Fact]
    public void 进度应答_Host序列化后UI能读回来()
    {
        var response = new GetRunProgressResponse
        {
            Progress = new RunProgress
            {
                RunId = "run-1",
                TaskId = "t1",
                Kind = IpcRunKind.Execute,
                Phase = IpcRunPhase.Executing,
                Completed = 12,
                Total = 34,
                StartedAtUtc = DateTimeOffset.UtcNow,
            },
        };

        var json = IpcProtocol.Serialize(response);

        var parsed = JsonSerializer.Deserialize<GetRunProgressResponse>(json, HostBridge.Json);

        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Progress);
        Assert.Equal("run-1", parsed.Progress!.RunId);
        Assert.Equal(IpcRunKind.Execute, parsed.Progress.Kind);
        Assert.Equal(IpcRunPhase.Executing, parsed.Progress.Phase);
        Assert.Equal(12, parsed.Progress.Completed);
        Assert.Equal(34, parsed.Progress.Total);
    }

    // ---------------------------------------------------------------- 回收区（v3）

    [Fact]
    public void 回收区列表请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new ListRecycleRequest { TaskId = "t1", Side = "b", Offset = 10, Limit = 25 },
            typeof(ListRecycleRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var list = Assert.IsType<ListRecycleRequest>(request);

        Assert.Equal("t1", list.TaskId);
        Assert.Equal("b", list.Side);
        Assert.Equal(10, list.Offset);
        Assert.Equal(25, list.Limit);
    }

    [Fact]
    public void 回收区单条目请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new GetRecycleEntryRequest
            {
                TaskId = "t1",
                Side = "a",
                RecyclePath = "20260102/op-1/x.txt",
            },
            typeof(GetRecycleEntryRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var entry = Assert.IsType<GetRecycleEntryRequest>(request);

        Assert.Equal("a", entry.Side);
        Assert.Equal("20260102/op-1/x.txt", entry.RecyclePath);
    }

    [Fact]
    public void 回收区还原请求_UI序列化后Host能认出来()
    {
        var json = JsonSerializer.Serialize(
            new RestoreRecycleEntryRequest
            {
                TaskId = "t1",
                Side = "a",
                RecyclePath = "20260102/op-1/x.txt",
                TargetPath = "sub/x.txt",
            },
            typeof(RestoreRecycleEntryRequest),
            HostBridge.Json);

        var request = ParseHost(json);

        var restore = Assert.IsType<RestoreRecycleEntryRequest>(request);

        Assert.Equal("a", restore.Side);
        Assert.Equal("20260102/op-1/x.txt", restore.RecyclePath);
        Assert.Equal("sub/x.txt", restore.TargetPath);
    }

    [Fact]
    public void 回收区应答_Host序列化后UI能读回来()
    {
        var response = new ListRecycleResponse
        {
            Page = new PagedResult<RecycleEntryInfo>
            {
                Items =
                [
                    new RecycleEntryInfo
                    {
                        Side = "a",
                        RecyclePath = "20260102/op-1/x.txt",
                        OriginalName = "x.txt",
                        OperationId = "op-1",
                        CreatedAtUtc = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
                        Length = 42,
                        Kind = "File",
                        SuggestedTarget = "x.txt",
                    },
                ],
                TotalCount = 1,
                Offset = 0,
                Limit = 50,
            },
            Summary = new RecycleSummary
            {
                AvailableSides = ["a", "b"],
                TotalCount = 1,
                TotalBytes = 42,
                Note = "回收区只记录了原名，还原时给出的目标是推定值。",
            },
        };

        var json = IpcProtocol.Serialize(response);

        var parsed = JsonSerializer.Deserialize<ListRecycleResponse>(json, HostBridge.Json);

        Assert.NotNull(parsed);

        var item = Assert.Single(parsed!.Page.Items);

        Assert.Equal("a", item.Side);
        Assert.Equal("x.txt", item.OriginalName);
        Assert.Equal("x.txt", item.SuggestedTarget);
        Assert.Equal(42, item.Length);
        Assert.Equal("File", item.Kind);
        Assert.Equal(2, parsed.Summary!.AvailableSides.Count);
    }

    [Fact]
    public void 还原应答_Host序列化后UI能读回来()
    {
        var response = new RestoreRecycleEntryResponse
        {
            Succeeded = false,
            RefusalKind = "TargetExists",
            Message = "目标已存在，拒绝覆盖。源文件仍在回收区原处。",
        };

        var json = IpcProtocol.Serialize(response);

        var parsed = JsonSerializer.Deserialize<RestoreRecycleEntryResponse>(json, HostBridge.Json);

        Assert.NotNull(parsed);
        Assert.False(parsed!.Succeeded);
        Assert.Equal("TargetExists", parsed.RefusalKind);
        Assert.Contains("回收区原处", parsed.Message!, StringComparison.Ordinal);
    }

    /// <summary>用 Host 的信封解析一行请求（与管道里走的是同一条路）。</summary>
    private static IpcRequest ParseHost(string json)
    {
        var envelope = JsonSerializer.Deserialize<IpcRequestEnvelope>(json, IpcProtocol.Options);

        Assert.NotNull(envelope);

        var request = envelope!.ToRequest(out var error);

        Assert.Null(error);
        Assert.NotNull(request);

        return request!;
    }
}
