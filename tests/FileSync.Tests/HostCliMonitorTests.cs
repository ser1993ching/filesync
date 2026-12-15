using System.Text.Json.Nodes;
using FileSync.Abstractions.State;
using FileSync.Engine.Monitoring;
using FileSync.Host;
using FileSync.Host.Commands;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// Host 的 <c>monitor</c> 命令（阶段 3 T3.4 的用户可见面）。
///
/// 盯四件事：
/// <list type="number">
/// <item><b>退出码是对外契约</b>：用法错误 2、配置非法 3、需人工处理 5、端点不可用 6；</item>
/// <item><b>变化真的能触发同步</b>：本地卷改了文件 → FSW 提示 → 置脏 → 下一轮把它同步过去
/// （这是整条链路的端到端证据）；</item>
/// <item><b>恢复未收敛时拒绝启动</b>（监控启动永不早于 Recovery 完成）；</item>
/// <item><b>远端侧没有事件源时要说清楚</b>，不能假装在监控。</item>
/// </list>
/// </summary>
public sealed class HostCliMonitorTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _rootA;

    private readonly string _rootB;

    public HostCliMonitorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-mon-cli-{Guid.NewGuid():N}"[..28]);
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

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 退出码

    [Fact]
    public void 缺少_task_id_返回2()
    {
        var result = Run("monitor");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 退出码三档_不可达6_需人工5_正常0()
    {
        // 端点不可达 → 6
        Assert.Equal(
            ExitCodes.EndpointUnavailable,
            MonitorCommand.ResolveExitCode(new MonitorLoopReport { EndpointAvailable = false }));

        // 有轮次要人拍板（远端看起来被清空 / 恢复未收敛）→ 5
        Assert.Equal(
            ExitCodes.ManualInterventionRequired,
            MonitorCommand.ResolveExitCode(new MonitorLoopReport { EndpointAvailable = true, ManualRounds = 1 }));

        // 正常结束 → 0
        Assert.Equal(
            ExitCodes.Success,
            MonitorCommand.ResolveExitCode(new MonitorLoopReport { EndpointAvailable = true }));
    }

    [Fact]
    public void 任务不存在_返回3()
    {
        var result = Run("monitor", "--task-id", "不存在");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
    }

    [Fact]
    public void interval_非法_返回2()
    {
        AddTask();

        var result = Run("monitor", "--task-id", "m1", "--interval", "不是时长");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--interval", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void max_rounds_非法_返回2()
    {
        AddTask();

        var result = Run("monitor", "--task-id", "m1", "--max-rounds", "0");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--max-rounds", result.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 行为

    [Fact]
    public void 跑满轮数后正常退出_并报告轮数与事件源()
    {
        AddTask();

        var result = Run("--json", "monitor", "--task-id", "m1", "--interval", "0", "--max-rounds", "1");

        Assert.Equal(ExitCodes.Success, result.Code);

        var payload = JsonNode.Parse(result.Output)!["result"]!;

        Assert.Equal("m1", payload["taskId"]!.GetValue<string>());
        Assert.Equal(1, payload["rounds"]!.GetValue<int>());

        // 两个本地侧都装了 FSW 事件源，且都自报不可信。
        var sources = payload["sources"]!.AsArray();
        Assert.Equal(2, sources.Count);
        Assert.All(sources, source => Assert.False(source!["reliable"]!.GetValue<bool>()));
        Assert.All(sources, source => Assert.Equal("fsw", source!["kind"]!.GetValue<string>()));
    }

    [Fact]
    public async Task 变化提示会触发一轮同步_把新文件同步过去()
    {
        AddTask();

        // 先建立基线：a.txt 已经在两侧。
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "m1", "--run").Code);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));

        // 监控只在「有变化」时跑（--interval 0 = 关闭周期轮次）。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        var monitorOutput = new StringWriter();
        var monitor = RunAsync(monitorOutput, cts.Token, "--json", "monitor", "--task-id", "m1", "--interval", "0", "--poll-interval", "200ms", "--max-rounds", "2");

        // 反复写同一个文件：监视器起来之前的那个事件会丢，后面的不会 ——
        // 这正是「事件只是提示、最终靠完整扫描收敛」的语义。
        var target = Path.Combine(_rootA, "new.txt");
        var copied = Path.Combine(_rootB, "new.txt");

        var deadline = DateTime.UtcNow.AddSeconds(60);

        while (!File.Exists(copied) && DateTime.UtcNow < deadline)
        {
            File.WriteAllText(target, "beta");
            await Task.Delay(300);
        }

        Assert.True(File.Exists(copied), "监控应在收到变化提示后跑一轮并把新文件同步过去。");

        var code = await monitor;
        Assert.Equal(ExitCodes.Success, code);

        var payload = JsonNode.Parse(monitorOutput.ToString())!["result"]!;
        Assert.Equal(2, payload["rounds"]!.GetValue<int>());
        Assert.Equal(1, payload["changeRounds"]!.GetValue<int>());
    }

    [Fact]
    public async Task journal_中间损坏时拒绝启动监控_退出码5()
    {
        AddTask();

        // 写三条真记录，再把**第一条**的校验和改坏 → 重放在第一条就停机，
        // 而后面还有记录 → 「中间损坏」（尾部半写是可截断的，不算损坏）。
        var journal = Path.Combine(_dataRoot, "tasks", "m1", "journal", "state.log");
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);

        using (var writer = new JournalWriter(journal, flushEachRecord: true, startSequence: 1))
        {
            for (var i = 0; i < 3; i++)
            {
                await writer.AppendAsync(
                    StateRecordType.TaskMetadata,
                    "m1",
                    System.Text.Encoding.UTF8.GetBytes($"{{\"i\":{i}}}"),
                    CancellationToken.None);
            }
        }

        var bytes = File.ReadAllBytes(journal);
        bytes[JournalFormat.OffsetChecksum] ^= 0xFF;
        File.WriteAllBytes(journal, bytes);

        var result = Run("monitor", "--task-id", "m1", "--interval", "0", "--max-rounds", "1");

        Assert.Equal(ExitCodes.ManualInterventionRequired, result.Code);
        Assert.Contains("恢复", result.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    private void AddTask()
    {
        var result = Run(
            "task", "add",
            "--name", "监控任务",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--task-id", "m1");

        Assert.Equal(ExitCodes.Success, result.Code);
    }

    private string monitorOutput = string.Empty;

    private (int Code, string Output, string Error) Run(params string[] args) =>
        RunWithDataRoot(_dataRoot, args);

    private (int Code, string Output, string Error) RunWithDataRoot(string dataRoot, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }

    private async Task<int> RunAsync(StringWriter output, CancellationToken ct, params string[] args)
    {
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        return await CommandLine.RunAsync([.. full], output, error, ct).ConfigureAwait(false);
    }
}
