using System.Text.Json.Nodes;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.State;
using FileSync.Host;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 审计报告保留策略（份数上限 / 保留天数）**可配**（待办 #24 ④）。
///
/// 这两阈值原来是 <c>AuditReportWriter.RetentionOptions</c> 里的两个常量（30 份 / 90 天）：
/// 用户改不了、CLI 与 UI 没入口、<c>status</c> 也看不见。
/// 盯五条（与 #32 的状态目录策略同一套口径）：
/// <list type="number">
/// <item><b>默认值</b>：30 份 / 90 天，且配置类型与清理选项**只有一套默认值**；</item>
/// <item><b>CLI 可配</b>：<c>--audit-retention-max-reports</c> / <c>--audit-retention-max-age-days</c>，
///       非法值是**用法错误**（退出码 2），不静默忽略；</item>
/// <item><b>真的接到清理器上</b>：配置值要进到 <c>RetentionOptions</c>（不能只停在配置里）；</item>
/// <item><b>看得见</b>：<c>status</c> 里能看到份数与上限；未配置 ≠ 配成默认值；</item>
/// <item><b>安全纪律不放宽</b>：名字对不上的文件永远不删（配置只决定「删多少」，不决定「删什么」）。</item>
/// </list>
/// </summary>
public sealed class AuditReportRetentionPolicyTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public AuditReportRetentionPolicyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-audit-retention-" + Guid.NewGuid().ToString("N"));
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
    public void 默认策略是30份_90天()
    {
        var policy = new AuditReportRetentionPolicy();

        Assert.Equal(30, policy.MaxReports);
        Assert.Equal(90, policy.MaxAgeDays);
    }

    [Fact]
    public void 清理器与配置类型共用同一套默认值_不出现两套口径()
    {
        // 免得「status 显示 30 份、清理器按别的数删」这种分叉。
        Assert.Equal(
            AuditReportRetentionPolicy.DefaultMaxReports,
            AuditReportWriter.DefaultMaxReports);
        Assert.Equal(
            AuditReportRetentionPolicy.DefaultMaxAgeDays,
            AuditReportWriter.DefaultMaxAgeDays);

        var options = new AuditReportWriter.RetentionOptions();

        Assert.Equal(AuditReportRetentionPolicy.DefaultMaxReports, options.MaxReports);
        Assert.Equal(AuditReportRetentionPolicy.DefaultMaxAgeDays, options.MaxAgeDays);
    }

    // ---------------------------------------------------------------- 映射

    [Fact]
    public void 未配置时映射成默认值()
    {
        var options = AuditReportWriter.RetentionOptions.FromPolicy(null);

        Assert.Equal(30, options.MaxReports);
        Assert.Equal(90, options.MaxAgeDays);
    }

    [Fact]
    public void 配置值原样映射到清理选项()
    {
        var now = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var options = AuditReportWriter.RetentionOptions.FromPolicy(
            new AuditReportRetentionPolicy { MaxReports = 5, MaxAgeDays = 7 },
            now);

        Assert.Equal(5, options.MaxReports);
        Assert.Equal(7, options.MaxAgeDays);
        Assert.Equal(now, options.NowUtc);
    }

    // ---------------------------------------------------------------- CLI

    [Fact]
    public void 不配策略时任务列表标未配置_并回填生效值()
    {
        var add = Run("task", "add", "--name", "未配保留", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var policy = FirstTask()["auditReportRetention"]!.AsObject();

        Assert.False(policy["configured"]!.GetValue<bool>());
        Assert.Equal(30, policy["maxReports"]!.GetValue<int>());
        Assert.Equal(90, policy["maxAgeDays"]!.GetValue<int>());
    }

    [Fact]
    public void CLI可以配置两个阈值()
    {
        var add = Run(
            "task", "add",
            "--name", "带保留",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--audit-retention-max-reports", "12",
            "--audit-retention-max-age-days", "45");

        Assert.Equal(ExitCodes.Success, add.Code);

        var policy = FirstTask()["auditReportRetention"]!.AsObject();

        Assert.True(policy["configured"]!.GetValue<bool>());
        Assert.Equal(12, policy["maxReports"]!.GetValue<int>());
        Assert.Equal(45, policy["maxAgeDays"]!.GetValue<int>());
    }

    [Fact]
    public void 只给一项时另一项用默认值补齐()
    {
        var add = Run(
            "task", "add",
            "--name", "只给份数",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--audit-retention-max-reports", "8");

        Assert.Equal(ExitCodes.Success, add.Code);

        var policy = FirstTask()["auditReportRetention"]!.AsObject();
        Assert.Equal(8, policy["maxReports"]!.GetValue<int>());
        Assert.Equal(90, policy["maxAgeDays"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("--audit-retention-max-reports", "0")]
    [InlineData("--audit-retention-max-reports", "-1")]
    [InlineData("--audit-retention-max-reports", "abc")]
    [InlineData("--audit-retention-max-age-days", "0")]
    [InlineData("--audit-retention-max-age-days", "-3")]
    public void 非法阈值是用法错误_退出码2(string option, string value)
    {
        var add = Run("task", "add", "--name", "非法值", "--root-a", _rootA, "--root-b", _rootB, option, value);

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains(option, add.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 策略会落进任务清单()
    {
        var add = Run(
            "task", "add",
            "--name", "落盘",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--audit-retention-max-reports", "16");

        Assert.Equal(ExitCodes.Success, add.Code);

        var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("auditReportRetention", raw, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 配置校验

    [Fact]
    public void 手改任务清单造出非法策略_配置校验挡住()
    {
        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new AuditReportRetentionPolicy { MaxReports = 0 }),
            _dataRoot));

        Assert.Throws<TaskConfigurationException>(() => TaskValidation.Validate(
            Definition(new AuditReportRetentionPolicy { MaxAgeDays = 0 }),
            _dataRoot));
    }

    [Fact]
    public void 合法策略通过配置校验()
    {
        TaskValidation.Validate(Definition(new AuditReportRetentionPolicy { MaxReports = 1, MaxAgeDays = 1 }), _dataRoot);
        TaskValidation.Validate(Definition(null), _dataRoot);
    }

    [Fact]
    public void 策略能原样从任务清单读回来()
    {
        var add = Run("task", "add", "--name", "往返", "--root-a", _rootA, "--root-b", _rootB, "--audit-retention-max-reports", "9");
        Assert.Equal(ExitCodes.Success, add.Code);

        var taskId = FirstTask()["taskId"]!.GetValue<string>();
        var stored = new TaskStore(_dataRoot).Find(taskId);

        Assert.NotNull(stored);
        Assert.NotNull(stored!.AuditReportRetention);
        Assert.Equal(9, stored.AuditReportRetention!.MaxReports);
        Assert.Equal(90, stored.AuditReportRetention.MaxAgeDays);
    }

    // ---------------------------------------------------------------- status 可见

    [Fact]
    public void status里能看到份数与上限()
    {
        var add = Run(
            "task", "add",
            "--name", "可见",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--audit-retention-max-reports", "7",
            "--audit-retention-max-age-days", "21");

        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("--json", "status", "--task-id", FirstTask()["taskId"]!.GetValue<string>());
        Assert.Equal(ExitCodes.Success, status.Code);

        var policy = JsonNode.Parse(status.Output)!["result"]!["auditReportRetention"]!.AsObject();

        Assert.True(policy["configured"]!.GetValue<bool>());
        Assert.Equal(7, policy["maxReports"]!.GetValue<int>());
        Assert.Equal(21, policy["maxAgeDays"]!.GetValue<int>());

        // 份数也要能看（任务还没跑过 = 0 份，但字段在、不是 null）。
        Assert.Equal(0, policy["reportCount"]!.GetValue<int>());
    }

    [Fact]
    public void status只数本工具产出的报告_不数别人的文件()
    {
        var add = Run("task", "add", "--name", "数份数", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var taskId = FirstTask()["taskId"]!.GetValue<string>();
        var reports = Path.Combine(_dataRoot, "tasks", taskId, AuditReportWriter.ReportsDirectoryName);
        Directory.CreateDirectory(reports);

        File.WriteAllText(Path.Combine(reports, "audit-20260101000000Z.md"), "报告一");
        File.WriteAllText(Path.Combine(reports, "audit-20260102000000Z.md"), "报告二");
        // 用户手工放进来的说明文件：不是报告，不参与份数统计（也就不该被算进 30 份上限）。
        File.WriteAllText(Path.Combine(reports, "我的说明.md"), "别删我");

        var status = Run("--json", "status", "--task-id", taskId);
        Assert.Equal(ExitCodes.Success, status.Code);

        var count = JsonNode.Parse(status.Output)!["result"]!["auditReportRetention"]!["reportCount"]!.GetValue<int>();
        Assert.Equal(2, count);
    }

    [Fact]
    public void status文本行说明份数与上限()
    {
        var add = Run("task", "add", "--name", "文本可见", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("status", "--task-id", FirstTask()["taskId"]!.GetValue<string>());
        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("审计报告", status.Output, StringComparison.Ordinal);
        Assert.Contains("30 份 / 90 天", status.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 安全纪律

    [Fact]
    public void 阈值再小也绝不删名字对不上的文件()
    {
        var reports = Path.Combine(_root, "reports");
        Directory.CreateDirectory(reports);

        for (var index = 1; index <= 3; index++)
        {
            File.WriteAllText(
                Path.Combine(reports, $"audit-2026010{index}000000Z.md"),
                $"报告 {index}");
        }

        File.WriteAllText(Path.Combine(reports, "我的说明.md"), "别删我");
        File.WriteAllText(Path.Combine(reports, "audit-坏时间.md"), "别删我");

        var options = AuditReportWriter.RetentionOptions.FromPolicy(
            // 份数 1 份、年龄 10000 天（远离实际 → 只有份数阀在动）：
            // age 阀优先于 count 阀，两者都开时旧报告一律按 age 进候选，测不到份数那一条。
            new AuditReportRetentionPolicy { MaxReports = 1, MaxAgeDays = 10000 },
            new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero));

        var candidates = AuditReportWriter.SelectExpired(reports, options, out var unrecognized);

        // 3 份里留 1 份，另外 2 份进候选；名字对不上的 2 个文件只计入 unrecognized，绝不进候选。
        Assert.Equal(2, candidates.Count);
        Assert.Equal(2, unrecognized);
        Assert.DoesNotContain(candidates, item => item.FileName == "我的说明.md");
        Assert.DoesNotContain(candidates, item => item.FileName == "audit-坏时间.md");
    }

    // ---------------------------------------------------------------- UI

    [Fact]
    public void UI两项都空等于未配置()
    {
        var view = new UiConfigView();
        view.OpenNew();

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.Null(config.AuditReportRetention);
    }

    [Fact]
    public void UI只填份数时天数用默认值()
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(FieldIndex(view, "auditRetentionMaxReports"));
        Assert.NotNull(view.BeginEditSelected());
        Assert.True(view.ApplyEditText("6"));

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.NotNull(config.AuditReportRetention);
        Assert.Equal(6, config.AuditReportRetention!.MaxReports);
        Assert.Equal(90, config.AuditReportRetention.MaxAgeDays);
    }

    [Theory]
    [InlineData("auditRetentionMaxReports", "0")]
    [InlineData("auditRetentionMaxAgeDays", "0")]
    public void UI的0被挡住并说清原因(string key, string text)
    {
        var view = new UiConfigView();
        view.OpenNew();

        view.Select(FieldIndex(view, key));
        Assert.NotNull(view.BeginEditSelected());
        Assert.True(view.ApplyEditText(text));

        Assert.False(view.TryBuildConfig(out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("审计报告", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void UI把已有策略显示成可编辑的两个值()
    {
        var view = new UiConfigView();

        view.OpenExisting(new TaskConfig
        {
            TaskId = "t1",
            Name = "任务一",
            RootA = "C:\\A",
            RootB = "D:\\B",
            AuditReportRetention = new AuditReportRetentionPolicy { MaxReports = 11, MaxAgeDays = 33 },
        });

        Assert.Equal("11", view.Fields.Single(f => f.Key == "auditRetentionMaxReports").Value);
        Assert.Equal("33", view.Fields.Single(f => f.Key == "auditRetentionMaxAgeDays").Value);

        Assert.True(view.TryBuildConfig(out var config, out _));
        Assert.Equal(11, config.AuditReportRetention!.MaxReports);
        Assert.Equal(33, config.AuditReportRetention.MaxAgeDays);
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

    /// <summary>造一份只带审计保留策略的任务定义。</summary>
    private TaskDefinition Definition(AuditReportRetentionPolicy? policy) => new()
    {
        TaskId = "t1",
        Name = "任务一",
        RootA = _rootA,
        RootB = _rootB,
        AuditReportRetention = policy,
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
