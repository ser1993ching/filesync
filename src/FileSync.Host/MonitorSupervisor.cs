using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FileSync.Host;

/// <summary>
/// 常驻监控的**进程外**监管者（T3.4 剩余项：monitor 服务化的「崩溃重启 + 日志轮转」两块）。
///
/// ### 为什么重启在进程外、而不是在进程内包一层 try/catch
///
/// 「崩溃」在进程内是抓不住的：栈溢出、AccessViolation、OOM、被别的进程杀掉 ——
/// 这些都不会抛一个能被 catch 的异常，进程直接就没了。想在进程内自愈，
/// 就得往**生产代码**里塞故障注入钩子（`AGENTS.md` 明令禁止），而且覆盖不了上面那些形态。
/// 所以监管者必须是**另一个进程**：它只做三件事 —— 拉起、等、看退出码决定要不要再拉起。
///
/// ### 重启策略：按退出码判，不是「死了就重启」
///
/// <list type="bullet">
/// <item>0 正常结束 / 2 用法错误 / 3 配置非法 / 5 需人工处理 → **不重启**。
/// 这四种都是「重试没有意义」：0 是跑完了，2/3 是命令或配置写错了，
/// 5 是系统故意没动手（恢复未收敛、删除熔断）。无脑重启会变成高速刷屏循环，
/// 把日志和 CPU 全吃掉，故障却一点没好。</item>
/// <item>4 同步执行失败 → 重启（下一轮会先做恢复：上一轮可能留下了半个操作）。</item>
/// <item>6 端点不可用 → 重启（NAS 掉线是常态，等它回来）。</item>
/// <item>其它（崩溃 / 未处理异常 / 被信号杀掉）→ 重启。</item>
/// </list>
///
/// ### 退避是必须的
///
/// 子进程若是「启动即崩」，重启会形成一个每秒几次的循环。所以连续失败时按
/// <see cref="InitialBackoff"/> → 翻倍 → 封顶 <see cref="MaxBackoff"/> 退避；
/// **一次跑得够久（≥ <see cref="HealthyRunThreshold"/>）就重置退避** ——
/// 那说明不是「启动即崩」，只是偶发失败。
///
/// 退避封顶的是**等待时长**而不是尝试次数，理由与 §50.2 相同：
/// 「用完次数就永久放弃」比「一直起不来」更糟 —— 那是监控变成僵尸。
/// </summary>
public sealed class MonitorSupervisor
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public MonitorSupervisor(
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
    }

    /// <summary>首次退避。</summary>
    public static TimeSpan InitialBackoff => TimeSpan.FromSeconds(2);

    /// <summary>退避上限（封顶的是等待时长，不是尝试次数）。</summary>
    public static TimeSpan MaxBackoff => TimeSpan.FromMinutes(2);

    /// <summary>跑满这么久算「一次健康的运行」，退避计数器归零。</summary>
    public static TimeSpan HealthyRunThreshold => TimeSpan.FromMinutes(1);

    /// <summary>
    /// 这个退出码要不要重启。**这是整个监管者的核心判定**，单独提出来是为了能逐条断言。
    /// </summary>
    public static bool ShouldRestart(int exitCode) => exitCode switch
    {
        // 跑完了（--max-rounds 满或收到 Ctrl+C）。
        ExitCodes.Success => false,

        // 命令写错了 / 配置非法 / 需人工处理：重试没有意义。
        ExitCodes.UsageError => false,
        ExitCodes.ConfigurationInvalid => false,
        ExitCodes.ManualInterventionRequired => false,

        // 这一轮没成功 —— 下一轮会先恢复，值得再试。
        ExitCodes.SyncFailed => true,

        // 环境问题（NAS 掉线、权限、磁盘满）：等环境恢复。
        ExitCodes.EndpointUnavailable => true,

        // 崩溃 / 未处理异常 / 被信号杀掉：重启。
        _ => true,
    };

    /// <summary>
    /// 跑监管循环，直到不该再重启、跑满次数、或取消。
    /// </summary>
    /// <param name="launch">
    /// 拉起一次子进程并等它退出，返回退出码。由调用方注入（真实实现是启动
    /// <c>filesync monitor ...</c> 子进程；测试注入一个返回预设退出码的委托，
    /// 于是「崩 3 次再正常」这种形态几毫秒就能验）。
    /// </param>
    public async Task<MonitorSupervisorReport> RunAsync(
        Func<int, CancellationToken, Task<int>> launch,
        MonitorSupervisorOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(options);

        var runs = new List<MonitorSupervisorRun>();
        var restarts = 0;
        var backoff = InitialBackoff;

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            options.OnEvent?.Invoke(new MonitorSupervisorEvent(attempt, MonitorSupervisorEventKind.Launch, null));

            var startedAt = _clock();
            int exitCode;

            try
            {
                exitCode = await launch(attempt, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log(options, "监管已被取消。");
                throw;
            }
#pragma warning disable CA1031 // 拉起子进程本身失败（路径不对、权限不足）也必须记下来而不是崩掉监管者。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // 连子进程都起不来：这是监管者自己的问题（部署错了），
                // 记一条带原因的日志再按退避重试，别让整个监管者跟着崩。
                Log(options, $"拉起子进程失败：{ex.Message}");
                exitCode = -1;
            }

            var elapsed = _clock() - startedAt;
            var run = new MonitorSupervisorRun(attempt, exitCode, elapsed);
            runs.Add(run);

            options.OnEvent?.Invoke(new MonitorSupervisorEvent(
                attempt,
                MonitorSupervisorEventKind.Exit,
                exitCode));

            Log(
                options,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"第 {attempt} 次运行结束：退出码 {exitCode}（{ExitCodes.CodeName(exitCode)}），"
                    + $"耗时 {elapsed.TotalSeconds:0.#} 秒。"));

            if (!ShouldRestart(exitCode))
            {
                Log(options, $"退出码 {exitCode} 不需要重启，监管结束。");
                return MonitorSupervisorReport.From(runs, restarts, "不重启");
            }

            // 跑得够久就清零退避：说明这不是「启动即崩」，只是偶发失败。
            if (elapsed >= HealthyRunThreshold)
            {
                backoff = InitialBackoff;
            }

            // 先判是否还能重启，**判完才自增** —— 自增后再判会把「已开始但不会发生」的那次
            // 也计进报告，于是 MaxRestarts=3 的报表写成 4。
            if (options.MaxRestarts is { } limit && restarts >= limit)
            {
                Log(options, $"已达最大重启次数 {limit}，监管退出。");
                break;
            }

            restarts++;

            Log(
                options,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"将在 {backoff.TotalSeconds:0.#} 秒后重启（第 {restarts} 次重启）。"));

            await _delay(backoff, ct).ConfigureAwait(false);

            // 退避翻倍，封顶。
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }

        return MonitorSupervisorReport.From(runs, restarts, "达上限");
    }

    private void Log(MonitorSupervisorOptions options, string message) =>
        options.Log?.Invoke(_clock(), message);

    /// <summary>
    /// 真实拉起子进程：跑 <c>filesync monitor ...</c>，等它退出，返回退出码。
    ///
    /// 子进程的输出**直接接到父进程的 stdout/stderr**（不在这里转发）：
    /// 转发会让父进程多一份缓冲区，也让 Ctrl+C 的语义变复杂（两个进程都要退）。
    /// 日志轮转是父进程自己写的那一份，不与子进程输出混在一起。
    /// </summary>
    public static Func<int, CancellationToken, Task<int>> CreateProcessLauncher(
        string executablePath,
        IReadOnlyList<string> monitorArguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        ArgumentNullException.ThrowIfNull(monitorArguments);

        return async (attempt, ct) =>
        {
            _ = attempt;

            var startInfo = new ProcessStartInfo(executablePath)
            {
                UseShellExecute = false,
            };

            foreach (var argument in monitorArguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"无法启动子进程：{executablePath}");

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 监管者被取消时把子进程也带走，别留孤儿进程。
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // 已经退了。
                }

                throw;
            }

            return process.ExitCode;
        };
    }
}

/// <summary>监管者的一次运行记录。</summary>
public sealed record MonitorSupervisorRun(int Attempt, int ExitCode, TimeSpan Elapsed);

/// <summary>监管者报告里的事件类型。</summary>
public enum MonitorSupervisorEventKind
{
    /// <summary>拉起子进程。</summary>
    Launch,

    /// <summary>子进程退出。</summary>
    Exit,
}

/// <summary>监管者事件（进度回调用）。</summary>
public sealed record MonitorSupervisorEvent(int Attempt, MonitorSupervisorEventKind Kind, int? ExitCode);

/// <summary>监管者选项。</summary>
public sealed record MonitorSupervisorOptions
{
    /// <summary>最多重启几次（不给 = 一直重启）。</summary>
    public int? MaxRestarts { get; init; }

    /// <summary>写日志的回调（默认不写）。</summary>
    public Action<DateTimeOffset, string>? Log { get; init; }

    /// <summary>进度回调。</summary>
    public Action<MonitorSupervisorEvent>? OnEvent { get; init; }
}

/// <summary>监管者的运行结果。</summary>
public sealed record MonitorSupervisorReport(
    int Runs,
    int Restarts,
    string StopReason,
    IReadOnlyList<MonitorSupervisorRun> History)
{
    internal static MonitorSupervisorReport From(
        List<MonitorSupervisorRun> runs,
        int restarts,
        string stopReason) =>
        new(runs.Count, restarts, stopReason, new ReadOnlyCollection<MonitorSupervisorRun>(runs));

    /// <summary>一句话摘要。</summary>
    public string Summary =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"共运行 {Runs} 次，重启 {Restarts} 次，停止原因：{StopReason}。");

    /// <summary>转成 JSON。</summary>
    public static JsonElement ToJson(MonitorSupervisorReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var history = new JsonArray();

        foreach (var run in report.History)
        {
            history.Add(new JsonObject
            {
                ["attempt"] = run.Attempt,
                ["exitCode"] = run.ExitCode,
                ["elapsedSeconds"] = Math.Round(run.Elapsed.TotalSeconds, 1),
            });
        }

        var node = new JsonObject
        {
            ["runs"] = report.Runs,
            ["restarts"] = report.Restarts,
            ["stopReason"] = report.StopReason,
            ["history"] = history,
        };

        return JsonSerializer.SerializeToElement(node);
    }
}
