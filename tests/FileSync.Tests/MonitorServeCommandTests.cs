using System.Text.Json.Nodes;
using FileSync.Host;
using FileSync.Host.Commands;

namespace FileSync.Tests;

/// <summary>
/// <c>monitor serve</c>：监控的常驻形态（T3.4 剩余项：monitor 服务化的「崩溃重启 + 日志轮转」）。
///
/// 这里测的是**命令面**：参数校验、日志真的落地并轮转、子进程被真的拉起来且
/// 正常退出后不再重启。<c>MonitorSupervisor</c> 的判定逻辑由
/// <see cref="MonitorSupervisorTests"/> 单独覆盖（那里不拉真进程，毫秒级）。
/// </summary>
public sealed class MonitorServeCommandTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public MonitorServeCommandTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-serve-{Guid.NewGuid():N}"[..28]);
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
            // 清理失败不影响结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 参数校验

    [Fact]
    public void 缺少_task_id_返回2()
    {
        var result = Run("monitor", "serve");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 任务不存在_返回3()
    {
        var result = Run("monitor", "serve", "--task-id", "不存在");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
    }

    [Fact]
    public void log_max_bytes_非法_返回2()
    {
        AddTask();

        var result = Run("monitor", "serve", "--task-id", "s1", "--log-max-bytes", "10");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--log-max-bytes", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void log_max_files_非法_返回2()
    {
        AddTask();

        var result = Run("monitor", "serve", "--task-id", "s1", "--log-max-files", "-1");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--log-max-files", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void max_restarts_非法_返回2()
    {
        AddTask();

        var result = Run("monitor", "serve", "--task-id", "s1", "--max-restarts", "0");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--max-restarts", result.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 端到端

    [Fact]
    public async Task 拉起子进程跑满一轮_正常退出后不再重启_日志落地()
    {
        AddTask();

        var logPath = Path.Combine(_root, "logs", "monitor.log");

        var result = await RunAsync(
                "--json",
                "monitor", "serve",
                "--task-id", "s1",
                "--interval", "0",
                "--max-rounds", "1",
                "--log-path", logPath)
            ;

        Assert.Equal(ExitCodes.Success, result.Code);

        // 子进程正常退出（0）→ 不该重启。
        var supervisor = JsonNode.Parse(result.Output)!["result"]!["supervisor"]!;
        Assert.Equal(1, supervisor["runs"]!.GetValue<int>());
        Assert.Equal(0, supervisor["restarts"]!.GetValue<int>());

        // 日志真的落地了，而且记下了退出码与停止原因。
        Assert.True(File.Exists(logPath), $"日志没有落地：{logPath}");

        var text = ReadShared(logPath);
        Assert.Contains("监管启动", text, StringComparison.Ordinal);
        Assert.Contains("退出码 0", text, StringComparison.Ordinal);
        Assert.Contains("不需要重启", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 日志按上限轮转_磁盘占用有硬上限()
    {
        AddTask();

        var logPath = Path.Combine(_root, "logs", "monitor.log");

        // 上限设得很小（1 KB），跑一轮就会轮转 —— 验证轮转真的接在 serve 上。
        var result = await RunAsync(
                "monitor", "serve",
                "--task-id", "s1",
                "--interval", "0",
                "--max-rounds", "1",
                "--log-path", logPath,
                "--log-max-bytes", "1024",
                "--log-max-files", "1")
            ;

        Assert.Equal(ExitCodes.Success, result.Code);

        var directory = Path.GetDirectoryName(logPath)!;
        var files = Directory.GetFiles(directory);

        // 当前文件 + 1 个历史文件，一个都不许多。
        Assert.True(files.Length <= 2, $"日志文件数 {files.Length} 超过上限 2。");
        Assert.True(File.Exists(logPath));
    }

    [Fact]
    public async Task serve_专属选项不会透传给子进程_否则子进程会用法错误()
    {
        // 这是最容易写错的一处：把 --log-path / --max-restarts 一起塞给子进程，
        // 子进程不认识 → 退出码 2 → 监管判定「不重启」→ 看起来「正常」，其实从没同步过。
        AddTask();

        var logPath = Path.Combine(_root, "logs", "monitor.log");

        var result = await RunAsync(
                "--json",
                "monitor", "serve",
                "--task-id", "s1",
                "--interval", "0",
                "--max-rounds", "1",
                "--log-path", logPath,
                "--max-restarts", "3")
            ;

        Assert.Equal(ExitCodes.Success, result.Code);

        var history = JsonNode.Parse(result.Output)!["result"]!["supervisor"]!["history"]!.AsArray();

        Assert.Single(history);

        // 子进程的退出码必须是 0（真的跑完了一轮），不是 2（用法错误）。
        Assert.Equal(ExitCodes.Success, history[0]!["exitCode"]!.GetValue<int>());
    }

    [Fact]
    public async Task JSON_模式只输出一份信封_不出现双信封()
    {
        AddTask();

        var result = await RunAsync(
                "--json",
                "monitor", "serve",
                "--task-id", "s1",
                "--interval", "0",
                "--max-rounds", "1",
                "--log-path", Path.Combine(_root, "logs", "monitor.log"))
            ;

        Assert.Equal(ExitCodes.Success, result.Code);

        // 信封是 **pretty-print** 的多行 JSON（JsonEnvelope.WriteIndented = true），
        // 所以不能按行数判。数「信封头」出现几次：一个信封恰好一份 schemaVersion。
        // 双信封的坑是真踩过的：后台轮次一旦复用主 context，--json 下 stdout 会多出一份。
        var envelopes = result.Output.Split("\"schemaVersion\"", StringSplitOptions.None).Length - 1;

        Assert.Equal(1, envelopes);
        Assert.Contains("\"supervisor\"", result.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    private void AddTask()
    {
        var result = Run(
            "task", "add",
            "--name", "常驻监控任务",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--task-id", "s1");

        Assert.Equal(ExitCodes.Success, result.Code);
    }

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }

    private async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = await CommandLine.RunAsync([.. full], output, error, CancellationToken.None)
            ;

        return (code, output.ToString(), error.ToString());
    }

    /// <summary>边写边读（监管者还持着写句柄）。</summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
