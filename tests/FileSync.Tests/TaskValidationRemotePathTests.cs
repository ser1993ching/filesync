using FileSync.Abstractions.Tasks;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 配置校验里的「远端」判定（T2.2）。
///
/// 两条要点：
/// <list type="number">
/// <item>远端（UNC 或网络映射盘）的同步 root **不在配置期**判存在性 ——
/// 共享掉线与路径写错在文件系统层分不开，交给探测层判定并报「端点不可用」（6）；</item>
/// <item>卷身份比较前必须把映射盘还原成 UNC，否则 <c>Z:\data</c> 与
/// <c>\\nas\share\.state</c> 会被判成跨卷，把「回收区放在同一个共享里」的正确配置误拒。</item>
/// </list>
/// </summary>
public sealed class TaskValidationRemotePathTests : IDisposable
{
    private readonly string _root;
    private readonly string _rootA;
    private readonly string _stateRoot;

    private static readonly FakeNetworkDriveResolver Resolver =
        new(("Z:", @"\\nas\share"));

    public TaskValidationRemotePathTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-cfg-{Guid.NewGuid():N}"[..24]);
        _rootA = Path.Combine(_root, "a");
        _stateRoot = Path.Combine(_root, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_stateRoot);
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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void 映射盘与它背后的UNC_判定为同一个卷_回收区配置不再被误拒()
    {
        var definition = new TaskDefinition
        {
            TaskId = "mapped",
            Name = "映射盘",
            RootA = _rootA,
            RootB = @"Z:\data",
            StateRootB = @"\\nas\share\.filesync-state",
            DeleteModeB = DeleteMode.Recycle,
        };

        // 不抛异常即通过：同卷 → 不该被「跨卷回收」校验拦下。
        TaskValidation.Validate(definition, _stateRoot, Resolver);
    }

    [Fact]
    public void 映射盘与它背后的UNC_不同共享_仍然判为跨卷()
    {
        var definition = new TaskDefinition
        {
            TaskId = "mapped-other",
            Name = "映射盘不同共享",
            RootA = _rootA,
            RootB = @"Z:\data",
            StateRootB = @"\\other\share\.filesync-state",
            DeleteModeB = DeleteMode.Recycle,
        };

        var error = Assert.Throws<TaskConfigurationException>(
            () => TaskValidation.Validate(definition, _stateRoot, Resolver));

        Assert.Contains("不在同一卷", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 映射盘同步root不存在_不在配置期报配置错误()
    {
        // Z:\data 当前没建 —— 对远端来说这不是「配置写错」，而是端点还没就绪，
        // 由探测层报「端点不可用」（退出码 6）。
        var definition = new TaskDefinition
        {
            TaskId = "mapped-missing",
            Name = "映射盘缺失目录",
            RootA = _rootA,
            RootB = @"Z:\not-created-yet",
            DeleteModeB = DeleteMode.Permanent,
            AcknowledgeUnrecoverableDeletes = true,
        };

        TaskValidation.Validate(definition, _stateRoot, Resolver);
    }

    [Fact]
    public void 本地同步root不存在_仍然是配置错误()
    {
        var definition = new TaskDefinition
        {
            TaskId = "local-missing",
            Name = "本地缺失目录",
            RootA = _rootA,
            RootB = Path.Combine(_root, "not-created-yet"),
            DeleteModeB = DeleteMode.Permanent,
            AcknowledgeUnrecoverableDeletes = true,
        };

        var error = Assert.Throws<TaskConfigurationException>(
            () => TaskValidation.Validate(definition, _stateRoot, Resolver));

        Assert.Contains("不存在或不是目录", error.Message, StringComparison.Ordinal);
    }
}
