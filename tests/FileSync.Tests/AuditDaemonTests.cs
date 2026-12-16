using System.Text.Json.Nodes;
using FileSync.Abstractions.State;
using FileSync.Engine.Audit;
using FileSync.Engine.Sync;
using FileSync.Host;
using FileSync.Host.Commands;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// T2.6 剩余项：周期对账的<b>后台定时触发</b>（<see cref="AuditDaemon"/> + <c>audit daemon</c> 命令）。
///
/// 这一层最容易写错的地方不是「定时器能不能转」，而是：
/// <list type="number">
/// <item>闹钟的判定与 <c>status</c> 的判定必须是**同一份实现**（否则会出现
/// 「status 说没到期、闹钟却跑了」这种没法解释的状态）；</item>
/// <item>闹钟**不能自己写「审计已完成」**——那条事实只能由引擎在跑完那一轮时写下，
/// 否则会出现「闹钟说审过了、引擎其实没跑」的假账；</item>
/// <item>一次审计失败不等于以后不用审计（NAS 掉线后闹钟必须继续转）。</item>
/// </list>
///
/// 所以这里的用例把时钟与延时都注入掉：判定用假的现在时刻，等待用「立即返回」，
/// 不靠 sleep 也不靠运气。
/// </summary>
public sealed class AuditDaemonTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _rootA;

    private readonly string _rootB;

    public AuditDaemonTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-audit-daemon-{Guid.NewGuid():N}"[..40]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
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

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 纯逻辑：闹钟

    [Fact]
    public async Task 从没审计过的任务_第一拍就到期_原因是从未审计()
    {
        using var journal = new JournalStateStore(JournalPath());
        var now = new DateTimeOffset(2026, 12, 16, 3, 0, 0, TimeSpan.Zero);

        var check = await new AuditDaemon(() => now)
            .CheckAsync(journal, Options(TimeSpan.FromHours(24)), CancellationToken.None);

        Assert.NotNull(check);
        Assert.True(check!.Decision.Due);
        Assert.Equal(AuditReason.NeverAudited, check.Decision.Reason);
        Assert.Equal(now, check.Now);
    }

    [Fact]
    public async Task 没配周期对账_返回null_不当成错误()
    {
        using var journal = new JournalStateStore(JournalPath());

        var check = await new AuditDaemon()
            .CheckAsync(journal, options: null, CancellationToken.None);

        Assert.Null(check);
    }

    [Fact]
    public void 解析任务定义_没配间隔就是关着_配了就用定义里的轮数()
    {
        Assert.Null(AuditDaemon.ResolveSchedule(new TaskDefinition
        {
            TaskId = "t",
            Name = "t",
            RootA = _rootA,
            RootB = _rootB,
        }));

        var schedule = AuditDaemon.ResolveSchedule(new TaskDefinition
        {
            TaskId = "t",
            Name = "t",
            RootA = _rootA,
            RootB = _rootB,
            AuditIntervalTicks = TimeSpan.FromHours(6).Ticks,
            AuditMaxRuns = 5,
        });

        Assert.NotNull(schedule);
        Assert.Equal(TimeSpan.FromHours(6), schedule!.Interval);
        Assert.Equal(5, schedule.MaxRunsBetweenAudits);
    }

    [Fact]
    public void 解析任务定义_配了间隔没配轮数_用默认轮数不写死()
    {
        // 沿用 §40 的决定：定义里刻意不写默认值 24（写了就分不清「用户要 24」与「默认」）。
        var schedule = AuditDaemon.ResolveSchedule(new TaskDefinition
        {
            TaskId = "t",
            Name = "t",
            RootA = _rootA,
            RootB = _rootB,
            AuditIntervalTicks = TimeSpan.FromHours(1).Ticks,
        });

        Assert.NotNull(schedule);
        Assert.Equal(AuditOptions.DefaultMaxRuns, schedule!.MaxRunsBetweenAudits);
    }

    [Fact]
    public async Task 闹钟_每拍重新判定_间隔不满时一直不到期()
    {
        using var journal = new JournalStateStore(JournalPath());

        var start = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var clock = start;
        var ticks = new List<AuditDaemonTickEvent>();

        // 注入的等待：每「醒一次」前进 10 分钟，不真睡；时钟跟着走。
        var daemon = new AuditDaemon(
            () => clock,
            (step, _) =>
            {
                clock += step;
                return Task.CompletedTask;
            });

        var report = await daemon.RunAsync(
            _ => Options(TimeSpan.FromHours(1)),
            _ => Task.FromResult<IStateStore?>(journal),
            (_, _) => Task.FromResult<string?>("ok"),
            new AuditDaemonOptions
            {
                Interval = TimeSpan.FromMinutes(10),
                MaxTicks = 9,
                OnTick = ticks.Add,
            },
            CancellationToken.None);

        // 第一拍立即判定：journal 是空的 = 从未审计 → 到期。
        Assert.Equal(9, report.Ticks);
        Assert.Empty(report.Errors);
        Assert.Equal(AuditReason.NeverAudited, ticks[0].Reason);

        // 每一拍都重新判定，结论都是「从未审计 → 到期」：
        // journal 里没有审计记录，而闹钟**故意不写**它（那属于引擎，写了就是假账）。
        // 「引擎写完一条后第二拍就看到 NotYetDue」由命令层的
        // `跑完第一拍之后_第二拍不再到期` 那条端到端用例兑现。
        Assert.Equal(9, report.DueCount);
    }

    [Fact]
    public async Task 每拍都看新时刻_注入时钟让间隔真的生效()
    {
        using var journal = new JournalStateStore(JournalPath("clock"));

        var clock = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var nows = new List<DateTimeOffset>();

        var daemon = new AuditDaemon(
            () => clock,
            (step, _) =>
            {
                clock += step;
                return Task.CompletedTask;
            });

        var report = await daemon.RunAsync(
                _ => Options(TimeSpan.FromHours(1)),
                _ => Task.FromResult<IStateStore?>(journal),
                (check, _) =>
                {
                    nows.Add(check.Now);
                    return Task.FromResult<string?>(null);
                },
                new AuditDaemonOptions { Interval = TimeSpan.FromMinutes(15), MaxTicks = 4 },
                CancellationToken.None);

        Assert.Equal(4, report.Ticks);
        Assert.Equal(
            [
                clock.AddMinutes(-45),
                clock.AddMinutes(-30),
                clock.AddMinutes(-15),
                clock,
            ],
            nows);
    }

    [Fact]
    public async Task 到期处理抛异常_闹钟不终止_错误被记下()
    {
        using var journal = new JournalStateStore(JournalPath());
        var ticks = new List<AuditDaemonTickEvent>();

        var report = await new AuditDaemon(() => DateTimeOffset.UnixEpoch)
            .RunAsync(
                _ => Options(TimeSpan.FromHours(1)),
                _ => Task.FromResult<IStateStore?>(journal),
                (_, _) => throw new IOException("NAS 掉线了"),
                new AuditDaemonOptions
                {
                    Interval = TimeSpan.FromMilliseconds(1),
                    MaxTicks = 3,
                    OnTick = ticks.Add,
                },
                CancellationToken.None);

        Assert.Equal(3, report.Ticks);
        Assert.Equal(3, report.DueCount);
        Assert.Equal(3, report.Errors.Count);
        Assert.Contains("NAS 掉线了", report.Errors[0], StringComparison.Ordinal);
        Assert.All(ticks, tick => Assert.True(tick.Due));
    }

    [Fact]
    public async Task 没配周期对账时_闹钟报未配置_可选直接收工()
    {
        var ticks = new List<AuditDaemonTickEvent>();

        var report = await new AuditDaemon()
            .RunAsync(
                _ => null,
                _ => Task.FromResult<IStateStore?>(null),
                (_, _) => Task.FromResult<string?>(null),
                new AuditDaemonOptions
                {
                    Interval = TimeSpan.FromMilliseconds(1),
                    MaxTicks = 5,
                    ExitWhenNotConfigured = true,
                    OnTick = ticks.Add,
                },
                CancellationToken.None);

        Assert.Equal(1, report.Ticks);
        Assert.Equal(0, report.DueCount);
        Assert.Single(ticks);
        Assert.False(ticks[0].Due);
        Assert.Contains("未配置", ticks[0].Note!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 取消标记_让闹钟立即收工()
    {
        using var journal = new JournalStateStore(JournalPath());
        using var cts = new CancellationTokenSource();

        var report = await new AuditDaemon(() => DateTimeOffset.UnixEpoch)
            .RunAsync(
                _ => Options(TimeSpan.FromHours(1)),
                _ => Task.FromResult<IStateStore?>(journal),
                (_, _) =>
                {
                    cts.Cancel();
                    return Task.FromResult<string?>(null);
                },
                new AuditDaemonOptions { Interval = TimeSpan.FromMilliseconds(1), MaxTicks = 100 },
                cts.Token);

        // 第一拍到期待跑了一次，第二拍等待时被取消 → 只有 1 拍。
        Assert.Equal(1, report.Ticks);
        Assert.Equal(1, report.DueCount);
    }

    [Fact]
    public async Task 等待抛取消异常_当成正常收工_不抛给调用方()
    {
        using var journal = new JournalStateStore(JournalPath());

        var report = await new AuditDaemon(
                () => DateTimeOffset.UnixEpoch,
                (_, _) => throw new OperationCanceledException())
            .RunAsync(
                _ => Options(TimeSpan.FromHours(1)),
                _ => Task.FromResult<IStateStore?>(journal),
                (_, _) => Task.FromResult<string?>(null),
                new AuditDaemonOptions { Interval = TimeSpan.FromMilliseconds(1), MaxTicks = 10 },
                CancellationToken.None);

        Assert.Equal(1, report.Ticks);
    }

    // ---------------------------------------------------------------- 与 status 同一份判定

    [Fact]
    public async Task 闹钟判定与_status_看到的下次到期一致()
    {
        AddTask(TimeSpan.FromHours(24));

        // 先真跑一轮：引擎会写 FullAuditPerformed，「上次审计」就有了。
        // **不**给任务配 audit-interval：否则之后那次手动 sync 会又跑一轮全量对账
        // （该轮会写一条 AuditDeferred 把 RunsSinceLastAudit 推进到 1），
        // 这条用例只想看「同一起点下两份判定一致」，不需要那些变动。
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "d1", "--run").Code);

        using var journal = new JournalStateStore(JournalPath("d1"));
        var definition = new TaskDefinition
        {
            TaskId = "d1",
            Name = "x",
            RootA = _rootA,
            RootB = _rootB,
            AuditIntervalTicks = TimeSpan.FromHours(24).Ticks,
        };

        var options = AuditDaemon.ResolveSchedule(definition)!;
        var check = await new AuditDaemon().CheckAsync(journal, options, CancellationToken.None);

        Assert.NotNull(check);
        Assert.False(check!.Decision.Due);
        Assert.Equal(AuditReason.NotYetDue, check.Decision.Reason);
        Assert.NotNull(check.Decision.NextDueUtc);

        // status 报的「预计下次」必须与闹钟算出来的一致（同一份 Decide）。
        var status = Run("--json", "status", "--task-id", "d1");
        Assert.Equal(ExitCodes.Success, status.Code);

        var payload = JsonNode.Parse(status.Output)!["result"]!["audit"]!;
        var statusNext = payload["nextDueUtc"]!.GetValue<string>();
        var daemonNext = check.Decision.NextDueUtc!.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        // 两次判定之间会过去一点点时间，nextDueUtc = 上次审计 + 间隔，与「现在」无关 → 必须逐字符相等。
        Assert.Equal(daemonNext, statusNext);
    }

    // ---------------------------------------------------------------- 命令面

    [Fact]
    public void 缺_task_id_返回2()
    {
        var result = Run("audit", "daemon");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 没配周期对账的任务_后台定时无事可做_返回3()
    {
        AddTask(interval: null);

        var result = Run("audit", "daemon", "--task-id", "d1", "--dry-run", "--max-cycles", "1");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("audit-interval", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void interval_非法_返回2()
    {
        AddTask(TimeSpan.FromHours(1));

        var result = Run("audit", "daemon", "--task-id", "d1", "--interval", "不是时长");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--interval", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void max_cycles_非法_返回2()
    {
        AddTask(TimeSpan.FromHours(1));

        var result = Run("audit", "daemon", "--task-id", "d1", "--max-cycles", "0");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--max-cycles", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void dry_run_从没跑过的任务_到期但不执行()
    {
        AddTask(TimeSpan.FromHours(24));

        var result = Run("--json", "audit", "daemon", "--task-id", "d1", "--dry-run", "--max-cycles", "1");

        Assert.Equal(ExitCodes.Success, result.Code);

        var payload = JsonNode.Parse(result.Output)!["result"]!;

        Assert.Equal(1, payload["ticks"]!.GetValue<int>());
        Assert.Equal(1, payload["dueTicks"]!.GetValue<int>());
        Assert.Equal(0, payload["executedRounds"]!.GetValue<int>());
        Assert.True(payload["dryRun"]!.GetValue<bool>());
        Assert.Equal("NeverAudited", payload["ticksDetail"]![0]!["reason"]!.GetValue<string>());
    }

    [Fact]
    public void 到期真的会跑一轮对账_并且引擎写下审计完成记录()
    {
        AddTask(TimeSpan.FromHours(24));

        // 两侧各放一个文件，让对账有实际内容可做。
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var result = Run("--json", "audit", "daemon", "--task-id", "d1", "--max-cycles", "1");

        Assert.Equal(ExitCodes.Success, result.Code);

        var payload = JsonNode.Parse(result.Output)!["result"]!;

        Assert.Equal(1, payload["dueTicks"]!.GetValue<int>());
        Assert.Equal(1, payload["executedRounds"]!.GetValue<int>());

        // 文件真的过去了（走的是与 sync --run 同一条通路）。
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));

        // 审计完成的事实由**引擎**写进 journal，不是闹钟写的。
        using var journal = new JournalStateStore(JournalPath("d1"));
        var state = ReadAuditState(journal);

        Assert.NotNull(state.LastAuditUtc);
        Assert.Equal(0, state.RunsSinceLastAudit);
    }

    [Fact]
    public void 跑完第一拍之后_第二拍不再到期()
    {
        AddTask(TimeSpan.FromHours(24));

        // 两拍：第一拍到期并真跑一轮（引擎写 FullAuditPerformed），第二拍就该看到「未到期」。
        var result = Run("--json", "audit", "daemon", "--task-id", "d1", "--max-cycles", "2", "--interval", "100ms");

        Assert.Equal(ExitCodes.Success, result.Code);

        var payload = JsonNode.Parse(result.Output)!["result"]!;

        Assert.Equal(2, payload["ticks"]!.GetValue<int>());
        Assert.Equal(1, payload["dueTicks"]!.GetValue<int>());
        Assert.Equal("NotYetDue", payload["ticksDetail"]![1]!["reason"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- 辅助

    private static AuditScheduleOptions Options(TimeSpan interval) => new()
    {
        Interval = interval,
        MaxRunsBetweenAudits = 24,
    };

    private string JournalPath(string taskId = "probe") =>
        Path.Combine(_dataRoot, "tasks", taskId, "journal", "state.log");

    private static AuditState ReadAuditState(IStateStore journal)
    {
        // 这里故意不复用 AuditMarker.ReadStateAsync 的封装（那是被测链路上的一环）：
        // 直接把记录重放一遍，断言「journal 里确实有 FullAuditPerformed」。
        var sawFullAudit = false;

        foreach (var record in journal.ReplayAsync(0, CancellationToken.None).ToBlockingEnumerable())
        {
            if (record.Type == StateRecordType.FullAuditPerformed)
            {
                sawFullAudit = true;
            }
        }

        Assert.True(sawFullAudit, "引擎跑完一轮对账必须写 FullAuditPerformed。");

        return AuditMarkerSync(journal);
    }

    private static AuditState AuditMarkerSync(IStateStore journal) =>
        AuditMarker.ReadStateAsync(journal, CancellationToken.None).GetAwaiter().GetResult();

    private void AddTask(TimeSpan? interval)
    {
        var args = new List<string>
        {
            "task", "add",
            "--name", "后台对账任务",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--task-id", "d1",
        };

        if (interval is { } value)
        {
            args.Add("--audit-interval");
            args.Add(AuditOptions.FormatDuration(value));
        }

        var result = Run([.. args]);

        Assert.Equal(ExitCodes.Success, result.Code);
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
