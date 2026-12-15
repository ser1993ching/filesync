using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Availability;
using FileSync.Engine.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// 监控调度循环（<see cref="MonitorLoop"/>）：什么时候跑一轮、端点掉了怎么办。
///
/// 这些用例**不需要 NAS**：轮次执行器是假的，时钟与等待时长都可注入，
/// 于是「NAS 断了一整天」这种形态可以在几毫秒里被断言。
/// </summary>
public sealed class MonitorLoopTests
{
    [Fact]
    public async Task 启动先跑一轮对齐()
    {
        var runner = new RecordingRunner();

        var loop = NewLoop(runner);
        var report = await loop.RunAsync(CancellationToken.None);

        Assert.Single(runner.Calls);
        Assert.Equal(MonitorTrigger.Startup, runner.Calls[0].Trigger);
        Assert.Equal(1, report.Rounds);
    }

    [Fact]
    public async Task 有变化_触发变化轮()
    {
        var runner = new RecordingRunner();

        var loop = NewLoop(runner, maxRounds: 2);
        loop.HasChangeAsync = _ => Task.FromResult(true);

        var report = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(MonitorTrigger.Startup, runner.Calls[0].Trigger);
        Assert.Equal(MonitorTrigger.Change, runner.Calls[1].Trigger);
        Assert.Equal(1, report.ChangeRounds);
    }

    [Fact]
    public async Task 周期到了_触发周期轮()
    {
        var runner = new RecordingRunner();

        var loop = NewLoop(runner, interval: TimeSpan.FromMilliseconds(1), maxRounds: 2);
        loop.HasChangeAsync = _ => Task.FromResult(false);

        var report = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(MonitorTrigger.Periodic, runner.Calls[1].Trigger);
        Assert.Equal(1, report.PeriodicRounds);
    }

    [Fact]
    public async Task 端点不可达_进入等待_不空转()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.EndpointUnavailable],
        };

        var waits = new List<TimeSpan>();
        var loop = NewLoop(runner, maxRounds: 1);
        loop.EnteredWait = waits.Add;

        var report = await loop.RunAsync(CancellationToken.None);

        // 不可达之后不再立刻跑下一轮：只跑了一轮（启动轮）。
        Assert.Single(runner.Calls);
        Assert.Equal(1, report.UnavailableWaits);
        Assert.False(report.EndpointAvailable);
        Assert.True(report.EverUnavailable);
        Assert.Single(waits);
        Assert.True(waits[0] > TimeSpan.Zero);

        // 「失败轮」与「NAS 掉线」是两回事，不许混在一起报。
        Assert.Equal(0, report.FailedRounds);
    }

    [Fact]
    public async Task 不可达之后的轮次_要求先做恢复()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.EndpointUnavailable, MonitorRoundOutcome.Success],
        };

        var loop = NewLoop(runner, maxRounds: 2);
        loop.HasChangeAsync = _ => Task.FromResult(true);

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(2, runner.Calls.Count);

        // 上一轮断线 → 下一轮必须先恢复（可能留下了半个操作）。
        Assert.False(runner.Calls[0].RequiresRecovery);
        Assert.True(runner.Calls[1].RequiresRecovery);
    }

    [Fact]
    public async Task 不可达之后恢复_报告恢复过且端点可用()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.EndpointUnavailable, MonitorRoundOutcome.Success],
        };

        var recovered = 0;
        var loop = NewLoop(runner, maxRounds: 2);
        loop.HasChangeAsync = _ => Task.FromResult(true);
        loop.Recovered = () => recovered++;

        var report = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(1, recovered);
        Assert.True(report.RecoveredAfterOutage);
        Assert.True(report.EndpointAvailable);
        Assert.Equal(1, report.UnavailableWaits);
        Assert.Equal(0, report.FailedRounds);
    }

    [Fact]
    public async Task 等待期间_不反复打端点()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.EndpointUnavailable],
        };

        // 不设 maxRounds：靠取消结束。等待时长 200ms、轮询 5ms ——
        // 如果没有节流，这 200ms 里会打几十次；有节流就只打一次。
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        var loop = new MonitorLoop(
            new MonitorLoopOptions
            {
                Interval = TimeSpan.Zero,
                PollInterval = TimeSpan.FromMilliseconds(5),
                WaitOptions = new EndpointWaitOptions
                {
                    InitialDelay = TimeSpan.FromMilliseconds(200),
                    Multiplier = 1,
                    MaxDelay = TimeSpan.FromMilliseconds(200),
                    JitterFraction = 0,
                },
            });

        loop.RoundRunner = runner.RunAsync;

        var report = await loop.RunAsync(cts.Token);

        // 400ms 里只该有 1 次（启动轮）+ 至多 1 次重试（等待到期后）。
        Assert.InRange(runner.Calls.Count, 1, 2);
        Assert.True(report.UnavailableWaits >= 1);
        Assert.False(report.EndpointAvailable);
    }

    [Fact]
    public async Task 需要人工处理的轮_单独计数_不算失败轮()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.RequiresManualIntervention],
        };

        var loop = NewLoop(runner, maxRounds: 1);

        var report = await loop.RunAsync(CancellationToken.None);

        // 「要人拍板」与「重试一下就会好」是两回事，计数必须分开。
        Assert.Equal(1, report.ManualRounds);
        Assert.Equal(0, report.FailedRounds);
        Assert.Equal(0, report.UnavailableWaits);
        Assert.True(report.EndpointAvailable);
    }

    [Fact]
    public async Task 需要人工处理_不影响后续轮次_监控继续跑()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.RequiresManualIntervention, MonitorRoundOutcome.Success],
        };

        var loop = NewLoop(runner, maxRounds: 2);
        loop.HasChangeAsync = _ => Task.FromResult(true);

        var report = await loop.RunAsync(CancellationToken.None);

        // 本地侧还在变化，仍然需要有人看着 → 监控不因为一次「要人拍板」就退出。
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(1, report.ManualRounds);
    }

    [Fact]
    public async Task 其它失败_算失败轮_但不算NAS掉线()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.Failed],
        };

        var loop = NewLoop(runner, maxRounds: 1);

        var report = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(1, report.FailedRounds);
        Assert.Equal(0, report.UnavailableWaits);
        Assert.True(report.EndpointAvailable);
        Assert.False(report.EverUnavailable);
    }

    [Fact]
    public async Task 其它失败之后_也退避_不每秒刷一次()
    {
        var runner = new RecordingRunner
        {
            Outcomes = [MonitorRoundOutcome.Failed],
        };

        var loop = new MonitorLoop(
            new MonitorLoopOptions
            {
                Interval = TimeSpan.Zero,
                PollInterval = TimeSpan.FromMilliseconds(5),
                MaxRounds = 3,
                FailureInitialDelay = TimeSpan.FromMilliseconds(80),
                FailureMaxDelay = TimeSpan.FromMilliseconds(160),
            });

        loop.HasChangeAsync = _ => Task.FromResult(true);
        loop.RoundRunner = runner.RunAsync;

        var started = DateTimeOffset.UtcNow;
        var report = await loop.RunAsync(CancellationToken.None);
        var elapsed = DateTimeOffset.UtcNow - started;

        // 三轮之间至少隔了 80ms：如果不退避，三轮会在几毫秒内跑完。
        Assert.Equal(3, report.Rounds);
        Assert.Equal(3, runner.Calls.Count);
        Assert.True(
            elapsed >= TimeSpan.FromMilliseconds(150),
            $"失败轮之间没有退避（总共只用了 {elapsed.TotalMilliseconds:0} ms）。");
    }

    private static MonitorLoop NewLoop(
        RecordingRunner runner,
        TimeSpan? interval = null,
        int? maxRounds = 1)
    {
        var loop = new MonitorLoop(
            new MonitorLoopOptions
            {
                Interval = interval ?? TimeSpan.Zero,
                PollInterval = TimeSpan.FromMilliseconds(5),
                MaxRounds = maxRounds,
                WaitOptions = new EndpointWaitOptions
                {
                    InitialDelay = TimeSpan.FromMilliseconds(20),
                    Multiplier = 1,
                    MaxDelay = TimeSpan.FromMilliseconds(20),
                    JitterFraction = 0,
                },
            });

        loop.RoundRunner = runner.RunAsync;

        return loop;
    }

    /// <summary>假轮次执行器：按脚本给出结局，并记录每次请求。</summary>
    private sealed class RecordingRunner
    {
        public List<MonitorRoundRequest> Calls { get; } = [];

        /// <summary>结局脚本；用完最后一个之后一直用最后一个。</summary>
        public List<MonitorRoundOutcome> Outcomes { get; init; } = [MonitorRoundOutcome.Success];

        public Task<MonitorRoundResult> RunAsync(MonitorRoundRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            Calls.Add(request);

            var index = Math.Min(Calls.Count - 1, Outcomes.Count - 1);
            var outcome = Outcomes[index];

            var result = outcome switch
            {
                MonitorRoundOutcome.EndpointUnavailable => new MonitorRoundResult(
                    outcome,
                    "端点不可达（注入）",
                    EndpointErrorKind.EndpointUnavailable),
                MonitorRoundOutcome.Failed => new MonitorRoundResult(outcome, "失败（注入）"),
                _ => new MonitorRoundResult(outcome, ItemCount: 3),
            };

            return Task.FromResult(result);
        }
    }
}
