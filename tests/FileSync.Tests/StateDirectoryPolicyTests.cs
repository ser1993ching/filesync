using System.Text.Json.Nodes;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.State;
using FileSync.Host;
using FileSync.Storage.Cleanup;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 任务状态目录瘦身策略（总量上限 / 「不在用中」年龄门槛 / 单轮文件数）**可配**（待办 #32）。
///
/// 盯四条：
/// <list type="number">
/// <item><b>默认值</b>：4 GB / 10 分钟 / 200 个文件（原来写死在代码里的三个常量）；</item>
/// <item><b>CLI 可配</b>：<c>--state-dir-max-mb</c> / <c>--state-dir-min-age-minutes</c> /
///       <c>--state-dir-max-files</c>，非法值是**用法错误**（退出码 2），不静默忽略；</item>
/// <item><b>真的接到引擎上</b>：配置值要进到 <c>StatePruneOptions</c>（不能只停在配置里）；</item>
/// <item><b>看得见</b>：<c>status</c> 里能看到上限与当前占用；
///       未配置 ≠ 配置成默认值（标 <c>configured: false</c>）。</item>
/// </list>
/// </summary>
public sealed class StateDirectoryPolicyTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public StateDirectoryPolicyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-state-dir-policy-" + Guid.NewGuid().ToString("N"));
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
    public void 默认策略是4GB_10分钟_200个文件()
    {
        var policy = new StateDirectoryPolicy();

        Assert.Equal(4L * 1024 * 1024 * 1024, policy.MaxTotalBytes);
        Assert.Equal(10, policy.MinimumAgeMinutes);
        Assert.Equal(200, policy.MaxFilesPerPass);
    }

    [Fact]
    public void 引擎侧的默认值跟配置侧一致_不出现两套口径()
    {
        // 免得「UI 显示 4 GB、引擎按 10 GB 跑」这种分叉。
        Assert.Equal(StateDirectoryPolicy.DefaultMaxTotalBytes, StatePruneOptions.DefaultMaxTotalBytes);
        Assert.Equal(
            StateDirectoryPolicy.DefaultMaxFilesPerPass,
            new StatePruneOptions { DataRoot = _dataRoot }.MaxFilesPerPass);
    }

    // ---------------------------------------------------------------- CLI

    [Fact]
    public void 不配策略时任务列表标未配置_并回填生效值()
    {
        var add = Run("task", "add", "--name", "未配策略", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var policy = FirstTask()["stateDirectory"]!.AsObject();

        Assert.False(policy["configured"]!.GetValue<bool>());
        Assert.Equal(4L * 1024 * 1024 * 1024, policy["maxTotalBytes"]!.GetValue<long>());
        Assert.Equal(10, policy["minimumAgeMinutes"]!.GetValue<int>());
        Assert.Equal(200, policy["maxFilesPerPass"]!.GetValue<int>());
    }

    [Fact]
    public void CLI可以配置三个阈值()
    {
        var add = Run(
            "task", "add",
            "--name", "带策略",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--state-dir-max-mb", "512",
            "--state-dir-min-age-minutes", "30",
            "--state-dir-max-files", "50");

        Assert.Equal(ExitCodes.Success, add.Code);

        var policy = FirstTask()["stateDirectory"]!.AsObject();

        Assert.True(policy["configured"]!.GetValue<bool>());
        Assert.Equal(512L * 1024 * 1024, policy["maxTotalBytes"]!.GetValue<long>());
        Assert.Equal(30, policy["minimumAgeMinutes"]!.GetValue<int>());
        Assert.Equal(50, policy["maxFilesPerPass"]!.GetValue<int>());
    }

    [Fact]
    public void 只给一项时其余用默认值补齐()
    {
        var add = Run("task", "add", "--name", "只给上限", "--root-a", _rootA, "--root-b", _rootB, "--state-dir-max-mb", "1024");

        Assert.Equal(ExitCodes.Success, add.Code);

        var policy = FirstTask()["stateDirectory"]!.AsObject();
        Assert.Equal(1024L * 1024 * 1024, policy["maxTotalBytes"]!.GetValue<long>());
        Assert.Equal(10, policy["minimumAgeMinutes"]!.GetValue<int>());
        Assert.Equal(200, policy["maxFilesPerPass"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("--state-dir-max-mb", "-1")]
    [InlineData("--state-dir-max-mb", "abc")]
    [InlineData("--state-dir-min-age-minutes", "-5")]
    [InlineData("--state-dir-max-files", "0")]
    public void 非法阈值是用法错误_退出码2(string option, string value)
    {
        var add = Run("task", "add", "--name", "非法值", "--root-a", _rootA, "--root-b", _rootB, option, value);

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains(option, add.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 策略会落进任务清单()
    {
        var add = Run("task", "add", "--name", "落盘", "--root-a", _rootA, "--root-b", _rootB, "--state-dir-max-mb", "256");

        Assert.Equal(ExitCodes.Success, add.Code);

        var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("stateDirectory", raw, StringComparison.Ordinal);
        Assert.Contains("268435456", raw, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 配置校验

    [Fact]
    public void 手改任务清单造出非法策略_配置校验挡住()
    {
        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new StateDirectoryPolicy { MaxTotalBytes = -1 }),
            _dataRoot));

        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new StateDirectoryPolicy { MinimumAgeMinutes = -1 }),
            _dataRoot));

        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new StateDirectoryPolicy { MaxFilesPerPass = 0 }),
            _dataRoot));
    }

    [Fact]
    public void 合法策略通过配置校验()
    {
        // 上限 0 = 不限；年龄 0 = 不按年龄跳过；这两条都合法。
        TaskValidation.Validate(
            Definition(new StateDirectoryPolicy { MaxTotalBytes = 0, MinimumAgeMinutes = 0, MaxFilesPerPass = 1 }),
            _dataRoot);
    }

    // ---------------------------------------------------------------- 引擎接线

    [Fact]
    public void 配置值接到引擎的清理选项上()
    {
        var policy = new StateDirectoryPolicy
        {
            MaxTotalBytes = 123456,
            MinimumAgeMinutes = 42,
            MaxFilesPerPass = 7,
        };

        var options = StatePruneOptions.FromPolicy(_dataRoot, policy);

        Assert.Equal(_dataRoot, options.DataRoot);
        Assert.Equal(123456, options.MaxTotalBytes);
        Assert.Equal(TimeSpan.FromMinutes(42), options.MinimumAge);
        Assert.Equal(7, options.MaxFilesPerPass);
    }

    // ---------------------------------------------------------------- status 可见

    [Fact]
    public void status里能看到上限与生效值()
    {
        var add = Run(
            "task", "add",
            "--name", "可见",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--state-dir-max-mb", "128",
            "--state-dir-min-age-minutes", "20",
            "--state-dir-max-files", "33");

        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("--json", "status", "--task-id", FirstTask()["taskId"]!.GetValue<string>());
        Assert.Equal(ExitCodes.Success, status.Code);

        var policy = JsonNode.Parse(status.Output)!["result"]!["stateDirectory"]!.AsObject();

        Assert.True(policy["configured"]!.GetValue<bool>());
        Assert.Equal(128L * 1024 * 1024, policy["maxTotalBytes"]!.GetValue<long>());
        Assert.Equal(20, policy["minimumAgeMinutes"]!.GetValue<int>());
        Assert.Equal(33, policy["maxFilesPerPass"]!.GetValue<int>());

        // 占用也要能看（目录刚建 = 0 字节，不为 null）。
        Assert.NotNull(policy["totalBytes"]);
        Assert.NotNull(policy["fileCount"]);
    }

    [Fact]
    public void status文本行说明上限与门槛()
    {
        var add = Run("task", "add", "--name", "文本可见", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("status", "--task-id", FirstTask()["taskId"]!.GetValue<string>());
        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("状态目录", status.Output, StringComparison.Ordinal);
        Assert.Contains("年龄门槛", status.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- UI

    [Fact]
    public void UI三项都空等于未配置()
    {
        var view = new UiConfigView();
        view.OpenNew();

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.Null(config.StateDirectory);
    }

    [Fact]
    public void UI只填上限时其余用默认值()
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(FieldIndex(view, "stateDirMaxMb"));
        Assert.NotNull(view.BeginEditSelected());
        Assert.True(view.ApplyEditText("512"));

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.NotNull(config.StateDirectory);
        Assert.Equal(512L * 1024 * 1024, config.StateDirectory!.MaxTotalBytes);
        Assert.Equal(10, config.StateDirectory.MinimumAgeMinutes);
        Assert.Equal(200, config.StateDirectory.MaxFilesPerPass);
    }

    [Fact]
    public void UI非法输入被挡住并说清原因()
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(FieldIndex(view, "stateDirMaxFiles"));
        Assert.NotNull(view.BeginEditSelected());
        Assert.True(view.ApplyEditText("0"));

        Assert.False(view.TryBuildConfig(out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("单轮文件数", error!, StringComparison.Ordinal);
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
            StateDirectory = new StateDirectoryPolicy
            {
                MaxTotalBytes = 1024L * 1024 * 1024,
                MinimumAgeMinutes = 30,
                MaxFilesPerPass = 500,
            },
        });

        var maxMb = view.Fields.Single(f => f.Key == "stateDirMaxMb");
        var age = view.Fields.Single(f => f.Key == "stateDirMinAge");
        var files = view.Fields.Single(f => f.Key == "stateDirMaxFiles");

        Assert.Equal("1024", maxMb.Value);
        Assert.Equal("30", age.Value);
        Assert.Equal("500", files.Value);

        // 改回去要能原样还原（不丢配置）。
        Assert.True(view.TryBuildConfig(out var config, out _));
        Assert.Equal(1024L * 1024 * 1024, config.StateDirectory!.MaxTotalBytes);
        Assert.Equal(30, config.StateDirectory.MinimumAgeMinutes);
        Assert.Equal(500, config.StateDirectory.MaxFilesPerPass);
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

    /// <summary>造一份只带状态目录策略的任务定义。</summary>
    private TaskDefinition Definition(StateDirectoryPolicy policy) => new()
    {
        TaskId = "t1",
        Name = "任务一",
        RootA = _rootA,
        RootB = _rootB,
        StateDirectory = policy,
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
}
