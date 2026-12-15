using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// NAS 掉线时 CLI 的行为（NAS 断开韧性，端到端）。
///
/// 背景：真实 NAS 现在不可用（本轮没有 NAS 可测），但「NAS 掉线」这个形态本身
/// 可以在本地用**不可达的 UNC** 复现 —— 这正是产品必须处理好的场景：
/// 用户早上开着监控，NAS 掉线了，监控不该变成刷屏的机器，也不该假装成功，更不该崩。
///
/// 盯四件事：
/// <list type="number">
/// <item><b>退出码是 6（端点不可用）</b>，不是 0：脚本必须能看出「NAS 一直没通」；</item>
/// <item><b>不崩</b>：NAS 侧数据目录建不出来时，曾经是一个未处理异常直接把进程带崩；</item>
/// <item><b>本地文件一个都不许少</b>：NAS 不可达绝不能变成「远端没有 → 删掉」；</item>
/// <item><b>回答只有一次</b>：不可达时只报一次，不是一轮一行。</item>
/// </list>
/// </summary>
public sealed class HostCliMonitorUnavailableTests : IDisposable
{
    /// <summary>不可达的共享（环回地址上没有这个共享 → 立刻失败，不会等超时）。</summary>
    private const string UnreachableNas = @"\\127.0.0.1\nosuchshare\filesync";

    /// <summary>NAS 侧数据目录（必须与同步 root 在同一个共享里，否则回收就不是原子的）。</summary>
    private const string UnreachableNasState = @"\\127.0.0.1\nosuchshare\.filesync-state";

    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _rootA;

    public HostCliMonitorUnavailableTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-mon-down-{Guid.NewGuid():N}"[..28]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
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

    [Fact]
    public void NAS不可达_monitor拒绝启动_退出码6()
    {
        AddTaskWithUnreachableNas();

        var result = Run("monitor", "--task-id", "nas-down", "--interval", "0", "--max-rounds", "1");

        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);
    }

    [Fact]
    public void NAS不可达_不崩_给出可读的回答()
    {
        AddTaskWithUnreachableNas();

        var result = Run("monitor", "--task-id", "nas-down", "--interval", "0", "--max-rounds", "1");

        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);
        Assert.Contains("无法创建", result.Error + result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void NAS不可达_本地文件一个都不许少()
    {
        AddTaskWithUnreachableNas();

        var local = Path.Combine(_rootA, "重要文件.txt");
        File.WriteAllText(local, "不能因为 NAS 掉线就没了");

        var result = Run("monitor", "--task-id", "nas-down", "--interval", "0", "--max-rounds", "1");

        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);
        Assert.True(File.Exists(local), "NAS 不可达时本地文件被删了 —— 伪删除防线失效。");
        Assert.Equal("不能因为 NAS 掉线就没了", File.ReadAllText(local));
    }

    [Fact]
    public void NAS不可达_回答只有一次_不刷屏()
    {
        AddTaskWithUnreachableNas();

        var result = Run("monitor", "--task-id", "nas-down", "--interval", "0", "--max-rounds", "5");

        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);

        var lines = (result.Error + result.Output)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        Assert.True(
            lines.Length <= 3,
            $"不可达时的输出行数过多（{lines.Length} 行）：{string.Join(" | ", lines)}");
    }

    [Theory]
    [InlineData("sync", "--run")]
    [InlineData("recover")]
    [InlineData("monitor")]
    public void NAS不可达_所有装配端点的命令_都是退出码6而不是崩溃(string command, params string[] extra)
    {
        AddTaskWithUnreachableNas();

        var result = Run([command, "--task-id", "nas-down", .. extra]);

        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);
        Assert.DoesNotContain("Unhandled exception", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void NAS不可达_status仍然可用_因为它不碰端点()
    {
        AddTaskWithUnreachableNas();

        var result = Run("status", "--task-id", "nas-down");

        // status 只读任务定义与本地状态：NAS 掉线不该让它查不了任务。
        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("nas-down", result.Output, StringComparison.Ordinal);
    }

    private void AddTaskWithUnreachableNas()
    {
        // 直接写任务定义：task add 会探测端点（不可达 → 拒绝），
        // 而真实场景是「任务早就建好了，NAS 才掉线的」。
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = "nas-down",
            Name = "NAS 掉线",
            RootA = _rootA,
            RootB = UnreachableNas,
            StateRootB = UnreachableNasState,
        });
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
}
