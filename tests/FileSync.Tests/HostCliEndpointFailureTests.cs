using System.Diagnostics;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 端点不可用时的**诊断正确性**门禁（T2.2）。
///
/// 盯的是「配置看起来对、实际不可用」这一类现场：
/// 退出码必须落在「端点或环境不可用（6）」而不是「配置校验失败（3）」，
/// 提示必须点明到底是**不可写/权限不足**、**共享或主机不可达**、还是**路径不存在**。
///
/// 判错方向的代价不对称：
/// 把环境问题报成配置写错 → 用户去改配置，改半天还是跑不通；
/// 把配置写错报成环境问题 → 用户一直等 NAS 恢复。
/// </summary>
public sealed class HostCliEndpointFailureTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public HostCliEndpointFailureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-endpoint-{Guid.NewGuid():N}"[..24]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        AllowWrite(_rootB);

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 不可写

    [Fact]
    public void 端点不可写_返回6_并点明权限不足()
    {
        // 前条件：造一个「当前进程不可写」的目录（真实 ACL，不提权、不需要管理员）。
        DenyWrite(_rootB);

        // task add 只管配置，不碰端点 —— 这是有意为之（不写用户目录、与能力探测同一原则）。
        // 因此「配置写对了但端点不可用」必须由 sync --run 报出来。
        var add = Run(
            "task", "add",
            "--task-id", "denied",
            "--name", "不可写端点",
            "--root-a", _rootA,
            "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var run = Run("sync", "--task-id", "denied", "--run");

        // 关键断言：6（端点或环境不可用），不是 3（配置校验失败）。
        Assert.Equal(ExitCodes.EndpointUnavailable, run.Code);
        Assert.Equal(6, run.Code);

        // 提示必须点明「权限/不可写」，并带上原始 Win32 错误码。
        Assert.Contains("权限", run.Error, StringComparison.Ordinal);
        Assert.Contains("Win32 错误 5", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 端点不可写_不得被报成配置校验失败()
    {
        DenyWrite(_rootB);

        Run(
            "task", "add",
            "--task-id", "denied2",
            "--name", "不可写端点2",
            "--root-a", _rootA,
            "--root-b", _rootB);

        var run = Run("sync", "--task-id", "denied2", "--run");

        Assert.NotEqual(ExitCodes.ConfigurationInvalid, run.Code);
        Assert.DoesNotContain("不存在或不是目录", run.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 远端不可达

    [Fact]
    public void 远端主机不可达_返回6_并点明共享或主机不可达()
    {
        // .invalid 顶级域保证解析不到（RFC 2606 保留段），不需要真 NAS 也能复现「端点不可达」。
        var unreachable = @"\\filesync-nonexistent-host.invalid\filesync";

        var add = Run(
            "task", "add",
            "--task-id", "unreachable",
            "--name", "不可达端点",
            "--root-a", _rootA,
            "--root-b", unreachable,
            // 远端 + 默认回收区会被「跨卷」校验挡下（退出码 3，那是另一件事）；
            // 这里要测的是端点不可达，所以显式声明该侧不产生回收对象。
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");
        Assert.Equal(ExitCodes.Success, add.Code);

        var run = Run("sync", "--task-id", "unreachable", "--run");

        Assert.Equal(ExitCodes.EndpointUnavailable, run.Code);
        Assert.Contains("不可达", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 本地同步root不存在_返回3_仍然是配置问题()
    {
        // 反方向也要守住：本地路径不存在就是配置写错，不能一律报 6。
        var missing = Path.Combine(_root, "no-such-dir");

        var add = Run(
            "task", "add",
            "--task-id", "missing-local",
            "--name", "本地缺失",
            "--root-a", _rootA,
            "--root-b", missing);

        Assert.Equal(ExitCodes.ConfigurationInvalid, add.Code);
        Assert.Equal(3, add.Code);
        Assert.Contains("不存在或不是目录", add.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// 用 <c>icacls</c> 拒绝当前用户写入这个目录（真实 ACL，不提权）。
    /// 拒绝后**立即验证前条件**：造不出「不可写」就必须直接红，不许静默通过。
    /// </summary>
    private void DenyWrite(string path)
    {
        var result = RunIcacls(path, "/deny", $"{Environment.UserName}:(W)");
        Assert.True(result == 0, $"icacls /deny 失败（退出码 {result}），无法造出不可写场景。");

        Assert.ThrowsAny<UnauthorizedAccessException>(
            () => File.WriteAllText(Path.Combine(path, "probe.txt"), "x"));
    }

    private void AllowWrite(string path)
    {
        RunIcacls(path, "/remove:d", Environment.UserName);
    }

    private static int RunIcacls(string path, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("icacls")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add(path);

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode;
    }
}
