using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Availability;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 「链路恢复了，但服务端数据还没回来」——伪删除防线最危险的形态。
///
/// 前面的机制：
/// <list type="bullet">
/// <item><b>补偿对账窗口</b>（T2.3）：断线 → 记 `AvailabilityLost` → 下一轮强制全量且**禁止删除** →
/// 该轮健康跑完收口，**删除权限在再下一轮才恢复**（宽度只有一轮）；</item>
/// <item><b>「一侧完整但空」保护</b>（§34 真 NAS 事故留下）：远端枚举成功但 0 条目 →
/// 该侧的删除一律暂停并抛 <see cref="EmptySideGuardException"/>，等人工确认；</item>
/// <item><b>删除熔断</b>（FR-05）：删除比例/绝对数超阈值 → 拒绝执行整份计划。</item>
/// </list>
///
/// 本组用例把三者**组合**起来验收 —— 单看任何一条都不够：
/// <list type="number">
/// <item>断线后的补偿窗口里不删；</item>
/// <item><b>补偿窗口关闭后</b>远端仍然空 → 依然被空侧保护拦住（防线不是「一轮宽限」）；</item>
/// <item>数据回来 → 收敛；</item>
/// <item><b>部分数据回来</b>（远端只剩一部分）→ 这是**语义边界**：
/// 「用户自己在 NAS 上删了这几个文件」与「NAS 的数据还没回来」在文件系统层分不开，
/// 所以少量删除会照常传播（可从回收区找回），大量删除由熔断拦住。</item>
/// </list>
///
/// 全部用假端点模拟，**不需要 NAS**。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class OutageDataNotBackTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    /// <summary>B 侧的开关端点：可「断线」、可「连上了但数据没回来」，并自称 SMB/UNC。</summary>
    private readonly SwitchableEndpoint _endpointB;

    public OutageDataNotBackTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-outage-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var realB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        // B 侧必须**自称 SMB/UNC**：「远端枚举成功但为空」的保护只对远端成立
        // （本地卷看不见数据时枚举会失败，不会伪装成空目录）。
        _endpointB = new SwitchableEndpoint(realB);

        _task = new SyncTask
        {
            TaskId = "task-outage",
            Name = "outage",
            EndpointA = endpointA,
            EndpointB = _endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);
    }

    public void Dispose()
    {
        _workspace.Dispose();

        var basePath = Path.GetDirectoryName(_rootA)!;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(basePath))
                {
                    Directory.Delete(basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 断线一轮_补偿窗口内不删本地文件()
    {
        // 两个文件：断线后只藏起其中一个（远端不是全空 → 空侧保护不触发，
        // 这样测到的才是**补偿窗口**这一道防线）。
        File.WriteAllText(Path.Combine(_rootA, "留下.txt"), "内容1");
        File.WriteAllText(Path.Combine(_rootA, "少了一个.txt"), "内容2");

        await EstablishBaselineAsync();

        // 第 1 轮：B 断线 → 整轮放弃（记 AvailabilityLost）。
        _endpointB.Offline = true;

        await Assert.ThrowsAsync<EndpointException>(() => RunAsync());

        // 第 2 轮：B 连上了，但**部分数据还没回来**。
        _endpointB.Offline = false;
        _endpointB.HiddenNames.Add("少了一个.txt");

        var grace = await RunAsync();

        Assert.True(grace.CompensationPending, "断线后的下一轮必须处在补偿窗口内。");
        Assert.False(grace.DestructiveAllowed, "补偿窗口内不允许破坏性动作。");
        Assert.True(grace.Plan.SuspendedDeleteCount > 0, "补偿窗口内本该暂停的删除没有进计划。");
        Assert.True(
            File.Exists(Path.Combine(_rootA, "少了一个.txt")),
            "补偿窗口内本地文件被删了 —— 伪删除防线失效。");
    }

    [Fact]
    public async Task 断线恢复后_远端整体为空_本地文件一个不少()
    {
        await EstablishBaselineAsync();

        _endpointB.Offline = true;
        await Assert.ThrowsAsync<EndpointException>(() => RunAsync());

        _endpointB.Offline = false;
        _endpointB.HideAll = true;

        // 补偿窗口内：空侧保护直接抛「需要人工确认」，本地文件不动。
        await Assert.ThrowsAsync<EmptySideGuardException>(() => RunAsync());

        Assert.True(File.Exists(LocalFile), "远端为空时本地文件被删了 —— 伪删除防线失效。");
    }

    [Fact]
    public async Task 补偿窗口关闭后_远端仍为空_依然被空侧保护拦住()
    {
        await EstablishBaselineAsync();

        _endpointB.Offline = true;
        await Assert.ThrowsAsync<EndpointException>(() => RunAsync());

        _endpointB.Offline = false;
        _endpointB.HideAll = true;

        // 第 2 轮：补偿窗口（这一轮本来就禁止删除）。
        await Assert.ThrowsAsync<EmptySideGuardException>(() => RunAsync());

        // 第 3 轮：补偿窗口已收口，但远端**还是空的**。
        // 关键：如果防线只有「一轮宽限」，这一轮就会把本地文件删掉。
        await Assert.ThrowsAsync<EmptySideGuardException>(() => RunAsync());

        Assert.True(File.Exists(LocalFile), "补偿窗口关闭后、远端仍为空时本地文件被删了 —— 防线只有一轮宽限。");
    }

    [Fact]
    public async Task 远端数据回来_收敛到两侧一致()
    {
        await EstablishBaselineAsync();

        _endpointB.Offline = true;
        await Assert.ThrowsAsync<EndpointException>(() => RunAsync());

        _endpointB.Offline = false;
        _endpointB.HideAll = true;

        await Assert.ThrowsAsync<EmptySideGuardException>(() => RunAsync());
        await Assert.ThrowsAsync<EmptySideGuardException>(() => RunAsync());

        // 数据回来了：B 侧重新露出文件。
        _endpointB.HideAll = false;

        var recovered = await RunAsync();

        Assert.True(File.Exists(LocalFile), "数据回来后本地文件应该还在。");
        Assert.True(File.Exists(RemoteFile), "数据回来后远端文件应该还在。");
        Assert.Equal(0, recovered.Plan.DeleteCount);
    }

    [Fact]
    public async Task 远端部分缺失_少量删除会传播但可从回收区找回()
    {
        // 语义边界：「用户自己在 NAS 上删了这 1 个文件」与「NAS 的数据还没回来」
        // 在文件系统层**分不开** → 少量删除照常传播（这是正确语义，不是伪删除）。
        // 底线：删除必须可恢复（回收区），且大批量删除必须被熔断拦住。
        File.WriteAllText(Path.Combine(_rootA, "留下.txt"), "内容1");
        File.WriteAllText(Path.Combine(_rootA, "少了一个.txt"), "内容2");

        await RunAsync();

        // 远端少了一个文件（其余还在 → 空侧保护不触发）。
        File.Delete(Path.Combine(_rootB, "少了一个.txt"));

        var result = await RunAsync();

        Assert.Equal(1, result.Plan.DeleteCount);
        Assert.Equal(0, result.Plan.SuspendedDeleteCount);

        // 删除必须进回收区（可恢复），不是真的消失。
        Assert.False(File.Exists(Path.Combine(_rootA, "少了一个.txt")));
        Assert.True(await HasRecycledEntryAsync("少了一个.txt"), "删除没有进回收区 —— 不可恢复的删除。");
    }

    [Fact]
    public async Task 远端部分缺失_大量删除被熔断拦住()
    {
        // 15 个文件里远端少了 12 个 → 删除数 ≥ 比例熔断下限（10）→
        // FR-05 熔断必须拒绝执行整份计划并要求确认。
        for (var i = 0; i < 15; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"f{i:00}.txt"), $"内容{i}");
        }

        await RunAsync();

        for (var i = 3; i < 15; i++)
        {
            File.Delete(Path.Combine(_rootB, $"f{i:00}.txt"));
        }

        var result = await RunAsync();

        Assert.Equal(12, result.Plan.DeleteCount);
        Assert.True(result.Execution?.RequiresConfirmation ?? false, "大量删除没有触发 FR-05 熔断。");

        // 本地文件一个都不许少（计划根本没执行）。
        for (var i = 3; i < 15; i++)
        {
            Assert.True(File.Exists(Path.Combine(_rootA, $"f{i:00}.txt")), $"f{i:00}.txt 被删了 —— 熔断没有拦住。");
        }
    }

    private string LocalFile => Path.Combine(_rootA, "重要文件.txt");

    private string RemoteFile => Path.Combine(_rootB, "重要文件.txt");

    /// <summary>建立基线：A 侧有文件 → 同步过去 → 两侧一致。</summary>
    private async Task EstablishBaselineAsync()
    {
        File.WriteAllText(LocalFile, "内容");

        var result = await RunAsync();

        Assert.True(File.Exists(RemoteFile), "基线没建起来：文件没同步到 B 侧。");
        Assert.Equal(0, result.Plan.DeleteCount);
    }

    private async Task<bool> HasRecycledEntryAsync(string name)
    {
        await foreach (var entry in _task.EndpointB.EnumerateRecycleAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (string.Equals(entry.Path.OriginalName, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private Task<SyncRunResult> RunAsync() =>
        new SyncEngine(Options()).RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

    /// <summary>
    /// 引擎选项：不真的等待（生产预算 60 秒），删除熔断用生产默认值。
    /// </summary>
    private SyncEngineOptions Options() =>
        _workspace.BuildEngineOptions(runStartupSequence: false, retry: RetryBackoffOptions.Default with { MaxAttempts = 1 }) with
        {
            DelayStrategy = (_, _) => Task.CompletedTask,
            JitterSample = () => 0.5,
        };

    /// <summary>
    /// 可开关的端点（并自称 SMB/UNC）：
    /// <list type="bullet">
    /// <item><b>Offline</b>：根枚举抛「端点不可达」（模拟断线）；</item>
    /// <item><b>HideAll</b>：根枚举返回空（模拟「连上了但数据还没回来」——
    /// 共享可访问、扫描「完整」、但内容是空的）。</item>
    /// </list>
    /// 只影响根目录：测试里的树只有一层。
    /// </summary>
    private sealed class SwitchableEndpoint(IFileSystemEndpoint inner) : DelegatingEndpoint(inner)
    {
        /// <summary>断线（根枚举抛不可达）。</summary>
        public bool Offline { get; set; }

        /// <summary>连上了但数据没回来（根枚举返回空）。</summary>
        public bool HideAll { get; set; }

        /// <summary>只藏起这些名字（模拟「部分数据还没回来」）。</summary>
        public HashSet<string> HiddenNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override EndpointDescriptor Descriptor => Inner.Descriptor with
        {
            Kind = EndpointKind.SmbUnc,
        };

        public override async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (directory.IsRoot)
            {
                if (Offline)
                {
                    throw new EndpointException(
                        EndpointErrorKind.EndpointUnavailable,
                        "端点不可达（注入）",
                        directory);
                }

                if (HideAll)
                {
                    yield break;
                }
            }

            await foreach (var entry in Inner.EnumerateAsync(directory, ct).ConfigureAwait(false))
            {
                if (HiddenNames.Contains(entry.Path.Name))
                {
                    continue;
                }

                yield return entry;
            }
        }
    }
}
