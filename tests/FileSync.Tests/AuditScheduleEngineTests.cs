using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Audit;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// T2.6 第一刀：周期对账的「何时该审计」在**引擎里的接线**（真实 NTFS + 真实端点）。
///
/// 盯四件事：
/// <list type="number">
/// <item>到期 → 强制全量扫描（与 T2.3 补偿对账**同一条通路**：不复用 checkpoint）；</item>
/// <item>没到期 → 不强制（本轮扫描照常复用 checkpoint）；</item>
/// <item>结论要能被报出来（<c>AuditDue</c> / <c>AuditForced</c>），并且**落进 journal**
/// （否则下一轮就不知道上一次审计是什么时候）；</item>
/// <item>正面口径：内容变了但**目录 mtime 与条目数都没变**时，到期强制全量必须能发现差异
/// （F09：不能靠目录时间戳跳过）。</item>
/// </list>
///
/// 不做后台定时器：什么时候跑一轮是 Host/服务层的事（另一张卡）。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class AuditScheduleEngineTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    private DateTimeOffset _now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    public AuditScheduleEngineTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-audit-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _task = new SyncTask
        {
            TaskId = "task-audit",
            Name = "audit",
            EndpointA = endpointA,
            EndpointB = endpointB,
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

    // ---------------------------------------------------------------- 判定接线

    [Fact]
    public async Task 首轮_判定为到期_并强制全量扫描()
    {
        WriteFile(_rootA, "a.txt", "alpha");

        var result = await RunAsync();

        Assert.True(result.AuditDue, "从未审计过 → 首轮必须审计。");
        Assert.True(result.AuditForced, "审计到期 → 必须强制全量扫描。");
        Assert.True(result.ForcedFullScan);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));
    }

    [Fact]
    public async Task 未到期_不强制全量扫描()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        await RunAsync();

        _now += TimeSpan.FromHours(1);
        var result = await RunAsync();

        Assert.False(result.AuditDue, "刚审计过 1 小时（间隔 24 小时）→ 不该审计。");
        Assert.False(result.AuditForced);
        Assert.False(result.ForcedFullScan);
    }

    [Fact]
    public async Task 满间隔_再次到期并强制全量()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        await RunAsync();

        _now += TimeSpan.FromHours(25);
        var result = await RunAsync();

        Assert.True(result.AuditDue, "距上次审计已过 25 小时 → 该审计。");
        Assert.True(result.AuditForced);
    }

    [Fact]
    public async Task 轮数超限_即使没到时间也到期()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        await RunAsync();

        var options = AuditOptions(maxRuns: 2);

        // 「最多隔 2 轮」= 两次审计之间最多夹 2 轮不审计的运行。
        _now += TimeSpan.FromMinutes(1);
        var second = await RunAsync(options);
        Assert.False(second.AuditDue, "轮数 0 → 还没超限。");

        _now += TimeSpan.FromMinutes(1);
        var third = await RunAsync(options);
        Assert.False(third.AuditDue, "轮数 1 → 还没超限。");

        _now += TimeSpan.FromMinutes(1);
        var fourth = await RunAsync(options);
        Assert.True(fourth.AuditDue, "轮数 2 → 已达上限，必须审计（与时间无关的兜底）。");
        Assert.True(fourth.AuditForced);
    }

    [Fact]
    public async Task 窗口外到期_推迟到下一个窗口_而不是未到期()
    {
        WriteFile(_rootA, "a.txt", "alpha");

        // 首轮：从未审计 → 硬触发（不受窗口影响）。
        var first = await RunAsync(WindowOptions());
        Assert.True(first.AuditDue);

        // 25 小时后 = 2026-12-15T01:00Z，满间隔但不在 02:00–05:00 内。
        _now += TimeSpan.FromHours(25);
        var deferred = await RunAsync(WindowOptions());

        Assert.False(deferred.AuditDue, "不在空闲时段 → 不审（但这是「推迟」，不是「未到期」）。");
        Assert.False(deferred.AuditForced);
        Assert.False(deferred.ForcedFullScan, "推迟到窗口 → 本轮照常复用 checkpoint。");

        // 再过 1 小时 = 02:00Z，进窗口 → 补上那次审计（未到期不会丢，只是晚一点）。
        _now += TimeSpan.FromHours(1);
        var inside = await RunAsync(WindowOptions());

        Assert.True(inside.AuditDue, "进入空闲时段后必须补上这次审计。");
        Assert.True(inside.AuditForced);
        Assert.True(inside.ForcedFullScan);
    }

    [Fact]
    public async Task 窗口内到期_照常强制全量()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        await RunAsync(WindowOptions());

        // 26 小时后 = 2026-12-15T02:00Z，恰好在窗口里。
        _now += TimeSpan.FromHours(26);
        var result = await RunAsync(WindowOptions());

        Assert.True(result.AuditDue);
        Assert.True(result.AuditForced);
    }

    [Fact]
    public async Task 审计未启用_不改变任何行为()
    {
        WriteFile(_rootA, "a.txt", "alpha");

        var result = await RunAsync(auditEnabled: false);

        Assert.False(result.AuditDue);
        Assert.False(result.AuditForced);
        Assert.False(result.ForcedFullScan);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));
    }

    // ---------------------------------------------------------------- 状态落库

    [Fact]
    public async Task 审计状态落进journal_下一轮才认得出()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        await RunAsync();

        var types = await RecordTypesAsync();
        Assert.Contains(StateRecordType.FullAuditPerformed, types);

        // 没到期的一轮：只推进轮次，不该再记一次「已审计」。
        _now += TimeSpan.FromHours(1);
        await RunAsync();

        types = await RecordTypesAsync();
        Assert.Contains(StateRecordType.AuditDeferred, types);
        Assert.Equal(1, types.Count(type => type == StateRecordType.FullAuditPerformed));
    }

    // ---------------------------------------------------------------- 正面口径（F09）

    [Fact]
    public async Task 内容变了但目录时间与条目数都没变_到期强制全量时必须发现差异()
    {
        var sub = Path.Combine(_rootA, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "file.txt"), "AAAA");

        // 第一轮：建立基线（首轮就是审计轮）。
        var first = await RunAsync();
        Assert.True(first.AuditForced);
        Assert.Equal("AAAA", File.ReadAllText(Path.Combine(_rootB, "sub", "file.txt")));

        // 现场：同尺寸覆盖写 + 把目录时间戳改回去 —— 目录 mtime 与条目数都不变。
        var dirTimeBefore = Directory.GetLastWriteTimeUtc(sub);
        var entriesBefore = Directory.GetFileSystemEntries(sub).Length;
        File.WriteAllText(Path.Combine(sub, "file.txt"), "BBBB");
        Directory.SetLastWriteTimeUtc(sub, dirTimeBefore);

        // 前提必须成立：目录 mtime 与条目数确实没变（否则这条用例测的不是 F09）。
        Assert.Equal(dirTimeBefore, Directory.GetLastWriteTimeUtc(sub));
        Assert.Equal(entriesBefore, Directory.GetFileSystemEntries(sub).Length);
        Assert.Equal(4, new FileInfo(Path.Combine(sub, "file.txt")).Length);

        // 没到期的一轮：只预览，不执行 —— 差异是否看得见取决于增量路径，不作断言，
        // 但「没有强制全量」是确定的。
        _now += TimeSpan.FromHours(1);
        var notDue = await RunAsync(previewOnly: true);
        Assert.False(notDue.AuditDue);
        Assert.False(notDue.AuditForced);

        // 到期的一轮：强制全量 → 必须发现差异并推给对侧。
        _now += TimeSpan.FromHours(25);
        var due = await RunAsync();
        Assert.True(due.AuditDue);
        Assert.True(due.AuditForced);
        Assert.Equal("BBBB", File.ReadAllText(Path.Combine(_rootB, "sub", "file.txt")));
    }

    // ---------------------------------------------------------------- 辅助

    private AuditScheduleOptions AuditOptions(int maxRuns = 24) =>
        new()
        {
            Clock = () => _now,
            MaxRunsBetweenAudits = maxRuns,
        };

    /// <summary>带空闲时段（02:00–05:00 UTC）的判定参数。</summary>
    private AuditScheduleOptions WindowOptions() =>
        new()
        {
            Clock = () => _now,
            IdleWindow = new AuditIdleWindow { Start = new TimeOnly(2, 0), End = new TimeOnly(5, 0) },
        };

    private Task<SyncRunResult> RunAsync(
        AuditScheduleOptions? audit = null,
        bool previewOnly = false,
        bool auditEnabled = true) =>
        new SyncEngine(_workspace.BuildEngineOptions(previewOnly: previewOnly, runStartupSequence: false) with
        {
            Clock = () => _now,
            Audit = auditEnabled ? audit ?? AuditOptions() : null,
        })
        .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

    private async Task<List<StateRecordType>> RecordTypesAsync()
    {
        var types = new List<StateRecordType>();

        await foreach (var record in _workspace.Journal.ReplayAsync(0, CancellationToken.None))
        {
            types.Add(record.Type);
        }

        return types;
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
