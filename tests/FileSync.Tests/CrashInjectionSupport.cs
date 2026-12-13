using System.Diagnostics;
using System.Reflection;
using System.Text;
using FileSync.Engine.Model;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 崩溃注入工作区：源目录、目标目录、任务数据目录、journal 与基线。
///
/// 单独抽出来是因为 F01（复制中途被杀）与恢复器用例（T1.6）用的是同一套现场，
/// 两边各写一份的话，改一处就容易漏另一处。
/// </summary>
internal sealed class CrashTestWorkspace : IDisposable
{
    public CrashTestWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), $"filesync-crash-{Guid.NewGuid():N}");
        SourceRoot = Path.Combine(Root, "source");
        TargetRoot = Path.Combine(Root, "target");
        StateRoot = Path.Combine(Root, "state");

        Directory.CreateDirectory(SourceRoot);
        Directory.CreateDirectory(TargetRoot);
        Directory.CreateDirectory(StateRoot);

        JournalPath = Path.Combine(Root, "journal.log");
        BasePath = Path.Combine(Root, "base.idx");
        PlanPath = Path.Combine(Root, "plan.bin");
        MarkerPath = Path.Combine(Root, "crash.marker");
    }

    public string Root { get; }

    public string SourceRoot { get; }

    public string TargetRoot { get; }

    public string StateRoot { get; }

    public string JournalPath { get; }

    public string BasePath { get; }

    public string PlanPath { get; }

    public string MarkerPath { get; }

    public void WriteSource(string content) =>
        File.WriteAllText(Path.Combine(SourceRoot, "file.txt"), content, Utf8NoBom);

    public void WriteTarget(string content) =>
        File.WriteAllText(Path.Combine(TargetRoot, "file.txt"), content, Utf8NoBom);

    /// <summary>
    /// 写一个指定长度的源文件（内容按位置生成，便于断言"复制了多少字节"）。
    /// </summary>
    public void WriteSourceBytes(long length)
    {
        var path = Path.Combine(SourceRoot, "file.txt");
        var buffer = new byte[8192];

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);

        for (var offset = 0; offset < length; offset += buffer.Length)
        {
            var count = (int)Math.Min(buffer.Length, length - offset);

            for (var index = 0; index < count; index++)
            {
                buffer[index] = (byte)((offset + index) % 251);
            }

            stream.Write(buffer, 0, count);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>无 BOM 的 UTF-8（否则文件字节与内容不一致，摘要就对不上）。</summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}

/// <summary>
/// 崩溃注入工作进程的启动与强杀（实验八的方式：标记文件 + 父进程强杀）。
///
/// 关键约定：
/// 1. 工作进程跑到注入点后写下标记文件并停住，父进程**强制结束**它：
///    不执行 finally、不刷盘、无副作用，与真实被杀等价；
/// 2. 不用 <c>Environment.FailFast</c>：交互式 Windows 会弹「已停止工作」对话框把测试卡死；
/// 3. 父进程必须给工作进程留出刷盘时间：标记文件出现说明注入点已经到了，
///    但标记文件本身也是一次写操作，强杀可能发生在它完全落盘之前，
///    因此这里额外等标记文件**内容可读**再动手。
/// </summary>
internal static class CrashWorkerRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>启动工作进程，等到标记文件出现后由父进程强杀。</summary>
    public static async Task RunAndKillAsync(
        CrashTestWorkspace workspace,
        string crashPoint,
        int? progressPercent = null)
    {
        using var process = Start(workspace, crashPoint, progressPercent);

        await WaitForMarkerAsync(process, workspace, crashPoint).ConfigureAwait(false);

        // 父进程强杀：与实验八一致（不执行 finally、不刷盘）。
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().ConfigureAwait(false);
    }

    /// <summary>启动工作进程并等它自己跑完（用于"重启后能否恢复"的对照轮）。</summary>
    public static async Task<string> RunToCompletionAsync(
        CrashTestWorkspace workspace,
        string crashPoint = "None",
        int? progressPercent = null)
    {
        using var process = Start(workspace, crashPoint, progressPercent);

        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().ConfigureAwait(false);

        var text = output.GetAwaiter().GetResult();
        var failure = error.GetAwaiter().GetResult();

        Assert.True(
            process.ExitCode == 0,
            $"崩溃注入工作进程退出码 {process.ExitCode}。输出：{text} 错误：{failure}");

        return text;
    }

    private static Process Start(CrashTestWorkspace workspace, string crashPoint, int? progressPercent)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workspace.Root,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add(WorkerAssemblyPath());
        startInfo.ArgumentList.Add("--source");
        startInfo.ArgumentList.Add(workspace.SourceRoot);
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(workspace.TargetRoot);
        startInfo.ArgumentList.Add("--state");
        startInfo.ArgumentList.Add(workspace.StateRoot);
        startInfo.ArgumentList.Add("--journal");
        startInfo.ArgumentList.Add(workspace.JournalPath);
        startInfo.ArgumentList.Add("--base");
        startInfo.ArgumentList.Add(workspace.BasePath);
        startInfo.ArgumentList.Add("--plan");
        startInfo.ArgumentList.Add(workspace.PlanPath);
        startInfo.ArgumentList.Add("--crash-at");
        startInfo.ArgumentList.Add(crashPoint);
        startInfo.ArgumentList.Add("--marker");
        startInfo.ArgumentList.Add(workspace.MarkerPath);

        if (progressPercent is { } percent)
        {
            startInfo.ArgumentList.Add("--progress");
            startInfo.ArgumentList.Add(percent.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动崩溃注入工作进程。");
    }

    private static async Task WaitForMarkerAsync(Process process, CrashTestWorkspace workspace, string crashPoint)
    {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        var deadline = DateTime.UtcNow + DefaultTimeout;

        while (true)
        {
            if (File.Exists(workspace.MarkerPath))
            {
                // 标记文件内容可读才算注入点真的到了。
                try
                {
                    if (File.ReadAllText(workspace.MarkerPath).Length > 0)
                    {
                        return;
                    }
                }
                catch (IOException)
                {
                }
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"崩溃注入工作进程提前退出（码 {process.ExitCode}）。"
                    + $"输出：{output.GetAwaiter().GetResult()} 错误：{error.GetAwaiter().GetResult()}");
            }

            if (DateTime.UtcNow > deadline)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                throw new TimeoutException($"崩溃注入工作进程未在注入点 {crashPoint} 停下。");
            }

            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private static string WorkerAssemblyPath()
    {
        var attribute = typeof(CrashWorkerRunner).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(candidate => candidate.Key == "CrashWorkerAssembly");

        Assert.NotNull(attribute);

        var path = attribute!.Value ?? string.Empty;
        Assert.True(File.Exists(path), $"未找到崩溃注入工作进程程序集：{path}");

        return path;
    }
}

/// <summary>崩溃注入后的启动恢复（统一入口，恢复器用例与故障注入用例共用）。</summary>
internal static class CrashRecovery
{
    /// <summary>对崩溃注入工作区跑一次启动恢复。</summary>
    public static async Task<(RecoveryReport Report, WindowsFileSystemEndpoint Target)> RecoverAsync(
        CrashTestWorkspace workspace)
    {
        var source = WindowsFileSystemEndpoint.CreateProbed(workspace.SourceRoot, resolveFileIds: false);
        var target = WindowsFileSystemEndpoint.CreateProbed(
            workspace.TargetRoot,
            resolveFileIds: false,
            stateRootPath: workspace.StateRoot);

        var task = new SyncTask
        {
            TaskId = "crash-recovery",
            Name = "crash-recovery",
            EndpointA = source,
            EndpointB = target,
        };

        using var journal = new JournalStateStore(workspace.JournalPath);
        var report = await new StartupRecovery()
            .RecoverAsync(task, journal, new BaseStore(workspace.BasePath), CancellationToken.None)
            .ConfigureAwait(false);

        return (report, target);
    }
}
