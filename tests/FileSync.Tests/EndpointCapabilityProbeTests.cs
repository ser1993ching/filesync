using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 共享一次探测结果的夹具。探测会创建临时目录、打开卷设备，代价较高。
/// </summary>
public sealed class EndpointProbeFixture : IDisposable
{
    public EndpointProbeFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "filesync-probe-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Report = new EndpointCapabilityProbe(Root).Probe();
    }

    public string Root { get; }

    public EndpointCapabilityReport Report { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// 阶段 0 实验的回归门禁：把 NTFS 侧的关键语义固定成断言，避免后续实现悄悄退化。
/// </summary>
public class EndpointCapabilityProbeTests : IClassFixture<EndpointProbeFixture>
{
    private readonly EndpointProbeFixture _fixture;

    public EndpointCapabilityProbeTests(EndpointProbeFixture fixture) => _fixture = fixture;

    [Fact]
    public void Probe_Covers_All_Expected_Capabilities()
    {
        var names = _fixture.Report.Findings.Select(f => f.Name).ToArray();

        Assert.Contains("原子创建（CREATE_NEW 不覆盖）", names);
        Assert.Contains("替换语义（目标未被打开，File.Move overwrite）", names);
        Assert.Contains("替换语义（目标被打开且共享 Delete，File.Move overwrite）", names);
        Assert.Contains("非 POSIX 替换语义（目标被独占打开时）", names);
        Assert.Contains("原子替换（SetFileInformationByHandle / FileRenameInfoEx）", names);
        Assert.Contains("降级提交协议（旧版本移入回收区 → 新文件移入正式路径 → 复核）", names);
        Assert.Contains("同目录重命名（句柄保持打开）", names);
        Assert.Contains("文件锁 / 独占共享", names);
        Assert.Contains("Flush / WriteThrough 可用性", names);
        Assert.Contains("时间戳精度", names);
        Assert.Contains("文件 ID 稳定性", names);
        Assert.Contains("大小写折叠行为", names);
        Assert.Contains("长路径（> MAX_PATH）", names);
        Assert.Contains("备用数据流（ADS）", names);
        Assert.Contains("USN Journal 可用性", names);
        Assert.Contains("变化通知（SMB Change Notification / 目录通知）", names);
    }

    [Fact]
    public void No_Finding_Leaves_An_Unresolved_Probe_Error()
    {
        var inconclusive = _fixture.Report.Findings
            .Where(f => f.Support == CapabilitySupport.Inconclusive)
            .Select(f => f.Name)
            .ToArray();

        Assert.Empty(inconclusive);
    }

    [Fact]
    public void Atomic_Create_Is_Exclusive()
    {
        var finding = _fixture.Report.Find("原子创建（CREATE_NEW 不覆盖）");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Supported, finding!.Support);
    }

    [Fact]
    public void Atomic_Replace_Is_Available_On_Ntfs()
    {
        if (!string.Equals(_fixture.Report.FileSystemType, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var finding = _fixture.Report.Find("原子替换（SetFileInformationByHandle / FileRenameInfoEx）");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Supported, finding!.Support);
        Assert.Contains("原子替换成立", finding.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void File_Move_Overwrite_Is_Not_Usable_As_Commit_Primitive()
    {
        var finding = _fixture.Report.Find("替换语义（目标被打开且共享 Delete，File.Move overwrite）");

        Assert.NotNull(finding);
        Assert.Contains("替换被拒绝", finding!.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void File_Id_Is_Stable_Across_Reopen_And_Rename()
    {
        var finding = _fixture.Report.Find("文件 ID 稳定性");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Supported, finding!.Support);
    }

    [Fact]
    public void Derived_Capabilities_Include_Verified_Primitives()
    {
        var capabilities = _fixture.Report.Capabilities;

        Assert.True(capabilities.HasFlag(EndpointCapabilities.AtomicCreate));
        Assert.True(capabilities.HasFlag(EndpointCapabilities.SameDirectoryRename));
        Assert.True(capabilities.HasFlag(EndpointCapabilities.StableFileId));
        Assert.True(capabilities.HasFlag(EndpointCapabilities.ReliableLease));
    }

    [Fact]
    public void Endpoint_Without_AtomicReplace_Must_Keep_A_Degraded_Commit_Path()
    {
        // 端点不支持原子替换时，自动覆盖只能走降级协议；降级协议不可用则必须拒绝覆盖。
        var capabilities = _fixture.Report.Capabilities;

        if (!capabilities.HasFlag(EndpointCapabilities.AtomicReplace))
        {
            Assert.True(
                capabilities.HasFlag(EndpointCapabilities.RecycleBin),
                "端点既不支持原子替换，也不支持降级提交协议，禁止自动覆盖。");
        }
    }

    [Fact]
    public void Durable_Flush_Is_Not_Claimed_Without_Durability_Evidence()
    {
        // FlushFileBuffers 成功不等于服务端持久化；未取得掉电证据前不得声明 DurableFlush。
        Assert.False(_fixture.Report.Capabilities.HasFlag(EndpointCapabilities.DurableFlush));
    }

    [Fact]
    public void Change_Notification_Is_Claimed_Only_When_A_Real_Notification_Arrived()
    {
        // 变化通知的结论必须来自**真的收到一条通知**，不是“应该可以”。
        // 本机（本地卷）上目录通知一定可用，所以这里必须有证据。
        var finding = _fixture.Report.Find("变化通知（SMB Change Notification / 目录通知）");

        Assert.NotNull(finding);
        Assert.Equal(CapabilitySupport.Supported, finding!.Support);
        Assert.Contains("本目录变化通知=收到", finding.Evidence, StringComparison.Ordinal);
        Assert.True(_fixture.Report.Capabilities.HasFlag(EndpointCapabilities.ChangeNotification));
    }

    [Fact]
    public void Probe_Leaves_No_Residue_In_Probe_Root()
    {
        var leftovers = Directory.GetDirectories(_fixture.Root, "filesync-probe-*");

        Assert.Empty(leftovers);
    }
}
