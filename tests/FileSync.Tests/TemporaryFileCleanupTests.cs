using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Leases;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.State;
using FileSync.Storage.Quarantine;

namespace FileSync.Tests;

/// <summary>
/// 临时文件清理测试（`docs/任务计划.md` T1.7；规范 §6 临时文件清理规则）。
///
/// 核心红线：**五个确认条件必须同时成立才允许删除**；
/// 任一条件无法确认 → 不删（归属存疑的移入隔离区，其余保留并报告）。
/// </summary>
public sealed class TemporaryFileCleanupTests : IDisposable
{
    private const string TaskId = "task-cleanup-1";
    private const string OperationId = "op-cleanup-0001";

    private readonly string _stateRoot = Path.Combine(Path.GetTempPath(), $"filesync-cleanup-{Guid.NewGuid():N}");

    [Fact]
    public async Task 孤儿临时文件_五条件全部满足_被删除()
    {
        var endpoint = NewEndpoint();
        var target = endpoint.AddFile("dir/file.txt", Encoding("内容"));
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(2, report.ScannedCount);
        Assert.Equal(1, report.TemporaryFileCount);
        Assert.Equal(1, report.DeletedCount);
        Assert.Equal(0, report.QuarantinedCount);

        // 孤儿被删；正式文件不受影响。
        Assert.False(endpoint.FileExists(temporary));
        Assert.True(endpoint.FileExists("dir/file.txt"));
        Assert.Contains(StateRecordType.TemporaryFileDeleted, journal.Types);
    }

    [Fact]
    public async Task 文件名不符合约定_用户同名文件_完全不动()
    {
        var endpoint = NewEndpoint();

        // 用户自己起的、只是「看起来像」临时文件的名字。
        endpoint.AddFile("dir/my-backup.filesync-tmp.bak", Encoding("用户文件"));
        endpoint.AddFile("dir/notes.txt", Encoding("用户文件"));

        var journal = new InMemoryStateStore();

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(2, report.ScannedCount);
        Assert.Equal(0, report.TemporaryFileCount);
        Assert.Equal(0, report.DeletedCount);
        Assert.Equal(0, report.QuarantinedCount);

        // 不符合命名约定的文件按原因分类统计（完全不动）。
        Assert.Equal(2, report.ReasonCounts[CleanupReason.NotTemporaryName]);

        // 用户文件一个都不能动。
        Assert.True(endpoint.FileExists("dir/my-backup.filesync-tmp.bak"));
        Assert.True(endpoint.FileExists("dir/notes.txt"));
    }

    [Fact]
    public async Task journal里找不到操作_归属存疑_移入隔离区而不删除()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", "op-unknown-9999");

        var journal = new InMemoryStateStore();

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.ScannedCount);
        Assert.Equal(1, report.TemporaryFileCount);
        Assert.Equal(0, report.DeletedCount);
        Assert.Equal(1, report.QuarantinedCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.UnknownOperation]);

        // 绝不直接删除：文件被移到隔离区。
        Assert.False(endpoint.FileExists(temporary));
        Assert.Equal(1, endpoint.QuarantineCount);
        Assert.Contains(StateRecordType.TemporaryFileQuarantined, journal.Types);
    }

    [Fact]
    public async Task 操作仍在进行_恢复中引用的临时文件_保留不删不隔离()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, OperationId);

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.KeptCount);
        Assert.Equal(0, report.DeletedCount);
        Assert.Equal(0, report.QuarantinedCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.LiveOperation]);

        // 正在进行的操作的临时文件不能动。
        Assert.True(endpoint.FileExists(temporary));
    }

    [Fact]
    public async Task 操作待人工恢复_临时文件是证据_保留()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.RecoveryRequired, OperationId);

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.KeptCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.ManualRecoveryPending]);
        Assert.True(endpoint.FileExists(temporary));
    }

    [Fact]
    public async Task 任务租约仍有效_临时文件保留()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        var leases = new FakeLeaseProvider
        {
            Lease = new TaskLease
            {
                TaskId = TaskId,
                LeaseId = new LeaseId("lease-1"),
                OwnerId = "other-instance",
                ProcessInstanceId = "pid-2",
                AcquiredAtUtc = DateTimeOffset.UtcNow,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
                FormatVersion = 1,
            },
        };

        var report = await new TemporaryFileCleaner(
            new TemporaryFileCleanupOptions { LeaseProvider = leases })
            .CleanupAsync(CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.KeptCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.TaskLeaseActive]);
        Assert.True(endpoint.FileExists(temporary));
    }

    [Fact]
    public async Task 文件仍被句柄占用_临时文件保留()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        endpoint.UsageState = FileUsageState.InUse;

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.KeptCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.FileInUse]);
        Assert.True(endpoint.FileExists(temporary));
    }

    [Fact]
    public async Task 无法判断占用状态_临时文件保留()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        endpoint.UsageState = FileUsageState.Unknown;

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.KeptCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.UsageUnknown]);
        Assert.True(endpoint.FileExists(temporary));
    }

    [Fact]
    public async Task 配置未启用删除_临时文件跳过不删不隔离()
    {
        var endpoint = NewEndpoint();
        var temporary = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        var report = await new TemporaryFileCleaner(new TemporaryFileCleanupOptions { AllowDelete = false })
            .CleanupAsync(CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.SkippedCount);
        Assert.Equal(0, report.DeletedCount);
        Assert.Equal(0, report.QuarantinedCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.DeleteDisabled]);

        // 既不删也不隔离：文件原封不动。
        Assert.True(endpoint.FileExists(temporary));
        Assert.Equal(0, endpoint.QuarantineCount);
    }

    [Fact]
    public async Task 清理可重复执行_第二次启动无动作()
    {
        var endpoint = NewEndpoint();
        AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        var task = CreateTask(NewEndpoint(), endpoint);
        var cleaner = new TemporaryFileCleaner();

        var first = await cleaner.CleanupAsync(task, journal, CancellationToken.None);
        Assert.Equal(1, first.DeletedCount);

        var recordsAfterFirst = journal.Records.Count;
        var second = await cleaner.CleanupAsync(task, journal, CancellationToken.None);

        // 第二次：没有候选文件 → 无动作、无写入。
        Assert.Equal(0, second.ScannedCount);
        Assert.True(second.IsNoop);
        Assert.Equal(recordsAfterFirst, journal.Records.Count);
    }

    [Fact]
    public async Task 隔离区落盘_带原路径与原因记录()
    {
        var endpoint = NewEndpoint();
        AddTemporaryFile(endpoint, "dir", "op-unknown-4242");

        var journal = new InMemoryStateStore();

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.QuarantinedCount);

        var action = Assert.Single(report.Actions);
        Assert.Equal(TemporaryFileDisposition.Quarantined, action.Disposition);
        Assert.NotNull(action.QuarantinePath);

        // sidecar 记录：原路径 + 原因。
        var recordPath = Path.Combine(
            _stateRoot,
            "quarantine",
            action.QuarantinePath!.Replace('/', Path.DirectorySeparatorChar) + ".quarantine-meta.json");

        Assert.True(File.Exists(recordPath), $"隔离记录文件缺失：{recordPath}");

        var record = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(recordPath));
        Assert.NotNull(record);
        Assert.Contains("op-unknown-4242", record!.OriginalPath);
        Assert.Equal(CleanupReason.UnknownOperation.ToString(), record.Reason);

        // journal 审计记录。
        var audit = journal.Records.Last(record => record.Type == StateRecordType.TemporaryFileQuarantined);
        var payload = JsonSerializer.Deserialize<TemporaryFileCleanupPayload>(audit.Payload.Span);
        Assert.NotNull(payload);
        Assert.Equal("op-unknown-4242", payload!.OperationId);
        Assert.Equal(CleanupReason.UnknownOperation.ToString(), payload.Reason);
    }

    [Fact]
    public async Task 启动序列_先恢复后清理_恢复未能收敛的临时文件不被清理()
    {
        var endpoint = NewEndpoint();
        var live = AddTemporaryFile(endpoint, "dir", "op-live-1");
        var orphan = AddTemporaryFile(endpoint, "dir", "op-done-1");

        var journal = new InMemoryStateStore();

        // op-live-1：已准备未终结（恢复阶段取不到目标端元数据 → 端点不可达 → 无法收敛）。
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-live-1");
        await AppendAsync(journal, StateRecordType.OperationTempCreated, "op-live-1");

        // op-done-1：已完成（孤儿）。
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-done-1");
        await AppendAsync(journal, StateRecordType.OperationCompleted, "op-done-1");

        endpoint.MetadataUnavailable = true;

        var report = await new StartupSequence().RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, new BaseStore(Path.Combine(_stateRoot, "base.idx")), CancellationToken.None);

        Assert.True(report.CleanupExecuted);

        // 恢复未能收敛（操作仍在进行）的临时文件不得被清理。
        Assert.True(endpoint.FileExists(live));
        Assert.Equal(1, report.Cleanup.KeptCount);
        Assert.Equal(1, report.Cleanup.ReasonCounts[CleanupReason.LiveOperation]);

        // 孤儿临时文件被清理。
        Assert.False(endpoint.FileExists(orphan));
        Assert.Equal(1, report.Cleanup.DeletedCount);
    }

    [Fact]
    public async Task 启动序列_journal损坏时不做清理()
    {
        var endpoint = NewEndpoint();
        AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new CorruptStateStore();

        var report = await new StartupSequence().RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, null, CancellationToken.None);

        Assert.False(report.CanStartMonitoring);
        Assert.False(report.CleanupExecuted);
        Assert.Empty(report.Cleanup.Actions);
    }

    // ---------------------------------------------------------------- 稳态跳过（§156）

    [Fact]
    public async Task 稳态跳过_三条件同时成立_不走全树()
    {
        var endpoint = NewEndpoint();
        var orphan = AddTemporaryFile(endpoint, "dir", OperationId);

        var journal = new InMemoryStateStore();
        var marker = Path.Combine(_stateRoot, "temp-cleanup.done");
        Directory.CreateDirectory(_stateRoot);
        await File.WriteAllTextAsync(marker, string.Empty);

        var report = await new StartupSequence(cleanupMarkerPath: marker).RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, new BaseStore(Path.Combine(_stateRoot, "base.idx")), CancellationToken.None);

        // 跳过：即使树上真有一个孤儿临时文件也不走（跳错方向安全：下次条件变化就清）。
        Assert.False(report.CleanupExecuted);
        Assert.True(report.CleanupSkippedBecauseClean);
        Assert.True(endpoint.FileExists(orphan));
    }

    [Fact]
    public async Task 标记不存在_照旧全树走_跑完写标记()
    {
        var endpoint = NewEndpoint();
        var journal = new InMemoryStateStore();
        var marker = Path.Combine(_stateRoot, "temp-cleanup.done");
        Directory.CreateDirectory(_stateRoot);

        var first = await new StartupSequence(cleanupMarkerPath: marker).RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, new BaseStore(Path.Combine(_stateRoot, "base.idx")), CancellationToken.None);

        Assert.True(first.CleanupExecuted);
        Assert.False(first.CleanupSkippedBecauseClean);
        Assert.True(File.Exists(marker));

        // 第二轮：标记在 + journal 干净 → 跳过。
        var second = await new StartupSequence(cleanupMarkerPath: marker).RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, new BaseStore(Path.Combine(_stateRoot, "base.idx")), CancellationToken.None);

        Assert.False(second.CleanupExecuted);
        Assert.True(second.CleanupSkippedBecauseClean);
    }

    [Fact]
    public async Task journal有未收敛操作_标记在也必走全树()
    {
        var endpoint = NewEndpoint();
        var orphan = AddTemporaryFile(endpoint, "dir", "op-done-1");

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-done-1");
        await AppendAsync(journal, StateRecordType.OperationCompleted, "op-done-1");

        // 恢复阶段这次动了手（有未收敛操作被收敛）→ ResolvedCount > 0 → 必走。
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-live-1");
        await AppendAsync(journal, StateRecordType.OperationTempCreated, "op-live-1");

        var marker = Path.Combine(_stateRoot, "temp-cleanup.done");
        Directory.CreateDirectory(_stateRoot);
        await File.WriteAllTextAsync(marker, string.Empty);

        var report = await new StartupSequence(cleanupMarkerPath: marker).RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, new BaseStore(Path.Combine(_stateRoot, "base.idx")), CancellationToken.None);

        Assert.True(report.CleanupExecuted);
        Assert.False(report.CleanupSkippedBecauseClean);

        // 孤儿被清；标记被重写（这轮清理完整跑完）。
        Assert.False(endpoint.FileExists(orphan));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task 截断或有目录读不到_不写标记()
    {
        var endpoint = NewEndpoint();
        for (var i = 0; i < 3; i++)
        {
            AddTemporaryFile(endpoint, "dir", $"op-done-{i}");
        }

        var journal = new InMemoryStateStore();
        foreach (var suffix in new[] { "0", "1", "2" })
        {
            await AppendAsync(journal, StateRecordType.OperationPrepared, $"op-done-{suffix}");
            await AppendAsync(journal, StateRecordType.OperationCompleted, $"op-done-{suffix}");
        }

        var marker = Path.Combine(_stateRoot, "temp-cleanup.done");
        Directory.CreateDirectory(_stateRoot);

        // 单次上限 2：第三个候选没看 → 截断 → 绝不写标记。
        var cleaner = new TemporaryFileCleaner(new TemporaryFileCleanupOptions { MaxEntriesPerRun = 2 });
        var report = await new StartupSequence(cleaner: cleaner, cleanupMarkerPath: marker).RunAsync(
            CreateTask(NewEndpoint(), endpoint), journal, new BaseStore(Path.Combine(_stateRoot, "base.idx")), CancellationToken.None);

        Assert.True(report.CleanupExecuted);
        Assert.True(report.Cleanup.Truncated);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task 隔离区落盘_真实文件系统_隔离目录与记录文件都在任务数据目录()
    {
        var syncRoot = Path.Combine(_stateRoot, "sync");
        var stateRoot = Path.Combine(_stateRoot, "state");
        Directory.CreateDirectory(syncRoot);
        Directory.CreateDirectory(stateRoot);

        var endpoint = FileSync.Platform.Windows.Endpoints.WindowsFileSystemEndpoint
            .CreateProbed(syncRoot, resolveFileIds: false, stateRootPath: stateRoot);

        var temporary = TemporaryFileNaming.CreatePath(RelativePath.Parse("dir/file.txt"), "op-unknown-4242");
        Directory.CreateDirectory(Path.Combine(syncRoot, "dir"));
        await File.WriteAllTextAsync(Path.Combine(syncRoot, temporary.Value.Replace('/', Path.DirectorySeparatorChar)), "半截内容");

        var journal = new InMemoryStateStore();

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(1, report.QuarantinedCount);
        Assert.Equal(0, report.DeletedCount);

        // 原位置已经没有它了。
        Assert.False(File.Exists(Path.Combine(syncRoot, temporary.Value.Replace('/', Path.DirectorySeparatorChar))));

        // 隔离区在任务数据目录里：<state>/quarantine/<yyyyMMdd>/<OperationId>/<原名>
        var quarantineRoot = Path.Combine(stateRoot, "quarantine");
        Assert.True(Directory.Exists(quarantineRoot));

        var entries = Directory.GetFiles(quarantineRoot, "*", SearchOption.AllDirectories);
        Assert.Contains(entries, path => Path.GetFileName(path) == temporary.Name);
        Assert.Contains(entries, path => path.EndsWith(".quarantine-meta.json", StringComparison.Ordinal));

        // sidecar 内容：原路径 + 原因。
        var recordPath = entries.First(path => path.EndsWith(".quarantine-meta.json", StringComparison.Ordinal));
        var record = JsonSerializer.Deserialize<QuarantineRecord>(await File.ReadAllTextAsync(recordPath));
        Assert.NotNull(record);
        Assert.Equal(CleanupReason.UnknownOperation.ToString(), record!.Reason);
        Assert.Contains("op-unknown-4242", record.OriginalPath);
    }

    [Fact]
    public async Task 报告_含扫描删除隔离跳过与原因分类()
    {
        var endpoint = NewEndpoint();

        // 孤儿（删除）。
        AddTemporaryFile(endpoint, "dir", "op-done-1");

        // 在途（保留）。
        AddTemporaryFile(endpoint, "dir", "op-live-1");

        // 未知归属（隔离）。
        AddTemporaryFile(endpoint, "dir", "op-unknown-1");

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-done-1");
        await AppendAsync(journal, StateRecordType.OperationCompleted, "op-done-1");
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-live-1");

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        Assert.Equal(3, report.ScannedCount);
        Assert.Equal(3, report.TemporaryFileCount);
        Assert.Equal(1, report.DeletedCount);
        Assert.Equal(1, report.KeptCount);
        Assert.Equal(1, report.QuarantinedCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.LiveOperation]);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.UnknownOperation]);
        Assert.Equal(3, report.Actions.Count);
    }

    // ---------------------------------------------------------------- 枚举失败降级（缺陷修复）

    [Fact]
    public async Task 子目录枚举失败_只降级_其余目录照常清理_子树内一个都不动()
    {
        var endpoint = NewEndpoint();
        endpoint.AddFile("ok/file.txt", Encoding("正式文件"));
        var cleanable = AddTemporaryFile(endpoint, "ok", OperationId);
        var invisible = AddTemporaryFile(endpoint, "blocked/deep", "op-hidden-0001");

        // 拒绝枚举 blocked 子树：真实场景是 ACL 拒绝、目录被拔盘、SMB 断线。
        endpoint.EnumerationFailureFor = path => path.Value.StartsWith("blocked", StringComparison.Ordinal)
            ? new EndpointException(EndpointErrorKind.AccessDenied, "拒绝访问", path)
            : null;

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, OperationId);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, OperationId);
        await AppendAsync(journal, StateRecordType.OperationCompleted, OperationId);

        // 这个调用以前会直接抛 EndpointException，把整轮启动序列（进而整轮同步）带崩。
        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        // 1. 没崩：能看到的孤儿照常清理。
        Assert.Equal(1, report.DeletedCount);
        Assert.Equal(0, report.QuarantinedCount);
        Assert.False(endpoint.FileExists(cleanable));

        // 2. 看不见的子树要**如实计入报告**，不许静默跳过。
        Assert.False(report.IsScanComplete);
        Assert.Equal(1, report.UnreadableDirectoryCount);
        Assert.Contains("b:blocked", report.UnreadableDirectories);
        Assert.Contains(report.Diagnostics, d => d.Contains("未能枚举", StringComparison.Ordinal));

        // 3. 看不见的子树里一个都不许动 —— 看不见 ≠ 已消失，也 ≠ 不归属。
        Assert.True(endpoint.FileExists(invisible));
    }

    [Fact]
    public async Task 根目录枚举失败_按端点不可用抛出_不降级成部分观察()
    {
        var endpoint = NewEndpoint();
        endpoint.AddFile("file.txt", Encoding("内容"));
        endpoint.EnumerationFailureFor = path => path.IsRoot
            ? new EndpointException(EndpointErrorKind.EndpointUnavailable, "端点不可用", path)
            : null;

        // 根目录读不到 = 端点不可用：跟扫描器同一口径，不能降级成「部分观察」继续跑，
        // 否则启动流程会拿一个空扫描结果当“没事”推进下去。
        var ex = await Assert.ThrowsAsync<EndpointException>(() =>
            new TemporaryFileCleaner().CleanupAsync(
                CreateTask(NewEndpoint(), endpoint), new InMemoryStateStore(), CancellationToken.None));

        Assert.Equal(EndpointErrorKind.EndpointUnavailable, ex.Kind);
    }

    [Fact]
    public async Task 全部可读_报告标记扫描完整()
    {
        var endpoint = NewEndpoint();
        endpoint.AddFile("dir/file.txt", Encoding("内容"));

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), new InMemoryStateStore(), CancellationToken.None);

        Assert.True(report.IsScanComplete);
        Assert.Equal(0, report.UnreadableDirectoryCount);
        Assert.Empty(report.UnreadableDirectories);
    }

    // ---------------------------------------------------------------- 保留目录（2026-12-23 实测缺陷）

    [Fact]
    public async Task 隔离区在同步root内_清理器跳过保留目录_不崩溃()
    {
        // 2026-12-23 实测缺陷：端点级状态搬进同步 root 内的 .filesync-trash 后，
        // 隔离记录 sidecar 就落在保留目录里。扫描器会排除 .filesync-trash，
        // 清理器以前不排除 → 把 sidecar 当成孤儿临时文件 →
        // 拿 sidecar 文件名当操作编号去建隔离区路径 → ArgumentException → 整轮同步崩。
        var syncRoot = Path.Combine(_stateRoot, "sync-reserved");
        var stateRoot = Path.Combine(syncRoot, ReservedPaths.TrashDirectoryName);
        Directory.CreateDirectory(syncRoot);

        var endpoint = FileSync.Platform.Windows.Endpoints.WindowsFileSystemEndpoint
            .CreateProbed(syncRoot, resolveFileIds: false, stateRootPath: stateRoot);

        // 上一次隔离留下的记录文件。
        var sidecar = Path.Combine(
            stateRoot,
            "quarantine",
            "20261223",
            "op-abc123",
            ".leaf.bin.filesync-tmp.op-abc123.quarantine-meta.json");
        Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
        await File.WriteAllTextAsync(sidecar, "{}");

        // 以前这个调用直接抛 ArgumentException（进程退出码 0xE0434352）。
        var report = await new StartupSequence().RunAsync(
            CreateTask(NewEndpoint(), endpoint), new InMemoryStateStore(), null, CancellationToken.None);

        Assert.True(report.CleanupExecuted);
        Assert.Equal(0, report.Cleanup.DeletedCount);
        Assert.Equal(0, report.Cleanup.QuarantinedCount);
        Assert.Equal(0, report.Cleanup.KeptCount);

        // 保留目录里的东西一个都不许动。
        Assert.True(File.Exists(sidecar));
    }

    [Fact]
    public async Task 保留目录里的文件_根本不进扫描范围()
    {
        var endpoint = NewEndpoint();
        var path = $"{ReservedPaths.TrashDirectoryName}/quarantine/20261223/op-abc123"
            + "/.leaf.bin.filesync-tmp.op-abc123.quarantine-meta.json";
        endpoint.AddFile(path, Encoding("{}"));

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), new InMemoryStateStore(), CancellationToken.None);

        // 保留目录被跳过（与扫描器同口径）：文件既没被扫描，也没被当成临时文件。
        Assert.Equal(0, report.ScannedCount);
        Assert.Equal(0, report.TemporaryFileCount);
        Assert.True(endpoint.FileExists(path));
    }

    [Fact]
    public async Task 单个候选处理出错_不带崩整轮_保留文件并记账()
    {
        var endpoint = NewEndpoint();
        var broken = AddTemporaryFile(endpoint, "dir", "op-broken-0001");
        var normal = AddTemporaryFile(endpoint, "dir", "op-normal-0001");

        // 隔离区写入时抛出非预期异常（模拟底层 IO 层的怪问题）。
        endpoint.QuarantineFailure = new InvalidOperationException("隔离区炸了");

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, "op-normal-0001");
        await AppendAsync(journal, StateRecordType.OperationCompleted, "op-normal-0001");

        var report = await new TemporaryFileCleaner().CleanupAsync(
            CreateTask(NewEndpoint(), endpoint), journal, CancellationToken.None);

        // 坏的那个：保留 + 记账，不删。
        Assert.True(endpoint.FileExists(broken));
        Assert.Equal(1, report.KeptCount);
        Assert.Equal(1, report.ReasonCounts[CleanupReason.QuarantineFailed]);
        Assert.Contains(report.Diagnostics, d => d.Contains("隔离区炸了", StringComparison.Ordinal));

        // 好的那个：照常处理（证明一个坏文件没有让整轮停下来）。
        Assert.False(endpoint.FileExists(normal));
        Assert.Equal(1, report.DeletedCount);
    }

    // ---------------------------------------------------------------- 辅助

    private static byte[] Encoding(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    /// <summary>构造带任务数据目录的端点（隔离区落在临时目录里）。</summary>
    private FakeEndpoint NewEndpoint()
    {
        var endpoint = new FakeEndpoint
        {
            Descriptor = new FakeEndpoint().Descriptor with { StateRootPath = _stateRoot },
            QuarantineRootPath = Path.Combine(_stateRoot, "quarantine"),
        };

        return endpoint;
    }

    /// <summary>按临时文件命名约定放一个临时文件，返回它的相对路径。</summary>
    private static string AddTemporaryFile(FakeEndpoint endpoint, string directory, string operationId)
    {
        var path = TemporaryFileNaming.CreatePath(RelativePath.Parse($"{directory}/file.txt"), operationId);
        endpoint.AddFile(path.Value, Encoding("半截内容"));
        return path.Value;
    }

    private static async Task AppendAsync(IStateStore journal, StateRecordType type, string operationId)
    {
        var payload = new OperationJournalPayload
        {
            Action = "Copy",
            OperationId = operationId,
            Path = "dir/file.txt",
            Side = "b",
        };

        await journal.AppendAsync(type, TaskId, JsonSerializer.SerializeToUtf8Bytes(payload), CancellationToken.None);
    }

    private static SyncTask CreateTask(IFileSystemEndpoint endpointA, IFileSystemEndpoint endpointB) => new()
    {
        TaskId = TaskId,
        Name = "cleanup-test",
        EndpointA = endpointA,
        EndpointB = endpointB,
    };

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_stateRoot))
            {
                Directory.Delete(_stateRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>租约假实现（只实现查询）。</summary>
    private sealed class FakeLeaseProvider : ILeaseProvider
    {
        public TaskLease? Lease { get; set; }

        public ValueTask<TaskLease?> QueryAsync(string taskId, CancellationToken ct) =>
            ValueTask.FromResult(Lease);

        public ValueTask<LeaseAcquireResult> TryAcquireAsync(string taskId, TimeSpan duration, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<bool> TryRenewAsync(LeaseId leaseId, TimeSpan duration, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask ReleaseAsync(LeaseId leaseId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>模拟 journal 中间损坏（重放停机）。</summary>
    private sealed class CorruptStateStore : IStateStore
    {
        public List<StateRecord> Records { get; } = [];

        public ValueTask InitializeAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<StateRecord> AppendAsync(
            StateRecordType type,
            string taskId,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct)
        {
            var record = new StateRecord
            {
                Sequence = Records.Count + 1,
                Type = type,
                TaskId = taskId,
                Payload = payload.ToArray(),
                Checksum = 0,
                WrittenAtUtc = DateTimeOffset.UtcNow,
            };

            Records.Add(record);
            return ValueTask.FromResult(record);
        }

        public async IAsyncEnumerable<StateRecord> ReplayAsync(
            long fromSequenceExclusive,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<StateSnapshotInfo> WriteSnapshotAsync(IAsyncEnumerable<StateRecord> records, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct) =>
            ValueTask.FromResult<StateSnapshotInfo?>(null);

        public ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct) =>
            ValueTask.FromResult(new StateRecoveryReport
            {
                Healthy = false,
                LastCompleteSequence = 0,
                TruncatedBytes = 0,
                CorruptAtSequence = 1,
                CorruptAtOffset = 0,
                CorruptReason = "模拟中间损坏",
                RequiresReadOnlyDiagnosis = true,
            });
    }
}
