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
using FileSync.Engine.State;

namespace FileSync.Tests;

/// <summary>
/// 改名就地搬移的**执行层**（详案 §5.4）。
///
/// 这一层负责「复核 → 搬 → 复核」；任何一条复核不过就不搬（绝不半搬）。
/// </summary>
public sealed class ExecutorMoveTests
{
    private static readonly byte[] Content = "hello rename"u8.ToArray();

    [Fact]
    public async Task 搬移成功_旧路径没了新路径内容对_回收区零条_基线有新条目和旧墓碑()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        var journal = new InMemoryStateStore();
        var item = MoveItem("new.txt", "old.txt");

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);

            // 目标端：旧路径没了，新路径在，内容不变。
            Assert.False(target.FileExists("old.txt"));
            Assert.True(target.FileExists("new.txt"));
            Assert.Equal(Content, target.ReadFile("new.txt"));

            // 搬移不进回收区（内容没被删，只是改了名）。
            Assert.Equal(0, target.RecycleCount);

            // 基线：新路径一条新条目 + 旧路径一条墓碑。
            var entries = new List<ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            Assert.Equal(2, entries.Count);

            var newEntry = entries.Single(entry => entry.Path.Value == "new.txt");
            Assert.False(newEntry.IsTombstone);
            Assert.Equal(DigestOf(Content), newEntry.FullHash);

            var oldEntry = entries.Single(entry => entry.Path.Value == "old.txt");
            Assert.True(oldEntry.IsTombstone);

            // journal：意图 → 完成 → 墓碑 → 基线。
            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationCompleted,
                    StateRecordType.TombstoneRecorded,
                    StateRecordType.OperationBaselineUpdated,
                },
                journal.Records.Select(record => record.Type));

            // 墓碑记录讲的是**旧路径**。
            var tombstonePayload = JsonSerializer.Deserialize<OperationJournalPayload>(journal.Records[2].Payload.Span);
            Assert.NotNull(tombstonePayload);
            Assert.Equal("old.txt", tombstonePayload.Path);
            Assert.Equal("old.txt", tombstonePayload.MoveSourcePath);
        }
        finally
        {
            DeletePlanFiles(planPath);
            DeleteIfExists(basePath);
        }
    }

    [Fact]
    public async Task 目标端新路径已存在_不搬_旧路径原样保留()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", Content).AddFile("new.txt", "别人的文件"u8.ToArray());
        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);

            // 不得覆盖别人刚写的文件。
            Assert.Equal("别人的文件"u8.ToArray(), target.ReadFile("new.txt"));
            Assert.True(target.FileExists("old.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task 目标端旧文件内容变了_不搬_回退复制落地但旧文件拒绝删除()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", "被改过的内容"u8.ToArray());
        target.IsFlushReliable = true;
        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);

            // 回退：复制落地（新路径有内容），但旧文件被改过 → 删除被拒绝（旧文件留着）。
            // 这与今天的行为一致（复制项成功、删除项失败）。
            Assert.True(target.FileExists("new.txt"));
            Assert.True(target.FileExists("old.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task 源端长度变了_不搬()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", "源端已改内容变了"u8.ToArray());
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.True(target.FileExists("old.txt"));
            Assert.False(target.FileExists("new.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task 源端修改时间变了_不搬()
    {
        var planPath = NewPlanPath();
        var scannedAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var source = new FakeEndpoint().AddFile("new.txt", Content, scannedAt.AddMinutes(5));
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        var journal = new InMemoryStateStore();

        try
        {
            var item = MoveItem("new.txt", "old.txt") with { ExpectedSourceLastWriteTimeUtc = scannedAt };
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            // 扫完之后源端被改过（哪怕长度一样）→ 不搬，下一轮重做。
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.True(target.FileExists("old.txt"));
            Assert.False(target.FileExists("new.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task 源端文件身份变了_不搬()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        var journal = new InMemoryStateStore();

        try
        {
            // 计划里的身份与当前读到的身份不一致（文件被换掉了）。
            var item = MoveItem("new.txt", "old.txt") with { ExpectedSourceFileId = "身份-不是这一个" };
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.True(target.FileExists("old.txt"));
            Assert.False(target.FileExists("new.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task 源端内容变了但长度与修改时间都没变_仍然搬_基线写的是扫描时那份()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var scannedAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var source = new FakeEndpoint().AddFile("new.txt", Content, scannedAt);
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        var journal = new InMemoryStateStore();

        try
        {
            var item = MoveItem("new.txt", "old.txt") with { ExpectedSourceLastWriteTimeUtc = scannedAt };
            await WritePlanAsync(planPath, item);

            // 扫完之后源端被**就地**改了：长度一样、修改时间一样，只有内容变了。
            source.AddFile("new.txt", "HELLO RENAME"u8.ToArray(), scannedAt);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            // 源端只做**元数据级**复核（长度 + 修改时间 + 身份）→ 内容变了拦不住 → 仍然搬。
            // 这是本特性刻意接受的语义：搬移不销毁源端那份，基线也仍然写着「目标端持有扫描时那份」，
            // 下一轮扫描会算出源端的新摘要 → 三方判定把新内容同步过去 → 收敛（不丢数据）。
            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(target.FileExists("new.txt"));
            Assert.False(target.FileExists("old.txt"));

            // 基线记的是**扫描时**那份内容的摘要（= 目标端新路径实际持有的内容）。
            var entries = new List<ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var newEntry = entries.Single(entry => entry.Path.Value == "new.txt");
            Assert.Equal(DigestOf(Content), newEntry.FullHash);
        }
        finally
        {
            DeletePlanFiles(planPath);
            DeleteIfExists(basePath);
        }
    }

    [Fact]
    public async Task 目标端旧路径已经不在_回退成复制_旧路径只落墓碑()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint();
        target.IsFlushReliable = true;
        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            // 旧路径已经不在 = 「删除结论已成立」→ 回退后复制成功、旧路径只落墓碑。
            // 这与今天的行为一致（删除项遇到「目标已不在」也算成功）。
            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(target.FileExists("new.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task 搬移失败_回退成复制加永久删_审计先行_结果与今天的行为一致()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        target.IsFlushReliable = true;

        // 只让「旧路径 → 新路径」这一次搬移失败（提交阶段的临时文件改名不受影响）。
        target.MoveFailure = (from, to) => from.Value == "old.txt" && to.Value == "new.txt";

        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            // 回退后整件事仍然**成功**（= 今天的行为）。
            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);

            // 新路径靠复制得到，旧路径被永久删掉。
            Assert.True(target.FileExists("new.txt"));
            Assert.Equal(Content, target.ReadFile("new.txt"));
            Assert.False(target.FileExists("old.txt"));

            // 旧路径是**永久删除**（不进回收区），但必须有审计记录。
            Assert.Equal(0, target.RecycleCount);
            Assert.Contains(StateRecordType.PermanentDeleteRecorded, journal.Types);

            // 基线：新条目 + 旧墓碑。
            var entries = new List<ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            Assert.Equal(2, entries.Count);
            Assert.False(entries.Single(entry => entry.Path.Value == "new.txt").IsTombstone);
            Assert.True(entries.Single(entry => entry.Path.Value == "old.txt").IsTombstone);
        }
        finally
        {
            DeletePlanFiles(planPath);
            DeleteIfExists(basePath);
        }
    }

    [Theory]
    [InlineData(EndpointErrorKind.PermanentIo)]
    [InlineData(EndpointErrorKind.UnsupportedCapability)]
    [InlineData(EndpointErrorKind.AccessDenied)]
    public async Task 搬移失败且错误分类是硬失败_照样回退成复制加永久删(EndpointErrorKind kind)
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", Content);
        target.IsFlushReliable = true;
        target.MoveFailureKind = kind;
        target.MoveFailure = (from, to) => from.Value == "old.txt" && to.Value == "new.txt";

        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            // 跨卷 / 不支持 / 权限不足 —— 分类不同，但回退的结论必须一样：
            // 退回今天的「复制 + 永久删」，整件事仍然成功。
            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);

            Assert.True(target.FileExists("new.txt"));
            Assert.False(target.FileExists("old.txt"));
            Assert.Equal(0, target.RecycleCount);
            Assert.Contains(StateRecordType.PermanentDeleteRecorded, journal.Types);
        }
        finally
        {
            DeletePlanFiles(planPath);
            DeleteIfExists(basePath);
        }
    }

    // ---------------------------------------------------------------- 辅助

    private static SyncPlanItem MoveItem(string newPath, string oldPath) => new()
    {
        OperationId = "op-move-0001",
        TaskId = "task-1",
        ScanEpochId = Guid.NewGuid(),
        Action = SyncAction.Move,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse(newPath),
        MoveSourcePath = RelativePath.Parse(oldPath),
        ExpectedSourceFingerprint = new ContentFingerprint
        {
            Kind = FingerprintKind.Full,
            Value = DigestOf(Content),
            Length = Content.Length,
        },
        ExpectedTargetFingerprint = new ContentFingerprint
        {
            Kind = FingerprintKind.Full,
            Value = DigestOf(Content),
            Length = Content.Length,
        },
        ExpectedLength = Content.Length,
        TargetExpectedToExist = false,
        RenameCleanup = true,
    };

    private static string DigestOf(byte[] content) => ContentDigest.OfStream(new MemoryStream(content));

    private static SyncTask CreateTask(FakeEndpoint source, FakeEndpoint target) => new()
    {
        TaskId = "task-1",
        Name = "executor-move-test",
        EndpointA = source,
        EndpointB = target,
        Direction = SyncDirection.TwoWay,
    };

    private static async Task WritePlanAsync(string path, SyncPlanItem item)
    {
        using var writer = new PlanWriter(path, new PlanHeader
        {
            PlanId = "executor-move-plan",
            TaskId = "task-1",
            ScanEpochId = item.ScanEpochId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        await writer.WriteAsync(item, CancellationToken.None);
        await writer.CompleteAsync(CancellationToken.None);
    }

    private static string NewPlanPath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-move-exec-{Guid.NewGuid():N}.plan");

    private static void DeletePlanFiles(string path)
    {
        foreach (var candidate in new[] { path, path + ".tmp", path + ".base-changes", path + ".base-changes.tmp" })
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
