using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// SMB 端点的发现方式：环境变量 <c>FILESYNC_PROBE_SMB_ROOT</c> 指向一个可写的 UNC 根目录。
/// 未设置时相关用例整体跳过，不允许用本地路径假装 SMB 端点。
/// </summary>
public static class SmbTestEndpoint
{
    public const string RootVariable = "FILESYNC_PROBE_SMB_ROOT";

    public static string? Root
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(RootVariable);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    public static bool IsAvailable => Root is not null;
}

/// <summary>仅在配置了 SMB 端点时运行的用例。</summary>
public sealed class SmbFactAttribute : FactAttribute
{
    public SmbFactAttribute()
    {
        if (!SmbTestEndpoint.IsAvailable)
        {
            Skip = $"未设置 {SmbTestEndpoint.RootVariable}，跳过 SMB 端点用例。";
        }
    }
}

/// <summary>
/// 阶段 0 实验四的回归门禁：把 SMB 端点的实测语义固定成断言。
///
/// SMB 结论来自可复现探测（见 docs/experiments/04-smb-endpoint-capability.md）。
/// 本类不验证 NAS 硬件，只验证"SMB 端点与本地 NTFS 端点的能力差异被如实反映"。
/// </summary>
public class SmbEndpointCapabilityTests : IDisposable
{
    private readonly EndpointCapabilityReport _report;

    public SmbEndpointCapabilityTests()
    {
        var root = SmbTestEndpoint.Root
            ?? throw new InvalidOperationException("SMB 端点未配置。");

        _report = new EndpointCapabilityProbe(root).Probe();
    }

    public void Dispose()
    {
    }

    [SmbFact]
    public void Probe_Targets_An_Smb_Endpoint()
    {
        Assert.Equal(EndpointKind.SmbUnc, _report.Kind);
        Assert.Equal("SMB", _report.FileSystemType);
    }

    [SmbFact]
    public void Atomic_Replace_Is_Not_Available_On_Smb()
    {
        // 实测：Windows SMB 与 Samba 均以 Win32 错误 87 拒绝 FileRenameInfoEx。
        var finding = _report.Find("原子替换（SetFileInformationByHandle / FileRenameInfoEx）");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Unsupported, finding!.Support);
        Assert.False(_report.Capabilities.HasFlag(EndpointCapabilities.AtomicReplace));
    }

    [SmbFact]
    public void Degraded_Commit_Protocol_Is_Executable_On_Smb()
    {
        // 原子替换不可用时，唯一安全的自动覆盖路径是降级协议，必须实测可用。
        var finding = _report.Find("降级提交协议（旧版本移入回收区 → 新文件移入正式路径 → 复核）");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Supported, finding!.Support);
        Assert.True(_report.Capabilities.HasFlag(EndpointCapabilities.RecycleBin));
    }

    [SmbFact]
    public void Usn_Journal_Is_Never_Claimed_On_Smb()
    {
        Assert.False(_report.Capabilities.HasFlag(EndpointCapabilities.UsnJournal));
    }

    [SmbFact]
    public void Lease_Primitive_Is_Available_On_Smb()
    {
        // 任务租约依赖原子创建，实测在两种 SMB 服务端上都成立。
        Assert.True(_report.Capabilities.HasFlag(EndpointCapabilities.AtomicCreate));
        Assert.True(_report.Capabilities.HasFlag(EndpointCapabilities.ReliableLease));
    }

    [SmbFact]
    public void Durable_Flush_Is_Not_Claimed_Without_Durability_Evidence()
    {
        // FlushFileBuffers 返回成功不等于服务端已持久化，不得据此声明 DurableFlush。
        Assert.False(_report.Capabilities.HasFlag(EndpointCapabilities.DurableFlush));
    }

    [SmbFact]
    public void Change_Notification_Is_Claimed_Only_When_A_Real_Notification_Arrived()
    {
        // 变化通知是「能不能拿到提示」的能力位：置位只代表能拿到提示，不代表提示可信。
        // 结论必须来自实测（真的改一个文件看通知能不能到）。
        var finding = _report.Find("变化通知（SMB Change Notification / 目录通知）");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Supported, finding!.Support);
        Assert.Contains("本目录变化通知=收到", finding.Evidence, StringComparison.Ordinal);
        Assert.True(_report.Capabilities.HasFlag(EndpointCapabilities.ChangeNotification));
    }

    [SmbFact]
    public void Probe_Leaves_No_Residue_In_Share()
    {
        var leftovers = Directory.GetDirectories(_report.ProbeRoot, "filesync-probe-*");

        Assert.Empty(leftovers);
    }
}
