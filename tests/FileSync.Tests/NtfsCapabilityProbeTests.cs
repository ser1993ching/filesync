using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Ntfs;

namespace FileSync.Tests;

/// <summary>
/// 共享一次探测结果的夹具。探测会创建临时目录、打开卷设备，代价较高。
/// </summary>
public sealed class NtfsProbeFixture : IDisposable
{
    public NtfsProbeFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "filesync-probe-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Report = new NtfsCapabilityProbe(Root).Probe();
    }

    public string Root { get; }

    public NtfsCapabilityReport Report { get; }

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
public class NtfsCapabilityProbeTests : IClassFixture<NtfsProbeFixture>
{
    private readonly NtfsProbeFixture _fixture;

    public NtfsCapabilityProbeTests(NtfsProbeFixture fixture) => _fixture = fixture;

    [Fact]
    public void Probe_Covers_All_Expected_Capabilities()
    {
        var names = _fixture.Report.Findings.Select(f => f.Name).ToArray();

        Assert.Contains("原子创建（CREATE_NEW 不覆盖）", names);
        Assert.Contains("替换语义（目标未被打开，File.Move overwrite）", names);
        Assert.Contains("替换语义（目标被打开且共享 Delete，File.Move overwrite）", names);
        Assert.Contains("非 POSIX 替换语义（目标被独占打开时）", names);
        Assert.Contains("原子替换（SetFileInformationByHandle / FileRenameInfoEx）", names);
        Assert.Contains("同目录重命名（句柄保持打开）", names);
        Assert.Contains("文件锁 / 独占共享", names);
        Assert.Contains("Flush / WriteThrough 可用性", names);
        Assert.Contains("时间戳精度", names);
        Assert.Contains("文件 ID 稳定性", names);
        Assert.Contains("大小写折叠行为", names);
        Assert.Contains("长路径（> MAX_PATH）", names);
        Assert.Contains("备用数据流（ADS）", names);
        Assert.Contains("USN Journal 可用性", names);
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
    public void Probe_Leaves_No_Residue_In_Probe_Root()
    {
        var leftovers = Directory.GetDirectories(_fixture.Root, "filesync-probe-*");

        Assert.Empty(leftovers);
    }
}
