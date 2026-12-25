using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FileSync.Experiments.Memory;

/// <summary>
/// 进程外 CLI 内存剖析（内存方案 v3 的 P0-3 实验 E1）。
///
/// ### 为什么需要它
///
/// 分阶段剖析（<see cref="MemoryProfileCommand"/>）在**引擎进程内**测量，峰值稳定在 82–87 MB；
/// 而产品路径是「每次 <c>sync --run</c> 起一个新进程」，实测峰值冲到 110–113 MB。
/// 两者的差值只能从**进程外**看：谁在进程退出前把内存涨上去、涨在哪一段输出上。
///
/// ### 做法
///
/// 父进程启动 CLI 子进程，50 ms 采样一次 <c>WorkingSet64</c> / <c>PrivateMemorySize64</c>，
/// 同时把子进程 stdout 的每一行打上时间戳。采样结束后输出：
/// <list type="bullet">
/// <item>采样峰值 WS / Private 与系统自记的 <c>PeakWorkingSet64</c>（交叉验证，防止采样间隔漏掉尖峰）；</item>
/// <item>WS 跳变最大的几个时间点（ΔWS ≥ 8 MB），用来定位尖峰发生的那一刻；</item>
/// <item>带时间戳的子进程输出，用来把尖峰对齐到具体阶段。</item>
/// </list>
///
/// 生产代码零改动：只旁跑 CLI。
///
/// 用法：
/// <code>
/// filesync-experiments cli-profile --exe &lt;Host.exe&gt; --data-root &lt;目录&gt; --task-id &lt;任务&gt; [--rounds N] [--interval 50] [--csv &lt;文件&gt;]
/// </code>
/// </summary>
public static class CliProfileCommand
{
    private sealed record Sample(double Seconds, long WorkingSet, long Private, long PeakWorkingSet, int Threads, long Handles);

    private sealed record OutputLine(double Seconds, string Text);

    /// <summary>命令入口。</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string exe = string.Empty;
        string dataRoot = string.Empty;
        string taskId = string.Empty;
        string csvPath = string.Empty;
        var interval = 50;
        var rounds = 1;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--exe" when i + 1 < args.Length:
                    exe = args[++i];
                    break;
                case "--data-root" when i + 1 < args.Length:
                    dataRoot = args[++i];
                    break;
                case "--task-id" when i + 1 < args.Length:
                    taskId = args[++i];
                    break;
                case "--csv" when i + 1 < args.Length:
                    csvPath = args[++i];
                    break;
                case "--interval" when i + 1 < args.Length:
                    interval = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--rounds" when i + 1 < args.Length:
                    rounds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (exe.Length == 0 || dataRoot.Length == 0 || taskId.Length == 0)
        {
            Console.Error.WriteLine("必须提供 --exe <Host.exe> --data-root <目录> --task-id <任务>。");
            return 2;
        }

        if (!File.Exists(exe))
        {
            Console.Error.WriteLine($"找不到可执行文件：{exe}");
            return 2;
        }

        for (var round = 1; round <= rounds; round++)
        {
            var exitCode = await RunRoundAsync(exe, dataRoot, taskId, interval, round, rounds, csvPath, output).ConfigureAwait(false);
            if (exitCode != 0)
            {
                output.WriteLine($"第 {round} 轮退出码 {exitCode}，提前结束。");
                return exitCode;
            }
        }

        return 0;
    }

    private static async Task<int> RunRoundAsync(
        string exe,
        string dataRoot,
        string taskId,
        int interval,
        int round,
        int rounds,
        string csvPath,
        TextWriter output)
    {
        // 数据根目录按绝对路径传：CLI 会在自己的工作目录里解析相对路径，
        // 子进程的工作目录未必与调用方一致，相对路径会解析到别处（踩过：任务找不到）。
        var fullDataRoot = Path.GetFullPath(dataRoot);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe)) ?? Environment.CurrentDirectory,
        };
        psi.ArgumentList.Add("--data-root");
        psi.ArgumentList.Add(fullDataRoot);
        psi.ArgumentList.Add("sync");
        psi.ArgumentList.Add("--run");
        psi.ArgumentList.Add("--task-id");
        psi.ArgumentList.Add(taskId);

        using var process = new Process { StartInfo = psi };
        var stopwatch = Stopwatch.StartNew();
        var samples = new List<Sample>();
        var outputLines = new List<OutputLine>();

        if (!process.Start())
        {
            output.WriteLine("子进程启动失败。");
            return 1;
        }

        var stdoutTask = ReadLinesAsync(process.StandardOutput, stopwatch, outputLines);
        var stderrTask = ReadLinesAsync(process.StandardError, stopwatch, outputLines);

        while (!process.HasExited)
        {
            try
            {
                process.Refresh();
                samples.Add(new Sample(
                    stopwatch.Elapsed.TotalSeconds,
                    process.WorkingSet64,
                    process.PrivateMemorySize64,
                    process.PeakWorkingSet64,
                    process.Threads.Count,
                    process.HandleCount));
            }
            catch (InvalidOperationException)
            {
                // 进程刚退出，忽略最后一次刷新失败。
                break;
            }

            await Task.Delay(interval).ConfigureAwait(false);
        }

        var exitCode = process.ExitCode;
        stopwatch.Stop();
        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        var peakWs = samples.Count == 0 ? 0 : samples.Max(s => s.WorkingSet);
        var peakPrivate = samples.Count == 0 ? 0 : samples.Max(s => s.Private);
        var systemPeak = samples.Count == 0 ? 0 : samples.Max(s => s.PeakWorkingSet);
        var peakThreads = samples.Count == 0 ? 0 : samples.Max(s => s.Threads);
        var peakHandles = samples.Count == 0 ? 0 : samples.Max(s => s.Handles);

        output.WriteLine($"== 第 {round}/{rounds} 轮 ==");
        output.WriteLine($"退出码 {exitCode}，耗时 {stopwatch.Elapsed.TotalSeconds:F1} s，采样 {samples.Count} 点（间隔 {interval} ms）。");
        output.WriteLine($"采样峰值 WS {peakWs / 1048576.0:F1} MB，Private {peakPrivate / 1048576.0:F1} MB；系统自记 PeakWorkingSet {systemPeak / 1048576.0:F1} MB。");
        output.WriteLine($"峰值线程 {peakThreads}，峰值句柄 {peakHandles}（L3 出口判据：同步期线程 ≤ 12）。");

        WriteJumps(output, samples);
        WriteTimeline(output, outputLines);

        if (csvPath.Length > 0)
        {
            var fullCsv = Path.GetFullPath(csvPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullCsv)!);
            var header = round == 1;
            using var writer = new StreamWriter(fullCsv, append: !header);
            if (header)
            {
                writer.WriteLine("round,t_seconds,ws_mb,private_mb,threads,handles");
            }

            foreach (var sample in samples)
            {
                writer.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{round},{sample.Seconds:F3},{sample.WorkingSet / 1048576.0:F2},{sample.Private / 1048576.0:F2},{sample.Threads},{sample.Handles}"));
            }
        }

        return exitCode;
    }

    private static void WriteJumps(TextWriter output, List<Sample> samples)
    {
        if (samples.Count < 2)
        {
            return;
        }

        var jumps = new List<(double Seconds, double Delta)>();
        for (var i = 1; i < samples.Count; i++)
        {
            var delta = (samples[i].WorkingSet - samples[i - 1].WorkingSet) / 1048576.0;
            if (delta >= 8)
            {
                jumps.Add((samples[i].Seconds, delta));
            }
        }

        if (jumps.Count == 0)
        {
            output.WriteLine("没有单次采样 WS 跳变 ≥ 8 MB。");
            return;
        }

        output.WriteLine("WS 跳变（≥ 8 MB）：");
        foreach (var jump in jumps)
        {
            output.WriteLine($"  t={jump.Seconds:F2}s  +{jump.Delta:F1} MB");
        }
    }

    private static void WriteTimeline(TextWriter output, List<OutputLine> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        output.WriteLine("子进程输出（带时间戳）：");
        foreach (var line in lines)
        {
            output.WriteLine($"  t={line.Seconds:F2}s  {line.Text}");
        }
    }

    private static async Task ReadLinesAsync(StreamReader reader, Stopwatch stopwatch, List<OutputLine> sink)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (sink)
            {
                sink.Add(new OutputLine(stopwatch.Elapsed.TotalSeconds, line));
            }
        }
    }
}
