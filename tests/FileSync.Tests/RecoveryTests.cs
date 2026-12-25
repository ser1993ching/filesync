using System.Security.Cryptography;
using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;

namespace FileSync.Tests;

/// <summary>
/// 启动恢复器测试（docs/v3-文件操作事务与崩溃恢复.md §5 的七行判定表，每行一个测试）。
///
/// 判定必须严格按证据分支：证据不足时判 RecoveryRequired，禁止猜测。
/// </summary>
public sealed class RecoveryTests
{
    private const string TaskId = "task-recovery-1";

    // ---------------------------------------------------------------- 行 1

    [Fact]
    public async Task 行1_目标已是新内容_补记提交记录并幂等推进Base()
    {
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);
        var journal = new InMemoryStateStore();

        // 崩溃点：正式路径已经是新内容，但 journal 还没记 TargetCommitted。
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, item, TempPathOf(item).Value);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, TempPathOf(item).Value);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.AlreadyCommitted, outcome.Decision);
            Assert.True(outcome.Resolved);
            Assert.False(outcome.RequiresManualRecovery);
            Assert.True(report.BaseAdvanced);

            // 补记提交记录并写恢复结论。
            Assert.Contains(StateRecordType.OperationTargetCommitted, journal.Types);
            Assert.Contains(StateRecordType.OperationCompleted, journal.Types);
            Assert.Contains(StateRecordType.OperationBaselineUpdated, journal.Types);
            Assert.Equal(StateRecordType.RecoveryResolved, journal.Types[^1]);

            // Base 幂等推进：正式路径的摘要必须与预期新内容一致。
            var baseline = Assert.Single(await ReadBaseAsync(basePath));
            Assert.Equal(EntryKind.File, baseline.Kind);
            Assert.Equal(HashOf(content), baseline.FullHash);
            Assert.False(baseline.IsTombstone);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 行1_第二次启动无动作且不重复写Base()
    {
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, TempPathOf(item).Value);

        var basePath = NewBasePath();
        try
        {
            var task = CreateTask(source, target);
            var baseStore = new BaseStore(basePath);

            var first = await new StartupRecovery().RecoverAsync(task, journal, baseStore, CancellationToken.None);
            Assert.True(first.BaseAdvanced);

            var recordsAfterFirst = journal.Records.Count;
            var second = await new StartupRecovery().RecoverAsync(task, journal, baseStore, CancellationToken.None);

            // 第二次启动：没有待恢复操作，不写 journal、不写 Base。
            Assert.Equal(0, second.PendingOperationCount);
            Assert.Empty(second.Outcomes);
            Assert.False(second.BaseAdvanced);
            Assert.Equal(recordsAfterFirst, journal.Records.Count);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    // ---------------------------------------------------------------- 行 2

    [Fact]
    public async Task 行2_临时文件完整且目标仍是旧版_重放提交并把旧目标移入回收区()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint().AddFile("file.txt", oldContent);

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);

        // 临时文件完整（与预期新内容一致）。
        target.AddFile(tempPath.Value, newContent);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, item, tempPath.Value);
        await AppendAsync(journal, StateRecordType.OperationTempFlushed, item, tempPath.Value);
        await AppendAsync(journal, StateRecordType.OperationVerified, item, tempPath.Value);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, tempPath.Value);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.ReplayCommit, outcome.Decision);
            Assert.True(outcome.Resolved);

            // 正式路径已是新内容。
            Assert.Equal(newContent, target.ReadFile("file.txt"));

            // 关键：旧版本必须进了回收区，不得被静默覆盖丢失。
            Assert.NotNull(item.RecyclePath);
            Assert.True(target.RecycleExists(item.RecyclePath.Value));
            Assert.Equal(oldContent, target.ReadRecycleFile(item.RecyclePath.Value));

            // 临时文件已被提交（不再是临时文件）。
            Assert.False(target.FileExists(tempPath.Value));

            Assert.Contains(StateRecordType.OperationTargetCommitted, journal.Types);
            Assert.Contains(StateRecordType.OperationCompleted, journal.Types);

            var baseline = Assert.Single(await ReadBaseAsync(basePath));
            Assert.Equal(HashOf(newContent), baseline.FullHash);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 行2_重放提交时目标已被外部改动_判TargetChanged并停手()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");
        var changedContent = Encoding("被人改过");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint().AddFile("file.txt", changedContent);

        // 计划预期的是旧内容，实际目标已经被人改成别的内容。
        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);
        target.AddFile(tempPath.Value, newContent);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, tempPath.Value);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.TargetChanged, outcome.Decision);
        Assert.True(outcome.RequiresRescan);

        // 停手：正式路径不得被覆盖，临时文件也不得被提交。
        Assert.Equal(changedContent, target.ReadFile("file.txt"));
        Assert.True(target.FileExists(tempPath.Value));
    }

    // ---------------------------------------------------------------- 行 3

    [Fact]
    public async Task 行3_临时文件不完整且目标仍是旧版_删除临时文件并标记Retryable()
    {
        var newContent = Encoding("新内容内容内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint().AddFile("file.txt", oldContent);

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);

        // 半截临时文件：长度与摘要都不符。
        target.AddFile(tempPath.Value, Encoding("新内容"));

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, item, tempPath.Value);
        await AppendAsync(journal, StateRecordType.OperationCopying, item, tempPath.Value);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.DiscardTemporaryRetryable, outcome.Decision);
            Assert.True(outcome.Resolved);
            Assert.True(outcome.Retryable);

            // 半截文件绝不能留在正式路径上。
            Assert.False(target.FileExists(tempPath.Value));
            Assert.Equal(oldContent, target.ReadFile("file.txt"));

            // Base 不得推进（目标仍是旧版本）。
            Assert.False(report.BaseAdvanced);
            Assert.Empty(await ReadBaseAsync(basePath));
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    // ---------------------------------------------------------------- 行 4

    [Fact]
    public async Task 行4_目标既不是新内容也不是旧内容_判TargetChanged并要求重扫()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");
        var foreignContent = Encoding("第三方内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint().AddFile("file.txt", foreignContent);

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);
        target.AddFile(tempPath.Value, newContent);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, tempPath.Value);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.TargetChanged, outcome.Decision);
        Assert.True(outcome.RequiresRescan);
        Assert.False(outcome.RequiresManualRecovery);

        // 停手：既不覆盖目标，也不提交临时文件。
        Assert.Equal(foreignContent, target.ReadFile("file.txt"));
        Assert.True(target.FileExists(tempPath.Value));
    }

    // ---------------------------------------------------------------- 行 5

    [Fact]
    public async Task 行5_旧版本已在回收区且新版未提交_校验回收版本后继续提交()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);

        // 正式路径已空，旧版本在回收区。
        var target = new FakeEndpoint();
        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);
        target.AddFile(tempPath.Value, newContent);
        target.AddRecycleEntry(item.OperationId, "file.txt", oldContent, DateTimeOffset.UtcNow);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, tempPath.Value);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.ReplayCommitAfterRecycle, outcome.Decision);
            Assert.True(outcome.Resolved);

            // 新版本已提交，旧版本仍在回收区（不得被清掉）。
            Assert.Equal(newContent, target.ReadFile("file.txt"));
            Assert.Equal(oldContent, target.ReadRecycleFile(item.RecyclePath!.Value));

            var baseline = Assert.Single(await ReadBaseAsync(basePath));
            Assert.Equal(HashOf(newContent), baseline.FullHash);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 行5_继续提交失败_回滚旧版本不留空目标()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint();

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);
        target.AddFile(tempPath.Value, newContent);
        target.AddRecycleEntry(item.OperationId, "file.txt", oldContent, DateTimeOffset.UtcNow);

        // 提交阶段的移动失败。
        target.MoveFailure = (_, _) => true;

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, tempPath.Value);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.False(outcome.Resolved);
        Assert.True(outcome.Retryable);

        // 关键：不得留下空目标 —— 旧版本必须回到正式路径。
        Assert.Equal(oldContent, target.ReadFile("file.txt"));
        Assert.False(target.RecycleExists(item.RecyclePath!.Value));
    }

    [Fact]
    public async Task 行5_回收版本与记录不匹配_要求人工恢复且不写正式路径()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint();

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);
        var tempPath = TempPathOf(item);
        target.AddFile(tempPath.Value, newContent);

        // 回收区里是别的内容（版本不匹配）。
        target.AddRecycleEntry(item.OperationId, "file.txt", Encoding("别的内容"), DateTimeOffset.UtcNow);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item, tempPath.Value);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.RecoveryRequired, outcome.Decision);
        Assert.True(outcome.RequiresManualRecovery);
        Assert.Equal(1, report.ManualRecoveryCount);
        Assert.False(report.CanStartMonitoring);

        // 禁止猜测：不得写入正式路径，也不得动回收区。
        Assert.False(target.FileExists("file.txt"));
        Assert.True(target.RecycleExists(item.RecyclePath!.Value));
    }

    // ---------------------------------------------------------------- 行 6

    [Fact]
    public async Task 行6_源端已变且临时文件与预期不符_丢弃临时文件并要求重扫()
    {
        var newContent = Encoding("新内容");
        var changedSource = Encoding("源端已被改写");

        // 源端已经变了。
        var source = new FakeEndpoint().AddFile("file.txt", changedSource);
        var target = new FakeEndpoint().AddFile("file.txt", Encoding("旧内容"));

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: Encoding("旧内容"));
        var tempPath = TempPathOf(item);

        // 临时文件与预期不符（半截）。
        target.AddFile(tempPath.Value, Encoding("新"));

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, item, tempPath.Value);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.DiscardTemporaryRescan, outcome.Decision);
        Assert.True(outcome.RequiresRescan);

        // 临时文件被丢弃，正式路径保持原样。
        Assert.False(target.FileExists(tempPath.Value));
        Assert.Equal(Encoding("旧内容"), target.ReadFile("file.txt"));
    }

    [Fact]
    public async Task 行6_源端已删除_按源端已变处理并丢弃临时文件()
    {
        var newContent = Encoding("新内容");

        var source = new FakeEndpoint();
        var target = new FakeEndpoint().AddFile("file.txt", Encoding("旧内容"));

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: Encoding("旧内容"));
        var tempPath = TempPathOf(item);
        target.AddFile(tempPath.Value, Encoding("半截"));

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationTempCreated, item, tempPath.Value);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.DiscardTemporaryRescan, outcome.Decision);
        Assert.False(target.FileExists(tempPath.Value));
    }

    // ---------------------------------------------------------------- 行 7

    [Fact]
    public async Task 行7_证据不足_判RecoveryRequired且不写文件系统()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);
        var target = new FakeEndpoint();

        var item = CopyItem(newContent, targetExpectedToExist: true, targetContent: oldContent);

        // 既没有临时文件，也没有回收区里的旧版本，目标却已经消失：证据不足。
        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCommitIntent, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.RecoveryRequired, outcome.Decision);
        Assert.True(outcome.RequiresManualRecovery);
        Assert.False(report.CanStartMonitoring);

        // 禁止猜测：不得创建正式路径。
        Assert.False(target.FileExists("file.txt"));
        Assert.Contains(StateRecordType.RecoveryRequired, journal.Types);
    }

    [Fact]
    public async Task 行7_journal中间损坏_停机且不执行任何恢复写入()
    {
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);
        var journal = new CorruptStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var recordsBefore = journal.Records.Count;

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        Assert.False(report.JournalHealthy);
        Assert.False(report.CanStartMonitoring);
        Assert.Equal(1, report.ManualRecoveryCount);
        Assert.NotNull(report.CorruptAtOffset);

        // 停机：一条记录都不能再写。
        Assert.Equal(recordsBefore, journal.Records.Count);
    }

    [Fact]
    public async Task 行7_journal尾部半写_按截断规则处理并记录损坏位置()
    {
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);

        var journal = new TailTruncatedStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        Assert.True(report.JournalHealthy);
        Assert.Equal(1, report.TruncatedBytes);
        Assert.Contains(report.Diagnostics, text => text.Contains("截断"));
    }

    [Fact]
    public async Task 行7_journal操作记录载荷损坏_要求人工恢复且不自动处置()
    {
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var journal = new InMemoryStateStore();

        // 载荷损坏的操作记录：既不知道是哪个操作，也不能猜测。
        await journal.AppendAsync(
            StateRecordType.OperationPrepared,
            TaskId,
            Encoding("{ 这不是合法 JSON"),
            CancellationToken.None);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        // 证据不足 → 要求人工恢复，不允许进入监控与新计划阶段。
        Assert.Equal(1, report.ManualRecoveryCount);
        Assert.False(report.CanStartMonitoring);
        Assert.Contains(report.Diagnostics, text => text.Contains("载荷不可读"));

        // 不得对无法归属的记录做任何自动处置。
        Assert.Empty(report.Outcomes);
        Assert.Single(journal.Records);
    }

    // ---------------------------------------------------------------- 目录与删除类操作

    [Fact]
    public async Task KeepBoth_崩溃后旧版本在冲突副本_回滚旧版本不留空目标()
    {
        var newContent = Encoding("新内容");
        var oldContent = Encoding("旧内容");

        var source = new FakeEndpoint().AddFile("file.txt", newContent);

        // 旧版本已被改名到冲突副本，正式路径暂时不存在。
        var target = new FakeEndpoint().AddFile("conflict/file.txt", oldContent);

        var item = new SyncPlanItem
        {
            OperationId = "op-keepboth-1",
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.KeepBoth,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("file.txt"),
            AlternateTargetPath = RelativePath.Parse("conflict/file.txt"),
            ExpectedSourceFingerprint = ContentFingerprint.Full(HashOf(newContent), newContent.Length),
            ExpectedLength = newContent.Length,
            ExpectedTargetFingerprint = ContentFingerprint.Full(HashOf(oldContent), oldContent.Length),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(DateTimeOffset.UtcNow, "op-keepboth-1", "file.txt"),
        };

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.RestoreFromRecycle, outcome.Decision);
        Assert.True(outcome.RequiresRescan);

        // 不得留下空目标：旧版本从冲突副本搬回正式路径。
        Assert.Equal(oldContent, target.ReadFile("file.txt"));
        Assert.False(target.FileExists("conflict/file.txt"));
    }
    [Fact]
    public async Task 目录创建_崩溃后目标已存在_补记完成并推进目录基线()
    {
        var source = new FakeEndpoint().AddDirectory("empty/nested");
        var target = new FakeEndpoint().AddDirectory("empty/nested");

        var item = new SyncPlanItem
        {
            OperationId = "op-dir-create-1",
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty/nested"),
        };

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.DirectoryCreated, outcome.Decision);
            Assert.True(outcome.Resolved);

            var baseline = Assert.Single(await ReadBaseAsync(basePath));
            Assert.Equal(EntryKind.Directory, baseline.Kind);
            Assert.Null(baseline.FullHash);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 目录创建_崩溃后目标尚不存在_幂等补建目录()
    {
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint();

        var item = new SyncPlanItem
        {
            OperationId = "op-dir-create-2",
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.DirectoryCreated, outcome.Decision);
        Assert.Equal(EntryKind.Directory, (await target.GetMetadataAsync(item.RelativePath, CancellationToken.None))?.Kind);
    }

    [Fact]
    public async Task 目录回收_崩溃后源目录已删除_补记墓碑且不递归删除()
    {
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint().AddDirectory("empty");

        var item = new SyncPlanItem
        {
            OperationId = "op-dir-recycle-1",
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
            RecyclePath = RecyclePath.ForOperation(DateTimeOffset.UtcNow, "op-dir-recycle-1", "empty"),
        };

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationRecyclePlaceholderCreated, item);
        await AppendAsync(journal, StateRecordType.OperationSourceRemoved, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.DirectoryRecycled, outcome.Decision);
            Assert.True(outcome.Resolved);

            var baseline = Assert.Single(await ReadBaseAsync(basePath));
            Assert.True(baseline.IsTombstone);
            Assert.Equal(EntryKind.Directory, baseline.Kind);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 目录回收_源目录非空_拒绝回收且不删除任何内容()
    {
        var source = new FakeEndpoint().AddDirectory("empty").AddFile("empty/child.txt", Encoding("内容"));
        var target = new FakeEndpoint().AddDirectory("empty").AddFile("empty/child.txt", Encoding("内容"));

        var item = new SyncPlanItem
        {
            OperationId = "op-dir-recycle-2",
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
            RecyclePath = RecyclePath.ForOperation(DateTimeOffset.UtcNow, "op-dir-recycle-2", "empty"),
        };

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.Rescan, outcome.Decision);
        Assert.True(outcome.RequiresRescan);

        // 非空目录必须原样保留。
        Assert.True(target.FileExists("empty/child.txt"));
    }

    [Fact]
    public async Task 文件删除_旧版本已在回收区_补删正式路径并落墓碑()
    {
        var oldContent = Encoding("待删除");
        var source = new FakeEndpoint();
        var target = new FakeEndpoint().AddFile("gone.txt", oldContent);

        var item = new SyncPlanItem
        {
            OperationId = "op-file-delete-1",
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("gone.txt"),
            ExpectedTargetFingerprint = ContentFingerprint.Full(HashOf(oldContent), oldContent.Length),
            ExpectedLength = oldContent.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(DateTimeOffset.UtcNow, "op-file-delete-1", "gone.txt"),
        };

        target.AddRecycleEntry(item.OperationId, "gone.txt", oldContent, DateTimeOffset.UtcNow);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.FileDeleted, outcome.Decision);

            Assert.False(target.FileExists("gone.txt"));

            var baseline = Assert.Single(await ReadBaseAsync(basePath));
            Assert.True(baseline.IsTombstone);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    // ---------------------------------------------------------------- 基线更新记录（2026-12-25 修）

    [Fact]
    public async Task 基线更新记录不算待恢复操作()
    {
        // 「内容相同、只更新基线」的同步只会写 OperationBaselineUpdated。
        // 修复前：它被当成未完成的操作 → 每次启动都逐条取证（实测 12,101 条 = 39.9 s / 944 MB）。
        var content = Encoding("相同内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(0, report.PendingOperationCount);
            Assert.Empty(report.Outcomes);
            Assert.False(report.BaseAdvanced);

            // 关键：不许因为「基线更新」而补写恢复结论（那会让 journal 自我放大）。
            Assert.DoesNotContain(StateRecordType.RecoveryResolved, journal.Types);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 已完成复制含基线更新的操作不算待恢复操作()
    {
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);
        await AppendAsync(journal, StateRecordType.OperationCompleted, item);
        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(0, report.PendingOperationCount);
            Assert.Empty(report.Outcomes);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 没有完成记录的操作仍然待恢复()
    {
        // 回归护栏：修复不能把「真的没做完」的操作也放过。
        var content = Encoding("新内容");
        var source = new FakeEndpoint().AddFile("file.txt", content);
        var target = new FakeEndpoint().AddFile("file.txt", content);

        var item = CopyItem(content, targetExpectedToExist: true, targetContent: content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, report.PendingOperationCount);
            Assert.Single(report.Outcomes);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    // ---------------------------------------------------------------- 辅助

    private static byte[] Encoding(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    private static string HashOf(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content));

    private static SyncPlanItem CopyItem(
        byte[] newContent,
        bool targetExpectedToExist,
        byte[]? targetContent)
    {
        var operationId = "op-copy-" + Guid.NewGuid().ToString("N")[..8];
        var path = RelativePath.Parse("file.txt");

        return new SyncPlanItem
        {
            OperationId = operationId,
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.Copy,
            Direction = PlanDirection.ToB,
            RelativePath = path,
            ExpectedSourceFingerprint = ContentFingerprint.Full(HashOf(newContent), newContent.Length),
            ExpectedLength = newContent.Length,
            ExpectedTargetFingerprint = targetContent is null
                ? null
                : ContentFingerprint.Full(HashOf(targetContent), targetContent.Length),
            TargetExpectedToExist = targetExpectedToExist,
            RecyclePath = RecyclePath.ForOperation(DateTimeOffset.UtcNow, operationId, "file.txt"),
        };
    }

    private static RelativePath TempPathOf(SyncPlanItem item) =>
        TemporaryFileNaming.CreatePath(item.RelativePath, item.OperationId);

    private static async Task AppendAsync(
        IStateStore journal,
        StateRecordType type,
        SyncPlanItem item,
        string? tempPath = null)
    {
        var payload = new OperationJournalPayload
        {
            Action = item.Action.ToString(),
            OperationId = item.OperationId,
            Path = item.RelativePath.Value,
            TempPath = tempPath,
            ExpectedHash = item.ExpectedSourceFingerprint?.Value,
            ExpectedLength = item.ExpectedLength,
            ExpectedTargetHash = item.ExpectedTargetFingerprint?.Value,
            ExpectedTargetLength = item.ExpectedTargetFingerprint?.Length ?? 0,
            TargetExpectedToExist = item.TargetExpectedToExist,
            RecyclePath = item.RecyclePath?.Value,
            AlternateTargetPath = item.AlternateTargetPath?.Value,
            Side = "b",
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await journal.AppendAsync(type, item.TaskId, bytes, CancellationToken.None);
    }

    private static SyncTask CreateTask(FakeEndpoint source, FakeEndpoint target) => new()
    {
        TaskId = TaskId,
        Name = "recovery-test",
        EndpointA = source,
        EndpointB = target,
    };

    private static async Task<List<ScanEntry>> ReadBaseAsync(string basePath)
    {
        var entries = new List<ScanEntry>();
        await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static string NewBasePath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-recovery-{Guid.NewGuid():N}.base");

    private static void DeleteFile(string path)
    {
        foreach (var candidate in new[] { path, path + ".tmp" })
        {
            if (File.Exists(candidate))
            {
                File.Delete(candidate);
            }
        }
    }

    /// <summary>模拟 journal 中间损坏（重放在第一条记录前就停机）。</summary>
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
            Records.Add(new StateRecord
            {
                Sequence = Records.Count + 1,
                Type = type,
                TaskId = taskId,
                Payload = payload.ToArray(),
                Checksum = 0,
                WrittenAtUtc = DateTimeOffset.UtcNow,
            });

            return ValueTask.FromResult(Records[^1]);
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

    /// <summary>模拟 journal 尾部半写（可按截断规则处理）。</summary>
    private sealed class TailTruncatedStateStore : InMemoryStateStore
    {
        public override ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct) =>
            ValueTask.FromResult(new StateRecoveryReport
            {
                Healthy = true,
                LastCompleteSequence = 0,
                TruncatedBytes = 1,
                Diagnostics = ["尾部存在不完整记录：起始偏移 0，剩余 1 字节。", "已截断尾部 1 字节到偏移 0。"],
            });
    }
}
