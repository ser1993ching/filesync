using System.Text.Json;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Storage;

namespace FileSync.Tests;

/// <summary>
/// 自动同步配置（待办 #40，方案 A 第 1–2 步）：三态语义 + 进程内任务级串行。
///
/// 盯两件事：
/// <list type="number">
/// <item>
/// <b>三态不能被压成两态</b>：<c>AutoSync</c> 必须是 <c>bool?</c>，
/// 字段缺失（升级前的老任务）要能与「用户显式关掉」区分开。
/// 若写成 <c>bool</c>，缺失会被反序列化成 <c>false</c>，
/// 「升级后老任务也自动同步」直接失效 —— 而且失效得毫无声音。
/// </item>
/// <item>
/// <b>同一任务同一时刻只能有一个轮次</b>（待办 #39 的根因）：
/// 手动路径排队等，自动轮次抢不到就跳过。
/// </item>
/// </list>
/// </summary>
[Trait("Category", "UnitTests")]
public sealed class AutoSyncConfigTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public AutoSyncConfigTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-autosync-" + Guid.NewGuid().ToString("N")[..12]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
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
            // 临时目录清理失败不影响断言。
        }
    }

    // ------------------------------------------------------------ 三态语义

    private static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [Fact]
    public void 字段缺失的老任务_自动同步按开启处理()
    {
        // 模拟升级前落盘的 tasks.json：整个 autoSync 字段不存在。
        const string json = """
        {
          "taskId": "legacy-1",
          "name": "老任务",
          "rootA": "C:\\a",
          "rootB": "C:\\b"
        }
        """;

        var definition = JsonSerializer.Deserialize<TaskDefinition>(json, CamelCase);

        Assert.NotNull(definition);
        Assert.Null(definition!.AutoSync);
        Assert.True(definition.AutoSyncEffective);
    }

    [Fact]
    public void 显式关闭_生效值为假()
    {
        const string json = """
        {
          "taskId": "t1",
          "name": "关掉的",
          "rootA": "C:\\a",
          "rootB": "C:\\b",
          "autoSync": false
        }
        """;

        var definition = JsonSerializer.Deserialize<TaskDefinition>(json, CamelCase);

        Assert.NotNull(definition);
        Assert.False(definition!.AutoSync);
        Assert.False(definition.AutoSyncEffective);
    }

    [Fact]
    public void 显式开启_生效值为真()
    {
        const string json = """
        {
          "taskId": "t1",
          "name": "开的",
          "rootA": "C:\\a",
          "rootB": "C:\\b",
          "autoSync": true
        }
        """;

        var definition = JsonSerializer.Deserialize<TaskDefinition>(json, CamelCase);

        Assert.NotNull(definition);
        Assert.True(definition!.AutoSync);
        Assert.True(definition.AutoSyncEffective);
    }

    [Fact]
    public void 派生属性不落盘_避免与配置字段各说一套()
    {
        var definition = NewDefinition();

        var json = JsonSerializer.Serialize(definition, CamelCase);

        Assert.DoesNotContain("autoSyncEffective", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 落盘往返_三态都能保住()
    {
        var store = new TaskStore(_dataRoot);

        store.Add(NewDefinition("t-null", autoSync: null));
        store.Add(NewDefinition("t-true", autoSync: true));
        store.Add(NewDefinition("t-false", autoSync: false));

        // 每次 Add 都会全量重写 tasks.json，重新打开再读一遍才验证到「落盘 → 回读」。
        var reopened = new TaskStore(_dataRoot);

        Assert.Null(reopened.Find("t-null")!.AutoSync);
        Assert.True(reopened.Find("t-true")!.AutoSync);
        Assert.False(reopened.Find("t-false")!.AutoSync);

        // 生效值：null 与 true 都是开，false 才是关。
        Assert.True(reopened.Find("t-null")!.AutoSyncEffective);
        Assert.True(reopened.Find("t-true")!.AutoSyncEffective);
        Assert.False(reopened.Find("t-false")!.AutoSyncEffective);
    }

    // ------------------------------------------------------------ CLI

    [Fact]
    public void task_add_不给开关_生效值默认为开且落盘为null()
    {
        var (code, output, _) = Run(
            "task", "add", "--name", "默认", "--root-a", _rootA, "--root-b", _rootB, "--json");

        Assert.Equal(0, code);

        using var doc = JsonDocument.Parse(output);
        var result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("autoSync").GetBoolean());
        Assert.True(result.GetProperty("autoSyncInterval").ValueKind == JsonValueKind.Null);

        var taskId = result.GetProperty("taskId").GetString()!;
        var stored = new TaskStore(_dataRoot).Find(taskId);

        Assert.NotNull(stored);
        // ★ 关键：不落盘 true —— 要留住「从未配置」这个信息，
        //  否则以后分不清「老任务」与「用户显式开的」。
        Assert.Null(stored!.AutoSync);
        Assert.True(stored.AutoSyncEffective);
    }

    [Fact]
    public void task_add_带no_auto_sync_落盘为显式假()
    {
        var (code, output, _) = Run(
            "task", "add", "--name", "关掉", "--root-a", _rootA, "--root-b", _rootB,
            "--no-auto-sync", "--json");

        Assert.Equal(0, code);

        using var doc = JsonDocument.Parse(output);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("autoSync").GetBoolean());

        var taskId = result.GetProperty("taskId").GetString()!;
        Assert.False(new TaskStore(_dataRoot).Find(taskId)!.AutoSync);
    }

    [Fact]
    public void task_add_带auto_sync_落盘为显式真()
    {
        var (code, output, _) = Run(
            "task", "add", "--name", "开", "--root-a", _rootA, "--root-b", _rootB,
            "--auto-sync", "--json");

        Assert.Equal(0, code);

        using var doc = JsonDocument.Parse(output);
        var taskId = doc.RootElement.GetProperty("result").GetProperty("taskId").GetString()!;

        Assert.True(new TaskStore(_dataRoot).Find(taskId)!.AutoSync);
    }

    [Fact]
    public void task_add_两个开关同时给_报用法错()
    {
        var (code, _, error) = Run(
            "task", "add", "--name", "冲突", "--root-a", _rootA, "--root-b", _rootB,
            "--auto-sync", "--no-auto-sync");

        Assert.Equal(2, code);
        Assert.Contains("不能同时用", error);
    }

    [Fact]
    public void task_add_间隔写法不对_报用法错()
    {
        var (code, _, error) = Run(
            "task", "add", "--name", "间隔", "--root-a", _rootA, "--root-b", _rootB,
            "--auto-sync-interval", "每周");

        Assert.Equal(2, code);
        Assert.Contains("无法识别", error);
    }

    [Fact]
    public void task_add_间隔小于一秒_报用法错()
    {
        var (code, _, _) = Run(
            "task", "add", "--name", "间隔", "--root-a", _rootA, "--root-b", _rootB,
            "--auto-sync-interval", "1s");

        // 1s 是允许的边界；0.5s 才该拒绝 —— 这里用合法值确认不误伤，
        // 非法值（0.5s）见下一条。
        Assert.Equal(0, code);
    }

    [Fact]
    public void task_add_间隔半秒_被拒绝()
    {
        var (code, _, error) = Run(
            "task", "add", "--name", "间隔", "--root-a", _rootA, "--root-b", _rootB,
            "--auto-sync-interval", "0.5s");

        Assert.Equal(2, code);
        Assert.Contains("不能小于 1 秒", error);
    }

    [Fact]
    public void task_add_间隔能落盘并在status里回显()
    {
        var (code, output, _) = Run(
            "task", "add", "--name", "间隔", "--root-a", _rootA, "--root-b", _rootB,
            "--auto-sync-interval", "1h", "--json");

        Assert.Equal(0, code);

        using var addDoc = JsonDocument.Parse(output);
        var taskId = addDoc.RootElement.GetProperty("result").GetProperty("taskId").GetString()!;

        Assert.Equal(TimeSpan.FromHours(1).Ticks, new TaskStore(_dataRoot).Find(taskId)!.AutoSyncIntervalTicks);

        var (statusCode, statusOutput, _) = Run("status", "--task-id", taskId, "--json");

        Assert.Equal(0, statusCode);
        using var statusDoc = JsonDocument.Parse(statusOutput);
        var result = statusDoc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("autoSync").GetBoolean());
        Assert.Equal("1h", result.GetProperty("autoSyncInterval").GetString());
    }

    [Fact]
    public void task_list_回显自动同步生效值()
    {
        Run("task", "add", "--name", "一", "--root-a", _rootA, "--root-b", _rootB, "--no-auto-sync");

        var (code, output, _) = Run("task", "list", "--json");

        Assert.Equal(0, code);

        using var doc = JsonDocument.Parse(output);
        var tasks = doc.RootElement.GetProperty("result").GetProperty("tasks");

        Assert.Equal(1, tasks.GetArrayLength());
        Assert.False(tasks[0].GetProperty("autoSync").GetBoolean());
    }

    // ------------------------------------------------------------ 任务级串行

    [Fact]
    public async Task 自动轮次_抢不到就跳过_不排队()
    {
        var gate = new TaskSerialGate();

        using var first = gate.TryAcquire("task-1");
        Assert.NotNull(first);

        // 已被占：再来一个自动轮次必须立刻返回 null（不排队、不阻塞）。
        Assert.Null(gate.TryAcquire("task-1"));

        // 不同任务是独立门闩，不受影响。
        using var other = gate.TryAcquire("task-2");
        Assert.NotNull(other);
    }

    [Fact]
    public async Task 手动路径_排队等_而不是跳过()
    {
        var gate = new TaskSerialGate();

        using var first = await gate.AcquireAsync("task-1", CancellationToken.None);

        // 第二个手动请求要等第一个放行，不能用「抢不到就跳过」糊弄过去。
        var second = gate.AcquireAsync("task-1", CancellationToken.None).AsTask();

        await Task.Delay(80);

        Assert.False(second.IsCompleted);

        first.Dispose();

        using var handle = await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(handle);
    }

    [Fact]
    public async Task 释放句柄重复Dispose_不会多放一次()
    {
        var gate = new TaskSerialGate();

        var first = await gate.AcquireAsync("task-1", CancellationToken.None);
        first.Dispose();
        first.Dispose(); // 重复释放：不得把信号量多还一次（否则会有两个并发轮次同时跑）。

        using var second = gate.TryAcquire("task-1");
        Assert.NotNull(second);

        // 只该有一次余量：再来一个必须是 null。
        Assert.Null(gate.TryAcquire("task-1"));
    }

    [Fact]
    public async Task 任务id大小写不敏感_同一把锁()
    {
        var gate = new TaskSerialGate();

        using var first = await gate.AcquireAsync("Task-ABC", CancellationToken.None);

        Assert.Null(gate.TryAcquire("task-abc"));
    }

    [Fact]
    public async Task 取消等待_不会卡死后继()
    {
        var gate = new TaskSerialGate();

        using var first = await gate.AcquireAsync("task-1", CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await gate.AcquireAsync("task-1", cts.Token));

        first.Dispose();

        using var after = gate.TryAcquire("task-1");
        Assert.NotNull(after);
    }

    [Fact]
    public async Task 手动与自动互斥_手动期间自动抢不到()
    {
        var gate = new TaskSerialGate();

        using var manual = await gate.AcquireAsync("task-1", CancellationToken.None);

        // 这正是待办 #39 的现场：手动同步在跑，自动轮次必须让路。
        Assert.Null(gate.TryAcquire("task-1"));

        manual.Dispose();

        using var auto = gate.TryAcquire("task-1");
        Assert.NotNull(auto);

        // 反过来：自动在跑时手动会等，不得并排跑。
        var manualAgain = gate.AcquireAsync("task-1", CancellationToken.None).AsTask();
        await Task.Delay(60);
        Assert.False(manualAgain.IsCompleted);
        auto.Dispose();

        using var finallyHandle = await manualAgain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(finallyHandle);
    }

    // ------------------------------------------------------------ helpers

    private TaskDefinition NewDefinition(string taskId = "t-1", bool? autoSync = null) => new()
    {
        TaskId = taskId,
        Name = "任务",
        RootA = _rootA,
        RootB = _rootB,
        AutoSync = autoSync,
    };

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }
}
