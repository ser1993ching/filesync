using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 远端端点的**异常诊断**（T2.2，真机）。
///
/// 三个必须分清的情形，分错方向的代价是对称的：
/// <list type="bullet">
/// <item>共享不存在 / 主机不可达 → **环境问题**（退出码 6，等 NAS 恢复或改共享名）；</item>
/// <item>共享可达但目录没建 → **路径写错或没建**（退出码 6，但提示必须点明「路径不存在」，
/// 而且**绝不能偷偷把目录建出来** —— 旧实现的探测会 CreateDirectory，于是「路径写错」
/// 被变成「在 NAS 上建了个新目录」，用户的文件被复制进一个谁也没打算用的地方）；</item>
/// <item>目录不可写 → **权限/凭据问题**（退出码 6，提示必须点明「不可写/权限」）。</item>
/// </list>
///
/// 需要真实 SMB 端点：环境变量 <c>FILESYNC_PROBE_SMB_ROOT</c>。
/// </summary>
public sealed class SmbRemoteDiagnosticsTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _localA;
    private readonly string _shareRoot;
    private readonly List<string> _createdOnNas = [];

    public SmbRemoteDiagnosticsTests()
    {
        var uncRoot = SmbTestEndpoint.Root
            ?? throw new InvalidOperationException("SMB 端点未配置。");

        _root = Path.Combine(Path.GetTempPath(), $"filesync-smbdiag-{Guid.NewGuid():N}"[..24]);
        _dataRoot = Path.Combine(_root, "data");
        _localA = Path.Combine(_root, "a");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_localA);

        Assert.True(
            FileSync.Platform.Windows.Endpoints.WindowsPathIdentity.TryGetShareRoot(
                uncRoot,
                out var shareRoot,
                FileSync.Platform.Windows.Endpoints.SystemNetworkDriveResolver.Instance),
            $"无法从 {uncRoot} 推出共享根。");

        _shareRoot = shareRoot;
    }

    public void Dispose()
    {
        foreach (var path in _createdOnNas)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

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

    [SmbFact]
    public void 共享可达但目录不存在_报路径不存在_且不得偷偷把目录建出来()
    {
        var missing = Path.Combine(_shareRoot, $"night-t37-missing-{Guid.NewGuid():N}"[..40]);

        Assert.False(Directory.Exists(missing), "前条件：这个目录必须不存在。");

        var taskId = "smb-missing";
        var add = Run(
            "task", "add",
            "--task-id", taskId,
            "--name", taskId,
            "--root-a", _localA,
            "--root-b", missing,
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");
        Assert.Equal(ExitCodes.Success, add.Code);

        var run = Run("sync", "--task-id", taskId, "--run");

        Assert.Equal(ExitCodes.EndpointUnavailable, run.Code);
        Assert.Contains("路径不存在", run.Error, StringComparison.Ordinal);
        Assert.Contains("Win32 错误 3", run.Error, StringComparison.Ordinal);

        // 最要紧的一条：**不得**把这个目录建出来。
        Assert.False(Directory.Exists(missing), "探测把不存在的远端目录偷偷建出来了 —— 路径写错会变成在 NAS 上乱建目录。");
    }

    [SmbFact]
    public void 共享不存在_报共享或主机不可达()
    {
        // 服务器上不存在的共享名（Samba 回 ERROR_BAD_NET_NAME / 67）。
        var missingShare = @"\\192.168.1.101\filesync-nosuchshare-t37";

        var taskId = "smb-no-share";
        var add = Run(
            "task", "add",
            "--task-id", taskId,
            "--name", taskId,
            "--root-a", _localA,
            "--root-b", missingShare,
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");
        Assert.Equal(ExitCodes.Success, add.Code);

        var run = Run("sync", "--task-id", taskId, "--run");

        Assert.Equal(ExitCodes.EndpointUnavailable, run.Code);
        Assert.Contains("不可达", run.Error, StringComparison.Ordinal);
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
