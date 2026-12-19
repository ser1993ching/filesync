using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.State;
using FileSync.Engine.Plan;
using FileSync.Engine.Model;
using FileSync.Host;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 回收区保留策略（字节上限 / 保留天数 / 单轮条数）**逐侧可配**。
///
/// 盯四条：
/// <list type="number">
/// <item><b>默认值</b>：2 GB / 120 天 / 1000 条（2026-12-19 起；原 10 GB / 30 天）；</item>
/// <item><b>CLI 可配</b>：<c>--recycle-max-mb-a</c> 等六个选项，非法值是**用法错误**（退出码 2），
/// 不静默忽略；</item>
/// <item><b>逐侧各一份</b>：A / B 两侧策略互不影响（两个端点可能一个在本地盘、一个在 NAS 共享）；</item>
/// <item><b>未配置 ≠ 配置成默认值</b>：未配置时 JSON 里标 <c>configured: false</c>，
/// 用户要能看出「这是默认值，不是我配的」。</item>
/// </list>
/// </summary>
public sealed class RecyclePolicyTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public RecyclePolicyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-recycle-policy-" + Guid.NewGuid().ToString("N"));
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
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    // ---------------------------------------------------------------- 默认值

    [Fact]
    public void 默认策略是2GB_120天_1000条()
    {
        var policy = new RecycleCleanupPolicy();

        Assert.Equal(2L * 1024 * 1024 * 1024, policy.MaxBytes);
        Assert.Equal(120, policy.RetentionDays);
        Assert.Equal(1000, policy.MaxEntriesPerRun);
        Assert.True(policy.Enabled);
    }

    [Fact]
    public void 不配策略时任务列表标未配置_并回填生效值()
    {
        var add = Run("task", "add", "--name", "未配策略", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var task = FirstTask();
        var policy = task["recycleCleanup"]!["a"]!.AsObject();

        // 未配置 → configured=false，但回填生效值（用户看得到实际是什么在跑）。
        Assert.False(policy["configured"]!.GetValue<bool>());
        Assert.Equal(2L * 1024 * 1024 * 1024, policy["maxBytes"]!.GetValue<long>());
        Assert.Equal(120, policy["retentionDays"]!.GetValue<int>());
        Assert.Equal(1000, policy["maxEntriesPerRun"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- CLI

    [Fact]
    public void CLI可以逐侧配置回收区策略()
    {
        var add = Run(
            "task", "add",
            "--name", "带策略",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--recycle-max-mb-a", "1024",
            "--recycle-days-a", "30",
            "--recycle-max-entries-a", "500",
            "--recycle-max-mb-b", "4096",
            "--recycle-days-b", "7",
            "--recycle-max-entries-b", "50");

        Assert.Equal(ExitCodes.Success, add.Code);

        var task = FirstTask();
        var a = task["recycleCleanup"]!["a"]!.AsObject();
        var b = task["recycleCleanup"]!["b"]!.AsObject();

        Assert.True(a["configured"]!.GetValue<bool>());
        Assert.Equal(1024L * 1024 * 1024, a["maxBytes"]!.GetValue<long>());
        Assert.Equal(30, a["retentionDays"]!.GetValue<int>());
        Assert.Equal(500, a["maxEntriesPerRun"]!.GetValue<int>());

        // 两侧各一份，互不相干。
        Assert.True(b["configured"]!.GetValue<bool>());
        Assert.Equal(4096L * 1024 * 1024, b["maxBytes"]!.GetValue<long>());
        Assert.Equal(7, b["retentionDays"]!.GetValue<int>());
        Assert.Equal(50, b["maxEntriesPerRun"]!.GetValue<int>());
    }

    [Fact]
    public void 只给一项时其余用默认值补齐()
    {
        var add = Run("task", "add", "--name", "只给上限", "--root-a", _rootA, "--root-b", _rootB, "--recycle-max-mb-a", "512");

        Assert.Equal(ExitCodes.Success, add.Code);

        var a = FirstTask()["recycleCleanup"]!["a"]!.AsObject();
        Assert.Equal(512L * 1024 * 1024, a["maxBytes"]!.GetValue<long>());
        Assert.Equal(120, a["retentionDays"]!.GetValue<int>());
        Assert.Equal(1000, a["maxEntriesPerRun"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("--recycle-max-mb-a", "-1")]
    [InlineData("--recycle-max-mb-a", "abc")]
    [InlineData("--recycle-days-a", "-5")]
    [InlineData("--recycle-max-entries-a", "0")]
    public void 非法策略值是用法错误_退出码2(string option, string value)
    {
        var add = Run("task", "add", "--name", "非法值", "--root-a", _rootA, "--root-b", _rootB, option, value);

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains(option, add.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 策略会落进任务清单()
    {
        var add = Run("task", "add", "--name", "落盘", "--root-a", _rootA, "--root-b", _rootB, "--recycle-max-mb-a", "1024");

        Assert.Equal(ExitCodes.Success, add.Code);

        var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("recycleCleanupA", raw, StringComparison.Ordinal);
        Assert.Contains("1073741824", raw, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 配置校验

    [Fact]
    public void 手改任务清单造出非法策略_配置校验挡住()
    {
        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new RecycleCleanupPolicy { MaxBytes = -1 }),
            _dataRoot));

        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new RecycleCleanupPolicy { RetentionDays = -1 }),
            _dataRoot));

        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new RecycleCleanupPolicy { MaxEntriesPerRun = 0 }),
            _dataRoot));
    }

    [Fact]
    public void 合法策略通过配置校验()
    {
        // 不抛异常即为通过。
        TaskValidation.Validate(
            Definition(new RecycleCleanupPolicy { MaxBytes = 0, RetentionDays = 0, MaxEntriesPerRun = 1 }),
            _dataRoot);
    }

    // ---------------------------------------------------------------- 引擎逐侧

    [Fact]
    public async Task 两侧策略各管各的_A清B不清()
    {
        var now = DateTimeOffset.UtcNow;
        var endpointA = new FakeEndpoint().AddRecycleEntry("op-a", "a.txt", new byte[10], now.AddDays(-100));
        var endpointB = new FakeEndpoint().AddRecycleEntry("op-b", "b.txt", new byte[10], now.AddDays(-100));

        var executor = new Executor(new ExecutionOptions
        {
            // A 侧按 30 天清理（超期 → 删）；B 侧不按时间清、也不限容量 → 一条都不删。
            RecycleCleanupA = new RecycleCleanupPolicy { RetentionDays = 30, MaxBytes = 0 },
            RecycleCleanupB = new RecycleCleanupPolicy { RetentionDays = 0, MaxBytes = 0 },
        });

        var reports = await executor.CleanupRecycleAreaAsync(
            new SyncTask { TaskId = "t1", Name = "t1", EndpointA = endpointA, EndpointB = endpointB },
            new NullStateStore(),
            CancellationToken.None);

        Assert.Equal(2, reports.Count);
        Assert.True(endpointA.RecycleCount == 0);
        Assert.Equal(1, endpointB.RecycleCount);
    }

    // ---------------------------------------------------------------- UI

    [Fact]
    public void UI三项都空等于未配置()
    {
        var view = new UiConfigView();
        view.OpenNew();

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.Null(config.RecycleCleanupA);
        Assert.Null(config.RecycleCleanupB);
    }

    [Fact]
    public void UI只填上限时其余用默认值()
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(FieldIndex(view, "recycleMaxMbA"));
        Assert.NotNull(view.BeginEditSelected());
        Assert.True(view.ApplyEditText("512"));

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.NotNull(config.RecycleCleanupA);
        Assert.Equal(512L * 1024 * 1024, config.RecycleCleanupA!.MaxBytes);
        Assert.Equal(120, config.RecycleCleanupA!.RetentionDays);
        Assert.Equal(1000, config.RecycleCleanupA!.MaxEntriesPerRun);
    }

    [Fact]
    public void UI非法输入被挡住并说清原因()
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(FieldIndex(view, "recycleMaxMbA"));
        Assert.NotNull(view.BeginEditSelected());
        Assert.True(view.ApplyEditText("-1"));

        Assert.False(view.TryBuildConfig(out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("回收区上限", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void UI把已有策略显示成可编辑的三个值()
    {
        var view = new UiConfigView();

        view.OpenExisting(new TaskConfig
        {
            TaskId = "t1",
            Name = "任务一",
            RootA = "C:\\A",
            RootB = "D:\\B",
            RecycleCleanupA = new RecycleCleanupPolicy { MaxBytes = 1024L * 1024 * 1024, RetentionDays = 30, MaxEntriesPerRun = 500 },
        });

        var maxMb = view.Fields.Single(f => f.Key == "recycleMaxMbA");
        var days = view.Fields.Single(f => f.Key == "recycleDaysA");
        var entries = view.Fields.Single(f => f.Key == "recycleEntriesA");

        Assert.Equal("1024", maxMb.Value);
        Assert.Equal("30", days.Value);
        Assert.Equal("500", entries.Value);

        // 改回去要能原样还原（不丢配置）。
        Assert.True(view.TryBuildConfig(out var config, out _));
        Assert.Equal(1024L * 1024 * 1024, config.RecycleCleanupA!.MaxBytes);
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>按字段名取它在字段列表里的下标。</summary>
    private static int FieldIndex(UiConfigView view, string key)
    {
        var index = view.Fields.ToList().FindIndex(f => f.Key == key);
        Assert.True(index >= 0, $"配置页里没有字段 {key}。");
        return index;
    }

    private JsonObject FirstTask()
    {
        var list = Run("--json", "task", "list");
        Assert.Equal(ExitCodes.Success, list.Code);

        return JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
    }

    /// <summary>造一份只带策略的任务定义（两侧 root 用互不重叠的真实目录）。</summary>
    private TaskDefinition Definition(RecycleCleanupPolicy policy) => new()
    {
        TaskId = "t1",
        Name = "任务一",
        RootA = _rootA,
        RootB = _rootB,
        RecycleCleanupA = policy,
    };

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error, new StringReader(string.Empty));

        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// 只收不发的 journal 桩：回收区清理只需要「追加审计记录」这一条能用的路。
    /// </summary>
    private sealed class NullStateStore : IStateStore
    {
        private long _sequence;

        public ValueTask InitializeAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<StateRecord> AppendAsync(
            StateRecordType type,
            string taskId,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct)
        {
            var record = new StateRecord
            {
                Sequence = ++_sequence,
                Type = type,
                TaskId = taskId,
                Payload = payload.ToArray(),
                Checksum = 0,
                WrittenAtUtc = DateTimeOffset.UtcNow,
            };

            return ValueTask.FromResult(record);
        }

        public async IAsyncEnumerable<StateRecord> ReplayAsync(
            long fromSequenceExclusive,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<StateSnapshotInfo> WriteSnapshotAsync(IAsyncEnumerable<StateRecord> records, CancellationToken ct) =>
            throw new NotSupportedException("本用例不写快照。");

        public ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct) =>
            throw new NotSupportedException("本用例不读快照。");

        public ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct) =>
            throw new NotSupportedException("本用例不恢复。");
    }
}
