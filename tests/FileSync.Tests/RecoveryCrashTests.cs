using System.Diagnostics;
using System.Reflection;
using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Engine.Model;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 启动恢复器的崩溃注入验收（实验八的方式：标记文件 + 父进程强杀）。
///
/// 工作进程在指定协议点写下标记文件后停住，父进程**强制结束**它：
/// 不执行 finally、不刷盘、无副作用，与真实被杀等价。
/// 不用 <c>Environment.FailFast</c>：交互式 Windows 会弹「已停止工作」对话框把测试卡死。
///
/// 四个注入点分别对应规范 §5 判定表的三行：
/// - 临时文件刚创建 → 行 3（临时文件不完整）；
/// - 提交意图已落 journal → 行 2（临时文件完整、目标仍是旧版）；
/// - 旧目标已入回收区 → 行 5（校验回收版本后继续提交）；
/// - 新版本已就位但未记 TargetCommitted → 行 1（补记并幂等推进 Base）。
/// </summary>
public sealed class RecoveryCrashTests
{
    private const string NewContent = "新版本内容";
    private const string OldContent = "旧版本内容";

    [Fact]
    public async Task 崩溃注入_临时文件刚创建_恢复判行3并删除临时文件()
    {
        using var workspace = new CrashWorkspace();
        workspace.WriteSource(NewContent);
        workspace.WriteTarget(OldContent);

        await RunWorkerAndKillAsync(workspace, "AfterTempCreated");

        var (report, target) = await RecoverAsync(workspace);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.DiscardTemporaryRetryable, outcome.Decision);
        Assert.True(outcome.Retryable);

        // 半截文件绝不能留在正式路径上；正式路径仍是旧版本。
        Assert.Equal(OldContent, await ReadTargetAsync(target));
        Assert.Empty(Directory.GetFiles(workspace.TargetRoot, "*.filesync-tmp.*", SearchOption.AllDirectories));
        Assert.False(report.BaseAdvanced);
    }

    [Fact]
    public async Task 崩溃注入_提交意图已落journal_恢复判行2并重放提交阶段()
    {
        using var workspace = new CrashWorkspace();
        workspace.WriteSource(NewContent);
        workspace.WriteTarget(OldContent);

        await RunWorkerAndKillAsync(workspace, "AfterCommitIntent");

        var (report, target) = await RecoverAsync(workspace);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.ReplayCommit, outcome.Decision);
        Assert.True(outcome.Resolved);

        // 正式路径已是新内容，旧版本进了回收区（不得静默丢失）。
        Assert.Equal(NewContent, await ReadTargetAsync(target));
        Assert.Equal(OldContent, await ReadRecycleContentAsync(target));
        Assert.True(report.BaseAdvanced);
    }

    [Fact]
    public async Task 崩溃注入_旧目标已入回收区_恢复判行5并校验回收版本后继续提交()
    {
        using var workspace = new CrashWorkspace();
        workspace.WriteSource(NewContent);
        workspace.WriteTarget(OldContent);

        await RunWorkerAndKillAsync(workspace, "AfterOldMoved");

        var (report, target) = await RecoverAsync(workspace);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.ReplayCommitAfterRecycle, outcome.Decision);
        Assert.True(outcome.Resolved);

        // 崩溃瞬间正式路径是空的（新版本还没提交）；恢复后必须是新内容。
        Assert.Equal(NewContent, await ReadTargetAsync(target));
        Assert.Equal(OldContent, await ReadRecycleContentAsync(target));
        Assert.True(report.BaseAdvanced);
    }

    [Fact]
    public async Task 崩溃注入_新版本已就位但未记TargetCommitted_恢复判行1并补记推进Base()
    {
        using var workspace = new CrashWorkspace();
        workspace.WriteSource(NewContent);
        workspace.WriteTarget(OldContent);

        await RunWorkerAndKillAsync(workspace, "AfterTargetCommitted");

        var (report, target) = await RecoverAsync(workspace);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.AlreadyCommitted, outcome.Decision);
        Assert.True(outcome.Resolved);

        Assert.Equal(NewContent, await ReadTargetAsync(target));
        Assert.True(report.BaseAdvanced);

        var baseline = Assert.Single(await ReadBaseAsync(workspace.BasePath));
        Assert.False(baseline.IsTombstone);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(NewContent))), baseline.FullHash);
    }

    [Fact]
    public async Task 崩溃注入_恢复可重复执行_第二次启动无动作且不重复写Base()
    {
        using var workspace = new CrashWorkspace();
        workspace.WriteSource(NewContent);
        workspace.WriteTarget(OldContent);

        await RunWorkerAndKillAsync(workspace, "AfterOldMoved");

        var source = WindowsFileSystemEndpoint.CreateProbed(workspace.SourceRoot, resolveFileIds: false);
        var target = WindowsFileSystemEndpoint.CreateProbed(workspace.TargetRoot, resolveFileIds: false, stateRootPath: workspace.StateRoot);
        var task = new SyncTask
        {
            TaskId = "crash-recovery",
            Name = "crash-recovery",
            EndpointA = source,
            EndpointB = target,
        };

        using var journal = new JournalStateStore(workspace.JournalPath);
        var baseStore = new BaseStore(workspace.BasePath);

        var first = await new StartupRecovery().RecoverAsync(task, journal, baseStore, CancellationToken.None);
        Assert.True(first.BaseAdvanced);

        var recordsAfterFirst = await CountJournalRecords(workspace.JournalPath);
        var baseAfterFirst = File.ReadAllBytes(workspace.BasePath);

        var second = await new StartupRecovery().RecoverAsync(task, journal, baseStore, CancellationToken.None);

        // 第二次启动：没有待恢复操作，不写 journal、不重写 Base。
        Assert.Equal(0, second.PendingOperationCount);
        Assert.Empty(second.Outcomes);
        Assert.False(second.BaseAdvanced);
        Assert.Equal(recordsAfterFirst, await CountJournalRecords(workspace.JournalPath));
        Assert.Equal(baseAfterFirst, File.ReadAllBytes(workspace.BasePath));
    }

    // ---------------------------------------------------------------- 辅助

    private static async Task<(RecoveryReport Report, WindowsFileSystemEndpoint Target)> RecoverAsync(CrashWorkspace workspace)
    {
        var source = WindowsFileSystemEndpoint.CreateProbed(workspace.SourceRoot, resolveFileIds: false);
        var target = WindowsFileSystemEndpoint.CreateProbed(workspace.TargetRoot, resolveFileIds: false, stateRootPath: workspace.StateRoot);

        var task = new SyncTask
        {
            TaskId = "crash-recovery",
            Name = "crash-recovery",
            EndpointA = source,
            EndpointB = target,
        };

        using var journal = new JournalStateStore(workspace.JournalPath);
        var report = await new StartupRecovery().RecoverAsync(task, journal, new BaseStore(workspace.BasePath), CancellationToken.None);

        return (report, target);
    }

    /// <summary>
    /// 启动工作进程，等到标记文件出现后由父进程强杀。
    /// </summary>
    private static async Task RunWorkerAndKillAsync(CrashWorkspace workspace, string crashPoint)
    {
        var worker = WorkerAssemblyPath();

        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workspace.Root,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add(worker);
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

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动崩溃注入工作进程。");

        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!File.Exists(workspace.MarkerPath))
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"崩溃注入工作进程提前退出（码 {process.ExitCode}）。输出：{output.GetAwaiter().GetResult()} 错误：{error.GetAwaiter().GetResult()}");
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

            await Task.Delay(50);
        }

        // 父进程强杀：与实验八一致（不执行 finally、不刷盘）。
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }

    private static string WorkerAssemblyPath()
    {
        var attribute = typeof(RecoveryCrashTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(candidate => candidate.Key == "CrashWorkerAssembly");

        Assert.NotNull(attribute);

        var path = attribute!.Value ?? string.Empty;
        Assert.True(File.Exists(path), $"未找到崩溃注入工作进程程序集：{path}");

        return path;
    }

    private static async Task<int> CountJournalRecords(string journalPath)
    {
        var reader = new JournalReader(journalPath);
        var count = 0;

        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            count++;
        }

        return count;
    }

    private static async Task<string> ReadTargetAsync(WindowsFileSystemEndpoint target)
    {
        await using var stream = await target.OpenReadAsync(RelativePath.Parse("file.txt"), CancellationToken.None);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    /// <summary>回收区里的旧版本内容。</summary>
    private static async Task<string> ReadRecycleContentAsync(WindowsFileSystemEndpoint target)
    {
        await foreach (var entry in target.EnumerateRecycleAsync(CancellationToken.None))
        {
            if (entry.Kind != EntryKind.File)
            {
                continue;
            }

            await using var stream = await target.OpenRecycleReadAsync(entry.Path, CancellationToken.None);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        Assert.Fail("回收区里没有旧版本。");
        return string.Empty;
    }

    private static async Task<List<ScanEntry>> ReadBaseAsync(string basePath)
    {
        var entries = new List<ScanEntry>();
        await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>崩溃注入工作区：源目录、目标目录、任务数据目录、journal 与基线。</summary>
    private sealed class CrashWorkspace : IDisposable
    {
        public CrashWorkspace()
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

        /// <summary>无 BOM 的 UTF-8（否则文件字节与内容不一致，摘要就对不上）。</summary>
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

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
    }
}
