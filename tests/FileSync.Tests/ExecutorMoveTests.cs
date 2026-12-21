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
    public async Task 目标端旧文件内容变了_不搬()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint().AddFile("old.txt", "被改过的内容"u8.ToArray());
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
    public async Task 源端内容变了_不搬()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", "源端已改"u8.ToArray());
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
    public async Task 目标端旧路径已经不在_不搬_失败可重扫()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("new.txt", Content);
        var target = new FakeEndpoint();
        var journal = new InMemoryStateStore();

        try
        {
            await WritePlanAsync(planPath, MoveItem("new.txt", "old.txt"));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);

            // 旧路径不在 = 「文件已经被别人处理了」→ 可重扫（不是硬失败）。
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(1, summary.SkippedCount);
        }
        finally
        {
            DeletePlanFiles(planPath);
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
