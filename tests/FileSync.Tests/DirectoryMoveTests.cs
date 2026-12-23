using System.Text.Json;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;

namespace FileSync.Tests;

/// <summary>
/// 改名就地搬移**阶段 2：目录整棵搬**（详案 §4 的目录门 + §5.4 执行层 + §5.6 恢复）。
///
/// 这一层要守住三件事：
/// <list type="number">
/// <item>只有「整棵都对得上」的目录才收成一次系统调用，任何成员可疑就退回文件级；</item>
/// <item>执行层搬前搬后都要复核，且**绝不覆盖**已有的新根；</item>
/// <item>恢复器不能拿文件的口径（比摘要）去判目录。</item>
/// </list>
/// </summary>
public sealed class DirectoryMoveTests
{
    private const string HashA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private const string HashB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private static readonly byte[] Content = "hello directory rename"u8.ToArray();

    // ================================================================ 计划改写层

    [Fact]
    public async Task 整棵目录对得上_收成一个目录Move()
    {
        var path = NewPlanPath();

        try
        {
            await WritePlanAsync(path,
            [
                DeleteItem("photos/2024/a.jpg", HashA),
                DeleteItem("photos/2024/b.jpg", HashA),
                CopyItem("pics/2024/a.jpg", "photos/2024/a.jpg", HashA, isDirectory: true),
                CopyItem("pics/2024/b.jpg", "photos/2024/b.jpg", HashA, isDirectory: true),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);
            Assert.Equal(1, result.MoveCount);
            Assert.Equal(1, result.DirectoryMoveCount);
            Assert.Equal(2, result.ConvertedCopyCount);
            Assert.Equal(2, result.CoalescedCopyCount);

            var items = await ReadAllAsync(path);
            var move = Assert.Single(items);

            Assert.Equal(SyncAction.Move, move.Action);
            Assert.True(move.MoveSourceIsDirectory);
            Assert.Equal("photos", move.MoveSourcePath?.Value);
            Assert.Equal("pics", move.RelativePath.Value);
            Assert.False(move.TargetExpectedToExist);
            Assert.True(move.RenameCleanup);
        }
        finally
        {
            CleanPlan(path);
        }
    }

    [Fact]
    public async Task 目录里有一个成员内容不同源_整组放弃退回文件级()
    {
        var path = NewPlanPath();

        try
        {
            // b.jpg 这一对「改名 + 改内容」：搬过去会把对端旧内容留在新名字下。
            await WritePlanAsync(path,
            [
                DeleteItem("photos/2024/a.jpg", HashA),
                DeleteItem("photos/2024/b.jpg", HashA),
                CopyItem("pics/2024/a.jpg", "photos/2024/a.jpg", HashA, isDirectory: true),
                CopyItem("pics/2024/b.jpg", "photos/2024/b.jpg", HashB, isDirectory: true),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);

            // 整组放弃 → 只剩 a.jpg 的文件级搬移，目录项一个都不许有。
            Assert.Equal(1, result.MoveCount);
            Assert.Equal(0, result.DirectoryMoveCount);

            var items = await ReadAllAsync(path);

            // 同源成员 a.jpg 退回文件级搬移；不同源的 b.jpg 保持原样（复制 + 永久删）。
            Assert.Equal(3, items.Count);

            var move = Assert.Single(items, item => item.Action == SyncAction.Move);
            Assert.False(move.MoveSourceIsDirectory);
            Assert.Equal("pics/2024/a.jpg", move.RelativePath.Value);
            Assert.Equal("photos/2024/a.jpg", move.MoveSourcePath?.Value);

            var copy = Assert.Single(items, item => item.Action == SyncAction.Copy);
            Assert.Equal("pics/2024/b.jpg", copy.RelativePath.Value);
            Assert.Equal("photos/2024/b.jpg", copy.MoveSourcePath?.Value);

            var del = Assert.Single(items, item => item.Action == SyncAction.DeletePermanent);
            Assert.Equal("photos/2024/b.jpg", del.RelativePath.Value);
            Assert.Contains(items, item => item.Action == SyncAction.Move && item.RelativePath.Value == "pics/2024/a.jpg");
        }
        finally
        {
            CleanPlan(path);
        }
    }

    [Fact]
    public async Task 子项自己挪了位置而不是整棵目录改名_不收成目录项()
    {
        var path = NewPlanPath();

        try
        {
            // 根以下逐段不一致：这其实是「目录里的某个文件被挪到了另一个目录」，不是整棵改名。
            await WritePlanAsync(path,
            [
                DeleteItem("photos/2024/a.jpg", HashA),
                CopyItem("pics/2025/a.jpg", "photos/2024/a.jpg", HashA, isDirectory: true),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);
            Assert.Equal(0, result.DirectoryMoveCount);
            Assert.False(Assert.Single(await ReadAllAsync(path)).MoveSourceIsDirectory);
        }
        finally
        {
            CleanPlan(path);
        }
    }

    [Fact]
    public async Task 文件级修改名不带目录标记_不收成目录项()
    {
        var path = NewPlanPath();

        try
        {
            // 单文件改名：RenameDetector 不会给它打 isDirectory 标记。
            await WritePlanAsync(path,
            [
                DeleteItem("photos/a.jpg", HashA),
                CopyItem("photos/b.jpg", "photos/a.jpg", HashA, isDirectory: false),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);
            Assert.Equal(1, result.MoveCount);
            Assert.Equal(0, result.DirectoryMoveCount);
            Assert.False(Assert.Single(await ReadAllAsync(path)).MoveSourceIsDirectory);
        }
        finally
        {
            CleanPlan(path);
        }
    }

    [Fact]
    public async Task 中性成员在根之下不重复_目录项追加在末尾且顺序不乱()
    {
        var path = NewPlanPath();

        try
        {
            // 目录改名 + 一个完全无关的复制项：改写后计划仍必须按路径递增。
            await WritePlanAsync(path,
            [
                DeleteItem("photos/a.jpg", HashA),
                CopyItem("pics/a.jpg", "photos/a.jpg", HashA, isDirectory: true),
                CopyItem("zzz.txt", "yyy.txt", HashB, isDirectory: false),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);
            Assert.Equal(1, result.DirectoryMoveCount);

            var items = await ReadAllAsync(path);

            // 文件级那一对已经被目录项吃掉 → 只剩「无关复制项 + 目录 Move」。
            Assert.Equal(2, items.Count);
            Assert.Equal("zzz.txt", items[0].RelativePath.Value);
            Assert.Equal(SyncAction.Copy, items[0].Action);
            Assert.Equal("pics", items[1].RelativePath.Value);
            Assert.True(items[1].MoveSourceIsDirectory);
        }
        finally
        {
            CleanPlan(path);
        }
    }

    // ================================================================ 执行层

    [Fact]
    public async Task 目录整棵搬成功_一次系统调用_旧根没了新根在_基线目录条目()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint()
            .AddDirectory("pics")
            .AddFile("pics/a.jpg", Content)
            .AddFile("pics/sub/b.jpg", Content);
        var target = new FakeEndpoint()
            .AddDirectory("photos")
            .AddFile("photos/a.jpg", Content)
            .AddFile("photos/sub/b.jpg", Content);
        var journal = new InMemoryStateStore();
        var item = DirectoryMoveItem("pics", "photos");

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);

            // 目标端：整棵搬过去了（含子目录），旧根没了。
            Assert.False(target.DirectoryExists("photos"));
            Assert.True(target.DirectoryExists("pics"));
            Assert.Equal(Content, target.ReadFile("pics/a.jpg"));
            Assert.Equal(Content, target.ReadFile("pics/sub/b.jpg"));

            // 一次系统调用搬完一整棵树，不是逐文件复制。
            Assert.Equal(1, target.MoveDirectoryCallCount);
            Assert.Equal(0, target.RecycleCount);

            // 基线：新根一条目录条目 + 旧根一条目录墓碑。
            var entries = new List<ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var newEntry = entries.Single(entry => entry.Path.Value == "pics");
            Assert.False(newEntry.IsTombstone);
            Assert.Equal(EntryKind.Directory, newEntry.Kind);

            var oldEntry = entries.Single(entry => entry.Path.Value == "photos");
            Assert.True(oldEntry.IsTombstone);
            Assert.Equal(EntryKind.Directory, oldEntry.Kind);
        }
        finally
        {
            CleanPlan(planPath);
            DeleteIfExists(basePath);
        }
    }

    [Fact]
    public async Task 目录搬移失败_不回退逐文件_直接失败且旧根原样()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);
        var target = new FakeEndpoint().AddDirectory("photos").AddFile("photos/a.jpg", Content);
        target.MoveFailureKind = EndpointErrorKind.PermanentIo;
        target.MoveFailure = (from, to) => from.Value == "photos";

        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, DirectoryMoveItem("pics", "photos"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            // 目录搬移没有「逐文件复制」这条回退路径（那是另一个动作，语义不同），
            // 失败就是失败，交给重试/人工。
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);

            Assert.True(target.DirectoryExists("photos"));
            Assert.False(target.DirectoryExists("pics"));
        }
        finally
        {
            CleanPlan(planPath);
        }
    }

    [Fact]
    public async Task 目标端新根已存在_不搬_旧根原样保留()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);
        var target = new FakeEndpoint()
            .AddDirectory("photos")
            .AddFile("photos/a.jpg", Content)
            .AddFile("pics/别人的.txt", Content);
        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, DirectoryMoveItem("pics", "photos"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);

            // 绝不覆盖：新根里别人刚写的东西原样留着，旧根没动。
            Assert.Equal(Content, target.ReadFile("pics/别人的.txt"));
            Assert.True(target.DirectoryExists("photos"));
        }
        finally
        {
            CleanPlan(planPath);
        }
    }

    // ================================================================ 启动恢复

    [Fact]
    public async Task 恢复_目录搬成了_补记并写目录基线()
    {
        var source = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);
        var target = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);

        var item = DirectoryMoveItem("pics", "photos");
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var basePath = NewPlanPath() + ".base";

        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.AlreadyCommitted, outcome.Decision);
            Assert.True(outcome.Resolved);
            Assert.False(outcome.RequiresManualRecovery);

            var entries = new List<ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            Assert.Equal(EntryKind.Directory, entries.Single(entry => entry.Path.Value == "pics").Kind);
            var tombstone = entries.Single(entry => entry.Path.Value == "photos");
            Assert.True(tombstone.IsTombstone);
            Assert.Equal(EntryKind.Directory, tombstone.Kind);
        }
        finally
        {
            DeleteIfExists(basePath);
        }
    }

    [Fact]
    public async Task 恢复_新旧根都在_判为目标被改_交人工()
    {
        var source = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);
        var target = new FakeEndpoint()
            .AddDirectory("pics")
            .AddFile("pics/a.jpg", Content)
            .AddDirectory("photos")
            .AddFile("photos/a.jpg", Content);

        var item = DirectoryMoveItem("pics", "photos");
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.TargetChanged, outcome.Decision);
        Assert.True(outcome.RequiresRescan);

        // 不得写旧根墓碑（旧根还在，写墓碑会掩盖一个真实存在的目录）。
        Assert.DoesNotContain(StateRecordType.TombstoneRecorded, journal.Types);
    }

    [Fact]
    public async Task 恢复_新根不在_重扫重来()
    {
        var source = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);
        var target = new FakeEndpoint().AddDirectory("photos").AddFile("photos/a.jpg", Content);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, DirectoryMoveItem("pics", "photos"));

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.NothingToDo, outcome.Decision);
        Assert.True(outcome.RequiresRescan);
        Assert.False(outcome.RequiresManualRecovery);
    }

    [Fact]
    public async Task 恢复_新根是同名文件而不是目录_判为目标被改()
    {
        var source = new FakeEndpoint().AddDirectory("pics").AddFile("pics/a.jpg", Content);
        var target = new FakeEndpoint().AddDirectory("photos").AddFile("photos/a.jpg", Content);
        target.AddFile("pics", Content);

        var journal = new InMemoryStateStore();
        await AppendAsync(journal, StateRecordType.OperationPrepared, DirectoryMoveItem("pics", "photos"));

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        Assert.Equal(RecoveryDecision.TargetChanged, Assert.Single(report.Outcomes).Decision);
    }

    // ================================================================ 辅助

    private static SyncPlanItem DeleteItem(string relativePath, string hash) => new()
    {
        OperationId = $"op-del-{relativePath}",
        TaskId = "task-1",
        ScanEpochId = Guid.Parse("00000000-0000-0000-0000-000000000001"),
        Action = SyncAction.DeletePermanent,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse(relativePath),
        ExpectedTargetFingerprint = new ContentFingerprint { Kind = FingerprintKind.Full, Value = hash, Length = 4 },
        TargetExpectedToExist = true,
        RenameCleanup = true,
    };

    private static SyncPlanItem CopyItem(string relativePath, string source, string hash, bool isDirectory) => new()
    {
        OperationId = $"op-copy-{relativePath}",
        TaskId = "task-1",
        ScanEpochId = Guid.Parse("00000000-0000-0000-0000-000000000001"),
        Action = SyncAction.Copy,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse(relativePath),
        ExpectedSourceFingerprint = new ContentFingerprint { Kind = FingerprintKind.Full, Value = hash, Length = 4 },
        ExpectedLength = 4,
        TargetExpectedToExist = false,
        MoveSourcePath = RelativePath.Parse(source),
        MoveSourceIsDirectory = isDirectory,
    };

    private static SyncPlanItem DirectoryMoveItem(string newRoot, string oldRoot) => new()
    {
        OperationId = "op-dir-move-0001",
        TaskId = "task-1",
        ScanEpochId = Guid.Parse("00000000-0000-0000-0000-000000000002"),
        Action = SyncAction.Move,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse(newRoot),
        MoveSourcePath = RelativePath.Parse(oldRoot),
        MoveSourceIsDirectory = true,
        TargetExpectedToExist = false,
        RenameCleanup = true,
    };

    private static SyncTask CreateTask(FakeEndpoint source, FakeEndpoint target) => new()
    {
        TaskId = "task-1",
        Name = "directory-move-test",
        EndpointA = source,
        EndpointB = target,
        Direction = SyncDirection.TwoWay,
    };

    private static async Task WritePlanAsync(string path, params SyncPlanItem[] items)
    {
        using var writer = new PlanWriter(path, new PlanHeader
        {
            PlanId = "directory-move-plan",
            TaskId = "task-1",
            ScanEpochId = items[0].ScanEpochId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        foreach (var item in items)
        {
            await writer.WriteAsync(item, CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
    }

    private static async Task<List<SyncPlanItem>> ReadAllAsync(string path)
    {
        using var reader = PlanReader.Open(path);
        var items = new List<SyncPlanItem>();

        await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
        {
            items.Add(item);
        }

        return items;
    }

    private static async Task AppendAsync(IStateStore journal, StateRecordType type, SyncPlanItem item)
    {
        var payload = new OperationJournalPayload
        {
            Action = item.Action.ToString(),
            OperationId = item.OperationId,
            Path = item.RelativePath.Value,
            ExpectedLength = item.ExpectedLength,
            TargetExpectedToExist = item.TargetExpectedToExist,
            MoveSourcePath = item.MoveSourcePath?.Value,
            MoveSourceIsDirectory = item.MoveSourceIsDirectory,
            Side = "b",
        };

        await journal.AppendAsync(type, item.TaskId, JsonSerializer.SerializeToUtf8Bytes(payload), CancellationToken.None);
    }

    private static string NewPlanPath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-dir-move-{Guid.NewGuid():N}.plan");

    private static void CleanPlan(string path)
    {
        foreach (var candidate in new[]
        {
            path,
            path + ".tmp",
            path + ".rewrite",
            path + ".rewrite.tmp",
            path + ".base-changes",
            path + ".base-changes.tmp",
        })
        {
            DeleteIfExists(candidate);
        }
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
