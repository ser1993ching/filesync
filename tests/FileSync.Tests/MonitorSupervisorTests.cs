using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 常驻监控的进程外监管者（T3.4 剩余项：monitor 服务化的「崩溃重启」）。
///
/// 这里测的是**判定**：哪些退出码该重启、哪些不该，退避怎么走。
/// 拉起真实子进程那条路径由 <see cref="MonitorServeCommandTests"/> 端到端覆盖。
/// </summary>
public sealed class MonitorSupervisorTests
{
    [Theory]
    [InlineData(ExitCodes.Success, false)]
    [InlineData(ExitCodes.UsageError, false)]
    [InlineData(ExitCodes.ConfigurationInvalid, false)]
    [InlineData(ExitCodes.ManualInterventionRequired, false)]
    [InlineData(ExitCodes.SyncFailed, true)]
    [InlineData(ExitCodes.EndpointUnavailable, true)]
    public void 重启策略_按退出码判定(int exitCode, bool expected)
    {
        Assert.Equal(expected, MonitorSupervisor.ShouldRestart(exitCode));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(137)]
    [InlineData(unchecked((int)0xC0000005))]
    public void 重启策略_崩溃与非零未知码一律重启(int exitCode)
    {
        Assert.True(MonitorSupervisor.ShouldRestart(exitCode));
    }

    [Fact]
    public void 正常退出后不再拉起()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var launches = 0;

        var report = RunSync(supervisor, (_, _) =>
        {
            launches++;
            return Task.FromResult(ExitCodes.Success);
        });

        Assert.Equal(1, launches);
        Assert.Equal(0, report.Restarts);
        Assert.Equal("不重启", report.StopReason);
    }

    [Theory]
    [InlineData(ExitCodes.UsageError)]
    [InlineData(ExitCodes.ConfigurationInvalid)]
    [InlineData(ExitCodes.ManualInterventionRequired)]
    public void 不该重启的退出码只跑一次_不会刷屏(int exitCode)
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var launches = 0;

        var report = RunSync(supervisor, (_, _) =>
        {
            launches++;
            return Task.FromResult(exitCode);
        });

        // 关键：**一次**。无脑重启会把它变成几千次的刷屏循环。
        Assert.Equal(1, launches);
        Assert.Equal(0, report.Restarts);
    }

    [Fact]
    public void 同步失败会重启_跑满上限才停()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var launches = 0;

        var report = RunSync(
            supervisor,
            (_, _) =>
            {
                launches++;
                return Task.FromResult(ExitCodes.SyncFailed);
            },
            maxRestarts: 3);

        // 首次 + 3 次重启。
        Assert.Equal(4, launches);
        Assert.Equal(3, report.Restarts);
    }

    [Fact]
    public void 端点不可用会一直重启_直到成功()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var launches = 0;

        var report = RunSync(supervisor, (_, _) =>
        {
            launches++;
            return Task.FromResult(
                launches <= 2 ? ExitCodes.EndpointUnavailable : ExitCodes.Success);
        });

        Assert.Equal(3, launches);
        Assert.Equal(2, report.Restarts);
    }

    [Fact]
    public void 崩溃后重启_最终正常退出就结束()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var codes = new Queue<int>([-1, unchecked((int)0xC0000005), ExitCodes.Success]);
        var launches = 0;

        var report = RunSync(supervisor, (_, _) =>
        {
            launches++;
            return Task.FromResult(codes.Dequeue());
        });

        Assert.Equal(3, launches);
        Assert.Equal(2, report.Restarts);
        Assert.Equal(ExitCodes.Success, report.History[^1].ExitCode);
    }

    [Fact]
    public void 退避从两秒起步逐次翻倍_并封顶()
    {
        var waits = new List<TimeSpan>();
        var supervisor = new MonitorSupervisor(
            delay: (duration, _) =>
            {
                waits.Add(duration);
                return Task.CompletedTask;
            });

        RunSync(
            supervisor,
            (_, _) => Task.FromResult(ExitCodes.SyncFailed),
            maxRestarts: 9);

        Assert.Equal(MonitorSupervisor.InitialBackoff, waits[0]);
        Assert.Equal(TimeSpan.FromSeconds(4), waits[1]);
        Assert.Equal(TimeSpan.FromSeconds(8), waits[2]);

        // 封顶之后不再增长。
        Assert.All(
            waits.Skip(3),
            wait => Assert.True(
                wait <= MonitorSupervisor.MaxBackoff,
                $"退避 {wait} 超过上限 {MonitorSupervisor.MaxBackoff}。"));
    }

    [Fact]
    public void 跑得够久就重置退避_不把偶发失败当成启动即崩()
    {
        var waits = new List<TimeSpan>();
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);

        var supervisor = new MonitorSupervisor(
            clock: () => now,
            delay: (duration, _) =>
            {
                waits.Add(duration);

                // 每次等待推进时钟（但不推进到 HealthyRunThreshold）。
                now += duration;
                return Task.CompletedTask;
            });

        var launches = 0;

        RunSync(
            supervisor,
            (_, _) =>
            {
                launches++;

                // 每次运行都「跑满」健康阈值 —— 模拟偶发失败而不是启动即崩。
                now += MonitorSupervisor.HealthyRunThreshold;

                return Task.FromResult(ExitCodes.SyncFailed);
            },
            maxRestarts: 3);

        Assert.Equal(4, launches);

        // 每次都被判为「健康运行」，所以退避始终是初值，没有翻倍。
        Assert.All(waits, wait => Assert.Equal(MonitorSupervisor.InitialBackoff, wait));
    }

    [Fact]
    public void 拉不起子进程也记一条_监管者自己不会崩()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var logs = new List<string>();

        var report = RunSync(
            supervisor,
            (_, _) => throw new InvalidOperationException("路径不对"),
            maxRestarts: 2,
            logs: logs);

        Assert.Equal(3, report.Runs);
        Assert.Contains(logs, line => line.Contains("拉起子进程失败", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("路径不对", StringComparison.Ordinal));
    }

    [Fact]
    public void 取消会中止监管_不再重启()
    {
        using var cts = new CancellationTokenSource();
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var launches = 0;

        var act = async () =>
        {
            await supervisor.RunAsync(
                (_, _) =>
                {
                    launches++;
                    cts.Cancel();
                    return Task.FromResult(ExitCodes.SyncFailed);
                },
                new MonitorSupervisorOptions(),
                cts.Token).ConfigureAwait(false);
        };

        Assert.ThrowsAny<OperationCanceledException>(() => act().GetAwaiter().GetResult());
        Assert.Equal(1, launches);
    }

    [Fact]
    public void 事件回调按顺序给出拉起与退出()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);
        var events = new List<MonitorSupervisorEvent>();

        RunSync(
            supervisor,
            (_, _) => Task.FromResult(ExitCodes.Success),
            onEvent: events.Add);

        Assert.Equal(2, events.Count);
        Assert.Equal(MonitorSupervisorEventKind.Launch, events[0].Kind);
        Assert.Equal(MonitorSupervisorEventKind.Exit, events[1].Kind);
        Assert.Equal(ExitCodes.Success, events[1].ExitCode);
    }

    [Fact]
    public void 报告能序列化成JSON_带每次运行的退出码()
    {
        var supervisor = new MonitorSupervisor(delay: NoDelay);

        var report = RunSync(
            supervisor,
            (_, _) => Task.FromResult(ExitCodes.SyncFailed),
            maxRestarts: 1);

        var json = MonitorSupervisorReport.ToJson(report).ToJsonString();

        Assert.Contains("\"runs\"", json, StringComparison.Ordinal);
        Assert.Contains("\"restarts\"", json, StringComparison.Ordinal);
        Assert.Contains("\"exitCode\":4", json, StringComparison.Ordinal);
    }

    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static MonitorSupervisorReport RunSync(
        MonitorSupervisor supervisor,
        Func<int, CancellationToken, Task<int>> launch,
        int? maxRestarts = null,
        List<string>? logs = null,
        Action<MonitorSupervisorEvent>? onEvent = null) =>
        supervisor.RunAsync(
                launch,
                new MonitorSupervisorOptions
                {
                    MaxRestarts = maxRestarts,
                    Log = logs is null ? null : (_, message) => logs.Add(message),
                    OnEvent = onEvent,
                },
                CancellationToken.None)
            .GetAwaiter()
            .GetResult();
}
