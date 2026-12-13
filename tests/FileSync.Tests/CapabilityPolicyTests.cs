using FileSync.Abstractions.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 端点能力 → 行为判定表（T2.1；`docs/v3-NAS与本地文件系统适配层.md` §4、§7）。
///
/// 盯三件事：
/// <list type="number">
/// <item>破坏性动作在**旧版本无法恢复**时一律拒绝，不允许用危险手段（递归删除、直接 delete）绕过；</item>
/// <item>缺能力时先降级，但**不得把降级说成强语义**（例如没有 DurableFlush 就不能宣称已落盘）；</item>
/// <item>能力全无（未探测/探测失败）时结论必须与最保守的实机一致。</item>
/// </list>
/// </summary>
public sealed class CapabilityPolicyTests
{
    private const string StateRoot = @"C:\state\task-1";

    private const EndpointCapabilities FullCapabilities =
        EndpointCapabilities.AtomicCreate
        | EndpointCapabilities.SameDirectoryRename
        | EndpointCapabilities.AtomicReplace
        | EndpointCapabilities.DurableFlush
        | EndpointCapabilities.StableFileId
        | EndpointCapabilities.PersistentFileId
        | EndpointCapabilities.UsnJournal
        | EndpointCapabilities.ChangeNotification
        | EndpointCapabilities.RecycleBin
        | EndpointCapabilities.EmptyDirectoryRecycle
        | EndpointCapabilities.ReliableLease;

    [Fact]
    public void 只读端点_写操作被拒绝()
    {
        var policy = PolicyOf(FullCapabilities | EndpointCapabilities.ReadOnly);

        var decision = policy.Evaluate(EndpointBehavior.Write);

        Assert.Equal(CapabilityVerdict.Refused, decision.Verdict);
        Assert.True(decision.IsRefused);
        Assert.False(decision.CanProceed);
    }

    [Fact]
    public void 能力全无_未探测时按最保守实机处理()
    {
        // Capabilities.None 就是「探测失败 / 能力未知」：规范要求按最保守处理。
        var policy = PolicyOf(EndpointCapabilities.None);

        // 写本身不因「未知」被拒（只读是显式标志），但每一步都要降级。
        Assert.Equal(CapabilityVerdict.Allowed, policy.Evaluate(EndpointBehavior.Write).Verdict);
        Assert.Equal(CapabilityVerdict.Degraded, policy.Evaluate(EndpointBehavior.CreateFile).Verdict);

        // 破坏性动作全部拒绝：既不能原子替换也没有回收区 → 旧版本不可恢复。
        foreach (var behavior in new[]
                 {
                     EndpointBehavior.OverwriteExistingFile,
                     EndpointBehavior.RecycleFile,
                     EndpointBehavior.RecycleEmptyDirectory,
                     EndpointBehavior.MultiClientLease,
                 })
        {
            var decision = policy.Evaluate(behavior);
            Assert.Equal(CapabilityVerdict.Refused, decision.Verdict);
            Assert.Contains(behavior.ToString(), decision.Behavior.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void 能力齐全_全部允许()
    {
        var policy = PolicyOf(FullCapabilities);

        foreach (var decision in policy.Describe())
        {
            Assert.Equal(CapabilityVerdict.Allowed, decision.Verdict);
            Assert.Equal(EndpointCapabilities.None, decision.Missing);
        }
    }

    [Fact]
    public void 缺原子替换但有回收区_覆盖降级为先进回收区再替换()
    {
        var policy = PolicyOf(FullCapabilities & ~EndpointCapabilities.AtomicReplace);

        var decision = policy.Evaluate(EndpointBehavior.OverwriteExistingFile);

        Assert.Equal(CapabilityVerdict.Degraded, decision.Verdict);
        Assert.True(decision.CanProceed);
        Assert.Equal(EndpointCapabilities.AtomicReplace, decision.Missing);
        Assert.Contains("回收区", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 缺原子替换且没有回收区_覆盖被拒绝()
    {
        // 两个能力同时缺失 = 旧版本无处可去：覆盖等于不可恢复的数据丢失。
        var policy = PolicyOf(
            FullCapabilities & ~(EndpointCapabilities.AtomicReplace | EndpointCapabilities.RecycleBin),
            stateRoot: string.Empty);

        var decision = policy.Evaluate(EndpointBehavior.OverwriteExistingFile);

        Assert.Equal(CapabilityVerdict.Refused, decision.Verdict);
        Assert.Contains("无法恢复", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 没有任务数据目录_回收区相关动作全部拒绝()
    {
        // 回收区落在任务数据目录下（<state>/recycle）：没有数据目录就没有回收区。
        var policy = PolicyOf(FullCapabilities, stateRoot: string.Empty);

        Assert.Equal(CapabilityVerdict.Refused, policy.Evaluate(EndpointBehavior.RecycleFile).Verdict);
        Assert.Equal(CapabilityVerdict.Refused, policy.Evaluate(EndpointBehavior.RecycleEmptyDirectory).Verdict);
    }

    [Fact]
    public void 缺仅空目录语义_目录删除被拒绝_且明确禁止递归删除降级()
    {
        var policy = PolicyOf(FullCapabilities & ~EndpointCapabilities.EmptyDirectoryRecycle);

        var decision = policy.Evaluate(EndpointBehavior.RecycleEmptyDirectory);

        Assert.Equal(CapabilityVerdict.Refused, decision.Verdict);
        Assert.Equal(EndpointCapabilities.EmptyDirectoryRecycle, decision.Missing);
        Assert.Contains("递归删除", decision.Reason, StringComparison.Ordinal);

        // 文件删除不受这条影响（两者是独立能力）。
        Assert.Equal(CapabilityVerdict.Allowed, policy.Evaluate(EndpointBehavior.RecycleFile).Verdict);
    }

    [Fact]
    public void 缺DurableFlush_仍然写但不宣称已落盘()
    {
        var policy = PolicyOf(FullCapabilities & ~EndpointCapabilities.DurableFlush);

        var decision = policy.Evaluate(EndpointBehavior.ClaimDurability);

        Assert.Equal(CapabilityVerdict.Degraded, decision.Verdict);
        Assert.Contains("不宣称", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 缺稳定文件ID_降级为指纹比较_缺持久ID则重启后不可信()
    {
        var noStable = PolicyOf(FullCapabilities & ~EndpointCapabilities.StableFileId);
        Assert.Equal(CapabilityVerdict.Degraded, noStable.Evaluate(EndpointBehavior.TrustFileIdentity).Verdict);

        // 只有 StableFileId 而没有 PersistentFileId：本进程内可信，重启后不可信。
        var noPersistent = PolicyOf(FullCapabilities & ~EndpointCapabilities.PersistentFileId);
        Assert.Equal(CapabilityVerdict.Allowed, noPersistent.Evaluate(EndpointBehavior.TrustFileIdentity).Verdict);

        var acrossRestart = noPersistent.Evaluate(EndpointBehavior.TrustFileIdentityAcrossRestart);
        Assert.Equal(CapabilityVerdict.Degraded, acrossRestart.Verdict);
        Assert.Contains("重启", acrossRestart.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 缺USN与变化通知_只降级不阻塞()
    {
        var policy = PolicyOf(FullCapabilities & ~(EndpointCapabilities.UsnJournal | EndpointCapabilities.ChangeNotification));

        Assert.Equal(CapabilityVerdict.Degraded, policy.Evaluate(EndpointBehavior.IncrementalScan).Verdict);
        Assert.Equal(CapabilityVerdict.Degraded, policy.Evaluate(EndpointBehavior.TrustChangeNotifications).Verdict);
    }

    [Fact]
    public void 缺可信租约_拒绝多客户端()
    {
        var policy = PolicyOf(FullCapabilities & ~EndpointCapabilities.ReliableLease);

        var decision = policy.Evaluate(EndpointBehavior.MultiClientLease);

        Assert.Equal(CapabilityVerdict.Refused, decision.Verdict);
        Assert.Contains("单客户端", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 整张表覆盖每一个行为_且每行都有说明()
    {
        // 新增行为忘了给规则时这条会红：表是对外输出的（doctor / UI），不许有空洞。
        var policy = PolicyOf(FullCapabilities);

        var behaviors = Enum.GetValues<EndpointBehavior>().ToList();
        var described = policy.Describe();

        Assert.Equal(behaviors.Count, described.Count);
        Assert.Equal(behaviors, described.Select(d => d.Behavior).ToList());

        foreach (var decision in described)
        {
            Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
        }
    }

    [Fact]
    public void 探测证据_按版本与探测时间判定()
    {
        Assert.False(PolicyOf(FullCapabilities).IsProbed);

        var probed = new CapabilityPolicy(Descriptor(FullCapabilities) with
        {
            CapabilityVersion = 1,
            ProbedAt = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
        });

        Assert.True(probed.IsProbed);
    }

    // ---------------------------------------------------------------- 辅助

    private static CapabilityPolicy PolicyOf(EndpointCapabilities capabilities, string stateRoot = StateRoot) =>
        new(Descriptor(capabilities, stateRoot));

    private static EndpointDescriptor Descriptor(EndpointCapabilities capabilities, string stateRoot = StateRoot) => new()
    {
        EndpointId = "endpoint-1",
        Kind = EndpointKind.LocalNtfs,
        OriginalRootPath = @"C:\root",
        CanonicalRootPath = @"C:\root",
        StateRootPath = stateRoot,
        Capabilities = capabilities,
    };
}
