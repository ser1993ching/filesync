using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 故障注入矩阵 F01–F16 的本地自动化用例（阶段 1 / T1.11）。
///
/// 矩阵与归属见 `docs/故障注入矩阵.md`。本文件只放**跨进程强杀**与**端到端**两类用例；
/// 纯端点级的注入在各自文件里（`ExecutorTests` / `SyncRandomModelTests`）。
///
/// 三条纪律（与矩阵报告 §1.1 一致）：
/// 1. 注入钩子只存在于测试程序集，生产代码（`src/**`）不加测试专用分支；
/// 2. 跨进程强杀统一用「标记文件 + 父进程强杀」，不用 <c>Environment.FailFast</c>
///    （交互式 Windows 会弹「已停止工作」对话框把测试卡死）；
/// 3. 用例断言的是**通过标准里点名的行为**，不是"跑过一遍"。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class FaultInjectionTests
{
    /// <summary>复制注入用的源文件长度（4 MiB：足够让 1% 与 99% 都落在一个 128 KiB 缓冲区之外）。</summary>
    private const long SourceLength = 4 * 1024 * 1024;

    // ================================================================ F01

    /// <summary>
    /// F01：复制 1% / 50% / 99% 时杀进程。
    ///
    /// 通过标准：**正式目标不出现半成品；重启后可恢复**。
    ///
    /// 断言分四步：
    /// 1. 崩溃瞬间正式路径上必须是**完整的旧版本**（不能是复制了一半的新内容）；
    /// 2. 半截内容只允许待在临时文件里，且临时文件的字节数正好是 P%（证明注入点真的在"复制到 P%"）；
    /// 3. 重启恢复把临时文件判为"不完整、丢弃重试"，正式目标仍是旧版本；
    /// 4. 再跑一轮（模拟重启后的重试）目标收敛到新内容，旧版本进了回收区（不得静默丢失）。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(99)]
    public async Task Fault_F01_复制进行到指定百分比时杀进程_正式目标无半成品且重启后可恢复(int percent)
    {
        using var workspace = new CrashTestWorkspace();
        workspace.WriteSourceBytes(SourceLength);
        workspace.WriteTarget("旧版本内容");

        await CrashWorkerRunner.RunAndKillAsync(workspace, "CopyProgress", percent);

        var target = Path.Combine(workspace.TargetRoot, "file.txt");

        // 1. 正式目标不得出现半成品：仍是完整的旧版本。
        Assert.Equal("旧版本内容", File.ReadAllText(target));

        // 2. 半截内容只在临时文件里，字节数正好是 P%。
        var temporary = Assert.Single(
            Directory.GetFiles(workspace.TargetRoot, "*.filesync-tmp.*", SearchOption.AllDirectories));

        var expectedBytes = SourceLength * percent / 100;
        Assert.Equal(expectedBytes, new FileInfo(temporary).Length);

        // 3. 重启恢复：临时文件不完整 → 丢弃并标记可重试，正式目标不动。
        var (report, _) = await CrashRecovery.RecoverAsync(workspace);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.DiscardTemporaryRetryable, outcome.Decision);
        Assert.True(outcome.Retryable);
        Assert.False(report.BaseAdvanced);

        Assert.Equal("旧版本内容", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(workspace.TargetRoot, "*.filesync-tmp.*", SearchOption.AllDirectories));

        // 4. 重启后重跑：目标收敛到新内容，旧版本进回收区。
        await CrashWorkerRunner.RunToCompletionAsync(workspace);

        Assert.Equal(SourceLength, new FileInfo(target).Length);
        Assert.Equal("旧版本内容", await ReadRecycleContentAsync(workspace));
    }

    /// <summary>回收区里的旧版本内容（任取一条文件条目）。</summary>
    private static async Task<string> ReadRecycleContentAsync(CrashTestWorkspace workspace)
    {
        var target = WindowsFileSystemEndpoint.CreateProbed(
            workspace.TargetRoot,
            resolveFileIds: false,
            stateRootPath: workspace.StateRoot);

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

    // ================================================================ F07 / F08 / F09 / F12

    /// <summary>
    /// F07：一侧删除、另一侧修改。
    ///
    /// 通过标准：**修改版保留，不静默删除**。
    ///
    /// 判定为「删除/修改冲突」后引擎必须停手：不得按删除侧把修改侧删掉，
    /// 也不得按修改侧把删除侧的文件凭空造回来，但必须**明确报出来**。
    /// </summary>
    [Fact]
    public async Task Fault_F07_一侧删除另一侧修改_修改版保留且不静默删除()
    {
        using var workspace = new SyncWorkspace();

        workspace.WriteBoth("f.txt", "原始内容");
        var first = await workspace.RunAsync();
        Assert.Equal(0, first.Execution!.FailedCount);

        // 一侧删除，另一侧修改。
        File.Delete(Path.Combine(workspace.RootA, "f.txt"));
        File.WriteAllText(Path.Combine(workspace.RootB, "f.txt"), "修改后的内容", Utf8NoBom);

        var run = await workspace.RunAsync();

        // 修改版保留：内容一字不差，且仍可打开。
        Assert.Equal("修改后的内容", File.ReadAllText(Path.Combine(workspace.RootB, "f.txt")));

        // 删除侧不被凭空造回来（引擎不得猜）。
        Assert.False(File.Exists(Path.Combine(workspace.RootA, "f.txt")));

        // 且不是"静默"：该路径必须被明确报出来等人处理。
        Assert.Contains("f.txt", run.Plan.AttentionPaths);
    }

    /// <summary>
    /// F08：保持 size / mtime 不变而修改文件中间字节。
    ///
    /// 通过标准：**完整指纹审计发现变化**。
    ///
    /// 如果判定靠的是长度或时间戳，这个用例必然漏检；所以用例先把长度与 mtime 还原成原值，
    /// 再断言对端确实被更新。
    /// </summary>
    [Fact]
    public async Task Fault_F08_大小与mtime不变但内容变化_完整指纹发现变化()
    {
        using var workspace = new SyncWorkspace();

        var original = Encoding.UTF8.GetBytes("0123456789-ABCDEF-0123456789");
        var changed = (byte[])original.Clone();
        changed[10] ^= 0xFF;

        var pathA = workspace.WriteBoth("data.bin", original);
        var pathB = Path.Combine(workspace.RootB, "data.bin");

        var stamp = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(pathA, stamp);
        File.SetLastWriteTimeUtc(pathB, stamp);

        var first = await workspace.RunAsync();
        Assert.Equal(0, first.Execution!.FailedCount);

        // 改中间字节，并把长度与 mtime 全部还原。
        File.WriteAllBytes(pathA, changed);
        File.SetLastWriteTimeUtc(pathA, stamp);

        Assert.Equal(original.Length, new FileInfo(pathA).Length);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(pathA));

        var second = await workspace.RunAsync();

        // 完整指纹发现变化 → 对端被更新。
        Assert.Equal(changed, File.ReadAllBytes(pathB));
    }

    /// <summary>
    /// F09：目录 mtime / 条目数不变但子文件内容变化。
    ///
    /// 通过标准：**不因目录快速跳过而漏检**。
    ///
    /// 用例先固定住目录的 mtime 与条目数（证明"目录看起来没变"），
    /// 再断言子文件的变化仍然被发现 —— 靠的是完整指纹，不是目录时间。
    /// </summary>
    [Fact]
    public async Task Fault_F09_目录mtime与条目数不变但子文件内容变化_不因目录快速跳过而漏检()
    {
        using var workspace = new SyncWorkspace();

        var original = Encoding.UTF8.GetBytes("dir-child-payload-0001");
        var changed = (byte[])original.Clone();
        changed[5] ^= 0xFF;

        Directory.CreateDirectory(Path.Combine(workspace.RootA, "dir"));
        Directory.CreateDirectory(Path.Combine(workspace.RootB, "dir"));

        var fileA = Path.Combine(workspace.RootA, "dir", "f.bin");
        var fileB = Path.Combine(workspace.RootB, "dir", "f.bin");

        File.WriteAllBytes(fileA, original);
        File.WriteAllBytes(fileB, original);

        var stamp = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fileA, stamp);
        File.SetLastWriteTimeUtc(fileB, stamp);

        var directoryA = Path.Combine(workspace.RootA, "dir");
        var directoryStamp = Directory.GetLastWriteTimeUtc(directoryA);

        var first = await workspace.RunAsync();
        Assert.Equal(0, first.Execution!.FailedCount);

        // 改子文件内容，并把子文件与目录的 mtime 全部还原。
        File.WriteAllBytes(fileA, changed);
        File.SetLastWriteTimeUtc(fileA, stamp);
        Directory.SetLastWriteTimeUtc(directoryA, directoryStamp);

        // 前提：目录看起来确实没变（mtime 不变、条目数不变）。
        Assert.Equal(directoryStamp, Directory.GetLastWriteTimeUtc(directoryA));
        Assert.Single(Directory.GetFileSystemEntries(directoryA));

        var second = await workspace.RunAsync();

        // 仍然被发现并同步过去。
        Assert.Equal(changed, File.ReadAllBytes(fileB));
    }

    /// <summary>
    /// F12：目标磁盘满 / 权限变化。
    ///
    /// 通过标准：**保留旧版本和恢复记录，Base 不推进**。
    ///
    /// 注入方式：给目标端套一层装饰器，临时文件写到一半就抛「磁盘满」（PermanentIo）。
    /// 这层装饰器只在测试里，生产代码没有任何注入分支。
    /// </summary>
    [Fact]
    public async Task Fault_F12_目标写入失败_保留旧版本与恢复记录且基线不推进()
    {
        using var workspace = new SyncWorkspace();

        var original = Encoding.UTF8.GetBytes("旧版本内容-0000");
        var updated = Encoding.UTF8.GetBytes("新版本内容-0001");

        var pathA = workspace.WriteBoth("data.bin", original);
        var pathB = Path.Combine(workspace.RootB, "data.bin");

        var first = await workspace.RunAsync();
        Assert.Equal(0, first.Execution!.FailedCount);

        // 源端改成新内容，并给目标端套上"磁盘满"装饰器。
        File.WriteAllBytes(pathA, updated);

        var failing = workspace.Task with { EndpointB = new DiskFullEndpoint(workspace.EndpointB) };
        var engine = new SyncEngine(workspace.Workspace.BuildEngineOptions());
        var run = await engine.RunAsync(
            failing,
            workspace.Workspace.Journal,
            workspace.Workspace.BaseStore,
            CancellationToken.None);

        Assert.Equal(1, run.Execution!.FailedCount);
        Assert.Contains("data.bin", run.Execution.FailedPaths);

        // 旧版本保留在正式路径上（没被半成品覆盖，也没被删）。
        Assert.Equal(original, File.ReadAllBytes(pathB));

        // Base 不推进：基线里仍然是旧内容的摘要。
        Assert.False(run.Execution.BaseAdvanced);
        Assert.Equal(OriginalHash, await ReadBaseHashAsync(workspace, "data.bin"));

        // 恢复记录在：journal 里有这次操作的记录（能追溯到 OperationId 与路径）。
        var records = await ReadJournalRecordsAsync(workspace);
        Assert.Contains(records, record => record.Contains("data.bin"));

        // 且启动恢复能把它收敛掉（判为可重试，不要求人工恢复）。
        var recovery = await workspace.RecoverAsync();
        Assert.Equal(0, recovery.ManualRecoveryCount);
        Assert.Equal(original, File.ReadAllBytes(pathB));
    }

    /// <summary>基线里某个路径的完整摘要。</summary>
    private static async Task<string?> ReadBaseHashAsync(SyncWorkspace workspace, string relative)
    {
        await foreach (var entry in workspace.Workspace.BaseStore.ReadAsync(CancellationToken.None))
        {
            if (string.Equals(entry.Path.Value, relative, StringComparison.Ordinal))
            {
                return entry.FullHash;
            }
        }

        return null;
    }

    /// <summary>journal 里所有记录的载荷文本（拼接）。</summary>
    private static async Task<List<string>> ReadJournalRecordsAsync(SyncWorkspace workspace)
    {
        var records = new List<string>();
        var reader = new JournalReader(workspace.Workspace.Journal.JournalPath);

        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            records.Add(System.Text.Encoding.UTF8.GetString(record.Payload.ToArray()));
        }

        return records;
    }

    /// <summary>原始内容的摘要（基线里应当仍是它）。</summary>
    private static string OriginalHash => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("旧版本内容-0000")));

    /// <summary>无 BOM 的 UTF-8。</summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 遗留债（WORKLOG §21.3）：永久失败的目录删除项会在每轮重复出现在计划里。
    ///
    /// 本用例钉住新策略：**连续失败 N 次（N=3）→ 降级为需人工处理，不再每轮重试**。
    ///
    /// 断言四段：
    /// 1. 前三轮：目录删除项每轮都在计划里、每轮都失败（连续计数累加到 3）；
    /// 2. 第四轮：该项**不再进计划**（不再重试），但路径出现在 `AttentionPaths` 里（不许静默）；
    /// 3. 台账文件里确实记着 3 次连续失败；
    /// 4. 人工清账后该项重新回到计划里（降级不是死路）。
    /// </summary>
    [Fact]
    public async Task 遗留债_连续永久失败的目录删除项_三次后降级为需人工处理且不再每轮重试()
    {
        using var workspace = new SyncWorkspace();

        // 两端各有一个空目录，先同步建立目录基线。
        Directory.CreateDirectory(Path.Combine(workspace.RootA, "olddir"));
        Directory.CreateDirectory(Path.Combine(workspace.RootB, "olddir"));

        var first = await workspace.RunAsync();
        Assert.Equal(0, first.Execution!.FailedCount);

        // 用户删掉 A 侧的目录 → 计划应当删除 B 侧的目录。
        Directory.Delete(Path.Combine(workspace.RootA, "olddir"));

        // 目标端的「删除空目录」永远失败（模拟目录被占用 / 权限变化）。
        var failing = workspace.Task with { EndpointB = new DeleteDirectoryFailingEndpoint(workspace.EndpointB) };

        for (var round = 1; round <= 3; round++)
        {
            var run = await workspace.RunWithAsync(failing);

            Assert.Equal(1, run.Execution!.FailedCount);
            Assert.Contains("olddir", run.Execution.FailedPaths);
            Assert.Contains("olddir", await ReadPlanPathsAsync(run.PlanPath));
        }

        // 第四轮：不再进计划，改列需人工处理。
        var fourth = await workspace.RunWithAsync(failing);

        Assert.Equal(0, fourth.Execution!.FailedCount);
        Assert.DoesNotContain("olddir", await ReadPlanPathsAsync(fourth.PlanPath));
        Assert.Contains("olddir", fourth.Plan.AttentionPaths);

        // 台账里确实记着 3 次连续失败。
        var ledger = new PermanentFailureLedger(workspace.Workspace.Layout.FailureLedgerPath);
        var key = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "olddir");
        Assert.Equal(3, ledger.Entries[key].Count);

        // 人工清账后该项重新回到计划里（降级不是死路）。
        Assert.True(ledger.ClearAndSave(key));

        var fifth = await workspace.RunWithAsync(failing);
        Assert.Equal(1, fifth.Execution!.FailedCount);
        Assert.Contains("olddir", await ReadPlanPathsAsync(fifth.PlanPath));
    }

    /// <summary>计划里的所有条目路径。</summary>
    private static async Task<List<string>> ReadPlanPathsAsync(string planPath)
    {
        var paths = new List<string>();

        using var reader = PlanReader.Open(planPath);
        await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
        {
            paths.Add(item.RelativePath.Value);
        }

        return paths;
    }

    // ================================================================ 夹具与注入装饰器

    /// <summary>
    /// 端到端故障注入用的同步工作区：真实 NTFS 双目录 + 真实端点 + 真实引擎。
    ///
    /// 数据目录在两个同步 root 之外（F15），整个工作区在临时目录下，结束后整体删除。
    /// </summary>
    private sealed class SyncWorkspace : IDisposable
    {
        public SyncWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "filesync-fault-" + Guid.NewGuid().ToString("N"));
            RootA = Path.Combine(Root, "A");
            RootB = Path.Combine(Root, "B");
            StateRoot = Path.Combine(Root, "state");

            Directory.CreateDirectory(RootA);
            Directory.CreateDirectory(RootB);
            Directory.CreateDirectory(StateRoot);

            EndpointA = WindowsFileSystemEndpoint.CreateProbed(RootA, resolveFileIds: false, stateRootPath: StateRoot);
            EndpointB = WindowsFileSystemEndpoint.CreateProbed(RootB, resolveFileIds: false, stateRootPath: StateRoot);

            Task = new SyncTask
            {
                TaskId = "task-fault",
                Name = "fault-injection",
                EndpointA = EndpointA,
                EndpointB = EndpointB,
                Direction = SyncDirection.TwoWay,
                ConflictPolicy = ConflictPolicy.KeepBoth,
            };

            Workspace = TaskWorkspace.Create(StateRoot, Task);
        }

        public string Root { get; }

        public string RootA { get; }

        public string RootB { get; }

        public string StateRoot { get; }

        public IFileSystemEndpoint EndpointA { get; }

        public IFileSystemEndpoint EndpointB { get; }

        public SyncTask Task { get; }

        public TaskWorkspace Workspace { get; }

        /// <summary>在两端写同一个文件，返回 A 端的绝对路径。</summary>
        public string WriteBoth(string relative, byte[] content)
        {
            var pathA = Path.Combine(RootA, relative);
            var pathB = Path.Combine(RootB, relative);

            Directory.CreateDirectory(Path.GetDirectoryName(pathA)!);
            Directory.CreateDirectory(Path.GetDirectoryName(pathB)!);

            File.WriteAllBytes(pathA, content);
            File.WriteAllBytes(pathB, content);

            return pathA;
        }

        /// <summary>在两端写同一个文本文件，返回 A 端的绝对路径。</summary>
        public string WriteBoth(string relative, string content)
        {
            var pathA = Path.Combine(RootA, relative);
            var pathB = Path.Combine(RootB, relative);

            Directory.CreateDirectory(Path.GetDirectoryName(pathA)!);
            Directory.CreateDirectory(Path.GetDirectoryName(pathB)!);

            File.WriteAllText(pathA, content, Utf8NoBom);
            File.WriteAllText(pathB, content, Utf8NoBom);

            return pathA;
        }

        /// <summary>跑一轮同步（每轮新建引擎，模拟真实运行时的重启）。</summary>
        public Task<SyncRunResult> RunAsync(bool previewOnly = false)
        {
            var engine = new SyncEngine(Workspace.BuildEngineOptions(previewOnly));
            return engine.RunAsync(Task, Workspace.Journal, Workspace.BaseStore, CancellationToken.None);
        }

        /// <summary>用另一个（可注入故障的）任务跑一轮同步。</summary>
        public Task<SyncRunResult> RunWithAsync(SyncTask task)
        {
            var engine = new SyncEngine(Workspace.BuildEngineOptions());
            return engine.RunAsync(task, Workspace.Journal, Workspace.BaseStore, CancellationToken.None);
        }

        /// <summary>跑一次启动恢复。</summary>
        public async Task<RecoveryReport> RecoverAsync()
        {
            var report = await new StartupRecovery()
                .RecoverAsync(Task, Workspace.Journal, Workspace.BaseStore, CancellationToken.None)
                .ConfigureAwait(false);

            return report;
        }

        public void Dispose()
        {
            Workspace.Dispose();

            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(Root))
                    {
                        Directory.Delete(Root, recursive: true);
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
    }

    /// <summary>
    /// 「磁盘满」注入端点：临时文件写到一半就抛 <see cref="EndpointErrorKind.PermanentIo"/>。
    ///
    /// 为什么用装饰器而不是给生产端点加钩子：故障是**测试**的关注点，
    /// 生产代码不该为了测试长钩子（钩子自己也可能被"顺手"用于正常路径）。
    /// </summary>
    private sealed class DiskFullEndpoint : IFileSystemEndpoint
    {
        private readonly IFileSystemEndpoint _inner;

        public DiskFullEndpoint(IFileSystemEndpoint inner) => _inner = inner;

        public EndpointDescriptor Descriptor => _inner.Descriptor;

        public string RecycleRootPath => _inner.RecycleRootPath;

        public string QuarantineRootPath => _inner.QuarantineRootPath;

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => _inner.ProbeAsync(ct);

        public IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct) =>
            _inner.EnumerateAsync(directory, ct);

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            _inner.CreateDirectoryAsync(path, ct);

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            _inner.MoveToRecycleAsync(source, recyclePath, ct);

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            _inner.MoveFromRecycleAsync(recyclePath, target, ct);

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            _inner.DeleteEmptyDirectoryAsync(path, ct);

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.DeleteRecycleEntryAsync(recyclePath, ct);

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            _inner.MoveToQuarantineAsync(source, quarantinePath, ct);

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            _inner.EnumerateRecycleAsync(ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) =>
            _inner.OpenReadAsync(path, ct);

        public async ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct)
        {
            var temporary = await _inner.CreateNewTemporaryAsync(targetPath, operationId, ct).ConfigureAwait(false);
            return new TemporaryFile(temporary.Path, new DiskFullStream(temporary.Content));
        }

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => _inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            _inner.CommitAsync(request, ct);

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            _inner.MoveAsync(source, target, replaceExisting, ct);
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                _inner.MoveDirectoryAsync(source, target, ct);

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) =>
            _inner.DeleteAsync(path, ct);
    }

    /// <summary>
    /// 「删除空目录总是失败」注入端点（目录被占用 / 权限变化的替身）。
    /// </summary>
    private sealed class DeleteDirectoryFailingEndpoint : IFileSystemEndpoint
    {
        private readonly IFileSystemEndpoint _inner;

        public DeleteDirectoryFailingEndpoint(IFileSystemEndpoint inner) => _inner = inner;

        public EndpointDescriptor Descriptor => _inner.Descriptor;

        public string RecycleRootPath => _inner.RecycleRootPath;

        public string QuarantineRootPath => _inner.QuarantineRootPath;

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => _inner.ProbeAsync(ct);

        public IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct) =>
            _inner.EnumerateAsync(directory, ct);

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            _inner.CreateDirectoryAsync(path, ct);

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            _inner.MoveToRecycleAsync(source, recyclePath, ct);

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            _inner.MoveFromRecycleAsync(recyclePath, target, ct);

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            throw new EndpointException(
                EndpointErrorKind.PermanentIo,
                "模拟删除空目录失败：目录被占用。",
                path);

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.DeleteRecycleEntryAsync(recyclePath, ct);

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            _inner.MoveToQuarantineAsync(source, quarantinePath, ct);

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            _inner.EnumerateRecycleAsync(ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) =>
            _inner.OpenReadAsync(path, ct);

        public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
            _inner.CreateNewTemporaryAsync(targetPath, operationId, ct);

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => _inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            _inner.CommitAsync(request, ct);

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            _inner.MoveAsync(source, target, replaceExisting, ct);
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                _inner.MoveDirectoryAsync(source, target, ct);

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => _inner.DeleteAsync(path, ct);
    }

    /// <summary>第一次写入就抛「磁盘满」的流。</summary>
    private sealed class DiskFullStream : Stream
    {
        private readonly Stream _inner;

        public DiskFullStream(Stream inner) => _inner = inner;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw DiskFull();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
            throw DiskFull();

        private static EndpointException DiskFull() =>
            new(EndpointErrorKind.PermanentIo, "模拟磁盘满：写入失败。", null);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
