using System.Security.Cryptography;
using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.State;
using FileSync.Storage.Recycle;

namespace FileSync.Tests;

public sealed class ExecutorTests
{
    [Fact]
    public async Task ExecuteCreateDirectory_JournalsCreationAndAdvancesDirectoryBase()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddDirectory("empty/nested");
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-create-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty/nested"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);
            Assert.Equal(EntryKind.Directory, (await target.GetMetadataAsync(item.RelativePath, CancellationToken.None))?.Kind);
            Assert.Equal(
                new[] {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationCompleted,
                    StateRecordType.OperationBaselineUpdated,
                },
                journal.Records.Select(record => record.Type));

            var preparedPayload = JsonSerializer.Deserialize<OperationJournalPayload>(
                journal.Records[0].Payload.Span);
            Assert.NotNull(preparedPayload);
            Assert.Equal(item.OperationId, preparedPayload.OperationId);
            Assert.Equal(item.RelativePath.Value, preparedPayload.Path);
            Assert.Equal("b", preparedPayload.Side);

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var baseline = Assert.Single(entries);
            Assert.Equal(EntryKind.Directory, baseline.Kind);
            Assert.Null(baseline.FullHash);
            Assert.Equal(0, baseline.Length);
            Assert.Equal(item.OperationId, baseline.LastOperationId);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteAdoptBase_RecordsDirectoryWithoutInventingFingerprint()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var endpointA = new FakeEndpoint().AddDirectory("empty");
        var endpointB = new FakeEndpoint().AddDirectory("empty");
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-adopt-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.AdoptBase,
            Direction = PlanDirection.None,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(endpointA, endpointB), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.True(summary.BaseAdvanced);

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var baseline = Assert.Single(entries);
            Assert.Equal(EntryKind.Directory, baseline.Kind);
            Assert.Equal(0, baseline.Length);
            Assert.Null(baseline.FullHash);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_IsIdempotentWhenTargetAlreadyExistsAsDirectory()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint().AddDirectory("empty");
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-idempotent-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(
                new[] {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationCompleted,
                    StateRecordType.OperationBaselineUpdated,
                },
                journal.Records.Select(record => record.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_DoesNotCreateWhenPreparedJournalAppendFails()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore
        {
            FailOnAppendType = StateRecordType.OperationPrepared,
        };
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-no-prepared-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.False(summary.BaseAdvanced);
            Assert.Null(await target.GetMetadataAsync(item.RelativePath, CancellationToken.None));
            Assert.Empty(journal.Records);
            Assert.False(File.Exists(basePath));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_WhenBaselineJournalAppendFails_DoesNotAdvanceBase()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore
        {
            FailOnAppendType = StateRecordType.OperationBaselineUpdated,
        };
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-no-baseline-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.False(summary.BaseAdvanced);
            Assert.Equal(EntryKind.Directory, (await target.GetMetadataAsync(item.RelativePath, CancellationToken.None))?.Kind);
            Assert.Equal(
                new[] { StateRecordType.OperationPrepared, StateRecordType.OperationCompleted },
                journal.Records.Select(record => record.Type));
            Assert.False(File.Exists(basePath));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_WhenCompletionJournalAppendFails_LeavesPreparedRecordForRecovery()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore
        {
            FailOnAppendType = StateRecordType.OperationCompleted,
        };
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-interrupted-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.False(summary.BaseAdvanced);
            Assert.Equal(EntryKind.Directory, (await target.GetMetadataAsync(item.RelativePath, CancellationToken.None))?.Kind);
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(record => record.Type));

            var preparedPayload = System.Text.Json.JsonSerializer.Deserialize<OperationJournalPayload>(
                Assert.Single(journal.Records).Payload.Span);
            Assert.NotNull(preparedPayload);
            Assert.Equal(item.OperationId, preparedPayload.OperationId);
            Assert.Equal(item.RelativePath.Value, preparedPayload.Path);
            Assert.False(File.Exists(basePath));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_RejectsFileAtTargetPath()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddDirectory("node");
        var target = new FakeEndpoint().AddFile("node", "do not overwrite"u8.ToArray());
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-conflict-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("node"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal("do not overwrite"u8.ToArray(), target.ReadFile("node"));
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(record => record.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_IsIdempotentAcrossRepeatedPlanExecutions()
    {
        // 重复执行同一个计划不得报错：目录已存在时只复核、不重建，基线保持单一目录条目。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint().AddDirectory("empty/nested");
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-idempotent-run-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty/nested"),
        };

        try
        {
            await WritePlanAsync(planPath, item);
            var executor = new Executor(new ExecutionOptions());

            var first = await executor.ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);
            var second = await executor.ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, first.SucceededCount);
            Assert.Equal(0, first.FailedCount);
            Assert.Equal(1, second.SucceededCount);
            Assert.Equal(0, second.FailedCount);
            Assert.True(second.BaseAdvanced);

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var baseline = Assert.Single(entries);
            Assert.Equal(EntryKind.Directory, baseline.Kind);
            Assert.Null(baseline.FullHash);
            Assert.Equal(0, baseline.Length);

            // 两次执行都走了完整的目录事务顺序。
            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationCompleted,
                    StateRecordType.OperationBaselineUpdated,
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationCompleted,
                    StateRecordType.OperationBaselineUpdated,
                },
                journal.Records.Select(record => record.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_JournalPayloadCarriesTheAction()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddDirectory("empty");
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-action-payload-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            var preparedPayload = JsonSerializer.Deserialize<OperationJournalPayload>(journal.Records[0].Payload.Span);
            Assert.NotNull(preparedPayload);
            Assert.Equal("CreateDirectory", preparedPayload.Action);
            Assert.Equal(item.OperationId, preparedPayload.OperationId);
            Assert.Equal("empty", preparedPayload.Path);
            Assert.Equal("b", preparedPayload.Side);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCreateDirectory_RejectsSourceThatBecameAFile()
    {
        var planPath = NewPlanPath();
        var source = new FakeEndpoint().AddFile("empty", "not a directory"u8.ToArray());
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-source-type-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(new[] { "empty" }, summary.FailedPaths);
            Assert.Null(await target.GetMetadataAsync(item.RelativePath, CancellationToken.None));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_RejectsDirectoryAtTargetPathWithoutTouchingIt()
    {
        // 目标路径已被目录占用（类型冲突）：不得覆盖成文件，不得递归破坏目录。
        var planPath = NewPlanPath();
        var content = "incoming file"u8.ToArray();
        var source = new FakeEndpoint().AddFile("node", content);
        var target = new FakeEndpoint().AddDirectory("node");
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-executor-type-conflict-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.Copy,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("node"),
            ExpectedSourceFingerprint = Fingerprint(content),
            ExpectedLength = content.Length,
            TargetExpectedToExist = false,
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.Null(target.ReadFile("node"));

            var metadata = await target.GetMetadataAsync(item.RelativePath, CancellationToken.None);
            Assert.NotNull(metadata);
            Assert.Equal(EntryKind.Directory, metadata!.Kind);

            // 不得产生任何临时文件残留。
            Assert.False(target.FileExists(TemporaryFileNaming.CreatePath(item.RelativePath, item.OperationId).Value));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_RecyclesEmptyDirectoryWithDedicatedJournalStates()
    {
        // 仅空目录：建占位 → 非递归删源 → 记状态 → 墓碑。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var target = new FakeEndpoint().AddDirectory("empty/nested");
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-recycle-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty/nested"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-dir-recycle-0001", "nested"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);

            // 源目录已消失，回收区里有本次操作的占位目录。
            Assert.Null(await target.GetMetadataAsync(item.RelativePath, CancellationToken.None));
            Assert.True(target.RecycleIsDirectory(item.RecyclePath!.Value));

            // 目录删除使用独立 journal 状态。
            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationRecyclePlaceholderCreated,
                    StateRecordType.OperationSourceRemoved,
                    StateRecordType.OperationCompleted,
                    StateRecordType.TombstoneRecorded,
                },
                journal.Records.Select(x => x.Type));

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var tombstone = Assert.Single(entries);
            Assert.True(tombstone.IsTombstone);
            Assert.Equal(EntryKind.Directory, tombstone.Kind);
            Assert.Null(tombstone.FullHash);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_RefusesNonEmptyDirectoryWithoutTouchingContents()
    {
        // 非空目录（含未知/冲突子项）一律拒绝：不得移动、不得删除其内容。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var target = new FakeEndpoint()
            .AddDirectory("node")
            .AddFile("node/keep.txt", "keep content"u8.ToArray());
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-nonempty-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("node"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-dir-nonempty-0001", "node"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.False(summary.BaseAdvanced);

            // 内容原封不动，回收区里什么都没有。
            Assert.Equal("keep content"u8.ToArray(), target.ReadFile("node/keep.txt"));
            Assert.Equal(0, target.RecycleCount);

            // 不得出现“已删除源目录”的记录。
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.OperationSourceRemoved);
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.TombstoneRecorded);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_CleansUpPlaceholderWhenSourceRemovalFails()
    {
        // 源目录移除失败：只清理本操作创建的空占位，不得留下垃圾，也不得动源目录。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint { DeleteEmptyDirectoryFailure = new EndpointException(EndpointErrorKind.PermanentIo, "端点拒绝删除") }
            .AddDirectory("empty");
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-cleanup-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-dir-cleanup-0001", "empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);

            // 源目录还在，占位已被清理。
            Assert.Equal(EntryKind.Directory, (await target.GetMetadataAsync(item.RelativePath, CancellationToken.None))?.Kind);
            Assert.False(target.RecycleExists(item.RecyclePath!.Value));
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.OperationSourceRemoved);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_RejectsFileAtTargetPath()
    {
        // 同路径是文件时不得当成目录删除。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint().AddFile("node", "not a directory"u8.ToArray());
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-type-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("node"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-dir-type-0001", "node"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal("not a directory"u8.ToArray(), target.ReadFile("node"));
            Assert.Equal(0, target.RecycleCount);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDelete_OrdersFilesBeforeDirectoriesAndChildrenBeforeParents()
    {
        // 删除序：文件先回收 → 子目录 → 父目录。
        // 基线合并要求路径序，因此执行序与基线序不一致时由外部排序补齐。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var content = "inside the directory"u8.ToArray();
        var target = new FakeEndpoint()
            .AddFile("d/f.txt", content)
            .AddDirectory("d/s");

        var journal = new RecordingStateStore();
        var fileDelete = new SyncPlanItem
        {
            OperationId = "op-order-file-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("d/f.txt"),
            ExpectedTargetFingerprint = Fingerprint(content),
            ExpectedLength = content.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-order-file-0001", "f.txt"),
        };
        var childDelete = new SyncPlanItem
        {
            OperationId = "op-order-child-0002",
            TaskId = "task-1",
            ScanEpochId = fileDelete.ScanEpochId,
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("d/s"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-order-child-0002", "s"),
        };
        var parentDelete = new SyncPlanItem
        {
            OperationId = "op-order-parent-0003",
            TaskId = "task-1",
            ScanEpochId = fileDelete.ScanEpochId,
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("d"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-order-parent-0003", "d"),
        };

        try
        {
            await WritePlanAsync(planPath, [fileDelete, childDelete, parentDelete]);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(3, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);

            // 全部删除：文件、子目录、父目录都不在了。
            Assert.Null(await target.GetMetadataAsync(RelativePath.Parse("d/f.txt"), CancellationToken.None));
            Assert.Null(await target.GetMetadataAsync(RelativePath.Parse("d/s"), CancellationToken.None));
            Assert.Null(await target.GetMetadataAsync(RelativePath.Parse("d"), CancellationToken.None));

            // 执行序：文件 → 子目录 → 父目录。
            var completedPaths = journal.Records
                .Where(x => x.Type == StateRecordType.OperationCompleted)
                .Select(x => JsonSerializer.Deserialize<OperationJournalPayload>(x.Payload.Span)!.Path)
                .ToArray();
            Assert.Equal(new[] { "d/f.txt", "d/s", "d" }, completedPaths);

            // 基线：三条墓碑，按路径序落盘。
            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            Assert.Equal(new[] { "d", "d/f.txt", "d/s" }, entries.Select(x => x.Path.Value));
            Assert.All(entries, entry => Assert.True(entry.IsTombstone));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDeletePermanent_RemovesFileWithoutRecycleAndKeepsAudit()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint();
        var target = new FakeEndpoint().AddFile("gone.txt", "payload"u8.ToArray());
        var journal = new RecordingStateStore();

        var item = new SyncPlanItem
        {
            OperationId = "op-perm-delete-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeletePermanent,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("gone.txt"),
            ExpectedTargetFingerprint = Fingerprint("payload"u8.ToArray()),
            ExpectedLength = "payload".Length,
            TargetExpectedToExist = true,
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Null(await target.GetMetadataAsync(item.RelativePath, CancellationToken.None));

            // 关键：不进回收区（永久删除没有回收对象）。
            Assert.Null(target.LastRecyclePath);

            // 审计记录必须存在，且在删除之前写入。
            var auditIndex = journal.Records.FindIndex(r => r.Type == StateRecordType.PermanentDeleteRecorded);
            var completedIndex = journal.Records.FindIndex(r => r.Type == StateRecordType.OperationCompleted);
            Assert.True(auditIndex >= 0, "永久删除没有落审计记录。");
            Assert.True(auditIndex < completedIndex, "审计记录必须写在删除完成之前。");

            var audit = JsonSerializer.Deserialize<PermanentDeleteAuditView>(journal.Records[auditIndex].Payload.Span);
            Assert.NotNull(audit);
            Assert.Equal("gone.txt", audit.Path);
            Assert.Equal("b", audit.Side);
            Assert.Equal("op-perm-delete-0001", audit.OperationId);
            Assert.Equal("payload".Length, audit.Length);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectoryPermanent_RefusesNonEmptyDirectory()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint();
        var target = new FakeEndpoint()
            .AddDirectory("keep")
            .AddFile("keep/child.txt", "x"u8.ToArray());

        var item = new SyncPlanItem
        {
            OperationId = "op-perm-dir-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectoryPermanent,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("keep"),
            TargetExpectedToExist = true,
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, new RecordingStateStore(),
                new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.NotNull(await target.GetMetadataAsync(RelativePath.Parse("keep"), CancellationToken.None));
            Assert.NotNull(await target.GetMetadataAsync(RelativePath.Parse("keep/child.txt"), CancellationToken.None));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteRefusesPlanWhenDeleteCountExceedsAbsoluteThreshold()
    {
        // FR-05：删除条目数超绝对阈值 → 整个计划拒绝执行，什么都不许动。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint()
            .AddFile("a.txt", "a"u8.ToArray())
            .AddFile("b.txt", "b"u8.ToArray())
            .AddFile("c.txt", "c"u8.ToArray());

        var journal = new RecordingStateStore();
        var items = new[] { "a.txt", "b.txt", "c.txt" }
            .Select((name, index) => new SyncPlanItem
            {
                OperationId = $"op-fuse-abs-{index:D4}",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                Action = SyncAction.DeleteToRecycle,
                Direction = PlanDirection.ToB,
                RelativePath = RelativePath.Parse(name),
                ExpectedTargetFingerprint = Fingerprint(name switch
                {
                    "a.txt" => "a"u8.ToArray(),
                    "b.txt" => "b"u8.ToArray(),
                    _ => "c"u8.ToArray(),
                }),
                ExpectedLength = 1,
                TargetExpectedToExist = true,
                RecyclePath = RecyclePath.ForOperation(PlanTimestamp, $"op-fuse-abs-{index:D4}", name),
            })
            .ToArray();

        try
        {
            await WritePlanAsync(planPath, items);

            var summary = await new Executor(new ExecutionOptions { MaxDeleteItems = 2 })
                .ExecuteAsync(CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.True(summary.RequiresConfirmation);
            Assert.NotNull(summary.RefusalReason);
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(3, summary.TotalCount);

            // 一个文件都不能动。
            Assert.True(target.FileExists("a.txt"));
            Assert.True(target.FileExists("b.txt"));
            Assert.True(target.FileExists("c.txt"));
            Assert.Empty(journal.Records);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteRefusesPlanWhenDeleteRatioExceedsThreshold()
    {
        // FR-05：删除比例超阈值 → 拒绝执行并要求确认。
        var planPath = NewPlanPath();
        var source = new FakeEndpoint()
            .AddFile("x.txt", "x"u8.ToArray())
            .AddFile("y.txt", "y"u8.ToArray());
        var target = new FakeEndpoint()
            .AddFile("del-1.txt", "1"u8.ToArray())
            .AddFile("del-2.txt", "2"u8.ToArray());

        var journal = new RecordingStateStore();
        var epoch = Guid.NewGuid();
        var deletes = new[] { "del-1.txt", "del-2.txt" }
            .Select((name, index) => new SyncPlanItem
            {
                OperationId = $"op-fuse-ratio-{index:D4}",
                TaskId = "task-1",
                ScanEpochId = epoch,
                Action = SyncAction.DeleteToRecycle,
                Direction = PlanDirection.ToB,
                RelativePath = RelativePath.Parse(name),
                ExpectedTargetFingerprint = Fingerprint(index == 0 ? "1"u8.ToArray() : "2"u8.ToArray()),
                ExpectedLength = 1,
                TargetExpectedToExist = true,
                RecyclePath = RecyclePath.ForOperation(PlanTimestamp, $"op-fuse-ratio-{index:D4}", name),
            })
            .ToArray();

        var copies = new[] { "x.txt", "y.txt" }
            .Select((name, index) => new SyncPlanItem
            {
                OperationId = $"op-fuse-copy-{index:D4}",
                TaskId = "task-1",
                ScanEpochId = epoch,
                Action = SyncAction.Copy,
                Direction = PlanDirection.ToB,
                RelativePath = RelativePath.Parse(name),
                ExpectedSourceFingerprint = Fingerprint(index == 0 ? "x"u8.ToArray() : "y"u8.ToArray()),
                ExpectedLength = 1,
                TargetExpectedToExist = false,
            })
            .ToArray();

        try
        {
            await WritePlanAsync(planPath, [.. deletes, .. copies]);

            var options = new ExecutionOptions
            {
                MaxDeleteRatio = 0.3,
                MinDeleteItemsForRatio = 2,
            };

            var summary = await new Executor(options)
                .ExecuteAsync(CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.True(summary.RequiresConfirmation);
            Assert.Contains("比例", summary.RefusalReason!, StringComparison.Ordinal);
            Assert.Equal(0, summary.SucceededCount);

            // 删除与复制都不得发生。
            Assert.True(target.FileExists("del-1.txt"));
            Assert.True(target.FileExists("del-2.txt"));
            Assert.False(target.FileExists("x.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteProceedsWhenDeleteFuseIsConfirmedByUser()
    {
        // 用户确认后熔断解除，计划正常执行。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint().AddFile("a.txt", "a"u8.ToArray());
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-fuse-confirmed-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("a.txt"),
            ExpectedTargetFingerprint = Fingerprint("a"u8.ToArray()),
            ExpectedLength = 1,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-fuse-confirmed-0001", "a.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions { MaxDeleteItems = 0, DeleteFuseConfirmed = true })
                .ExecuteAsync(CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.False(summary.RequiresConfirmation);
            Assert.Equal(1, summary.SucceededCount);
            Assert.False(target.FileExists("a.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteAllowsSmallDeletePlansDespiteHundredPercentRatio()
    {
        // 删 1 个文件也是 100%，小规模删除不应被比例熔断拦住。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint().AddFile("a.txt", "a"u8.ToArray());
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-fuse-small-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("a.txt"),
            ExpectedTargetFingerprint = Fingerprint("a"u8.ToArray()),
            ExpectedLength = 1,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-fuse-small-0001", "a.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions { MaxDeleteRatio = 0.3 })
                .ExecuteAsync(CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.False(summary.RequiresConfirmation);
            Assert.Equal(1, summary.SucceededCount);
            Assert.False(target.FileExists("a.txt"));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_WhenJournalFailsAfterSourceRemoval_LeavesRecoverableState()
    {
        // 崩溃窗口：源目录已删，但 SourceRemoved 记录没写成。
        // 恢复器（T1.6）可凭“源目录已不存在 + 占位目录存在”判定操作已完成。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint().AddDirectory("empty");
        var journal = new RecordingStateStore
        {
            FailOnAppendType = StateRecordType.OperationSourceRemoved,
        };
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-crash-src-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-dir-crash-src-0001", "empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);

            // 源目录已不存在，占位目录还在（回收证据）。
            Assert.Null(await target.GetMetadataAsync(item.RelativePath, CancellationToken.None));
            Assert.True(target.RecycleIsDirectory(item.RecyclePath!.Value));

            // journal 前缀：Prepared + 占位记录；没有 SourceRemoved / Completed。
            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationRecyclePlaceholderCreated,
                },
                journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_WhenJournalFailsAfterCompletion_LeavesRecoverableState()
    {
        // 崩溃窗口：源目录已删、SourceRemoved 已记，但 Completed 没写成。
        // 恢复器只需补记 Completed 与目录墓碑。
        var planPath = NewPlanPath();
        var target = new FakeEndpoint().AddDirectory("empty");
        var journal = new RecordingStateStore
        {
            FailOnAppendType = StateRecordType.OperationCompleted,
        };
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-crash-done-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-dir-crash-done-0001", "empty"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Null(await target.GetMetadataAsync(item.RelativePath, CancellationToken.None));
            Assert.True(target.RecycleIsDirectory(item.RecyclePath!.Value));

            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationRecyclePlaceholderCreated,
                    StateRecordType.OperationSourceRemoved,
                },
                journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task CleanupRecycleArea_DeletesUnreferencedEntriesAndKeepsInFlightOnes()
    {
        // 保留策略：已超期且无 Operation 引用的条目可删；仍在途的条目一律保留，并写审计记录。
        var planPath = NewPlanPath();
        var now = DateTimeOffset.UtcNow;
        var endpoint = new FakeEndpoint()
            .AddRecycleEntry("op-live", "live.txt", new byte[10], now.AddDays(-100))
            .AddRecycleEntry("op-dead", "dead.txt", new byte[10], now.AddDays(-100));

        var journal = new RecordingStateStore();
        var liveItem = new SyncPlanItem
        {
            OperationId = "op-live",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("live.txt"),
        };

        try
        {
            // 模拟一次已准备但未完成的删除：它的回收条目不得被清理。
            await journal.AppendAsync(
                StateRecordType.OperationPrepared,
                "task-1",
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new OperationJournalPayload { OperationId = liveItem.OperationId, Path = liveItem.RelativePath.Value }),
                CancellationToken.None);

            var reports = await new Executor(new ExecutionOptions { RecycleCleanupA = new RecycleCleanupPolicy { RetentionDays = 30 } })
                .CleanupRecycleAreaAsync(
                    CreateTask(endpoint, new FakeEndpoint()),
                    journal,
                    CancellationToken.None);

            // 两个端点各出一份报告；只有装了条目的那个有动作。
            Assert.Equal(2, reports.Count);
            var report = reports.Single(x => x.DeletedCount > 0);
            Assert.Equal(1, report.DeletedCount);
            Assert.Equal(1, report.SkippedReferencedCount);

            Assert.True(endpoint.RecycleExists(RecyclePath.ForOperation(now.AddDays(-100), "op-live", "live.txt")));
            Assert.False(endpoint.RecycleExists(RecyclePath.ForOperation(now.AddDays(-100), "op-dead", "dead.txt")));

            // 删除动作必须可审计。
            var purged = journal.Records.Where(x => x.Type == StateRecordType.RecycleEntryPurged).ToArray();
            Assert.Single(purged);
            Assert.Contains("op-dead", System.Text.Encoding.UTF8.GetString(purged[0].Payload.Span), StringComparison.Ordinal);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDeleteDirectory_RefusesWhenEndpointCannotGuaranteeEmptyDirectorySemantics()
    {
        // 端点不具备“仅空目录”语义时必须拒绝自动删除目录，不得用递归删除降级。
        var planPath = NewPlanPath();
        var source = new FakeEndpoint();
        var target = new FakeEndpoint().AddDirectory("empty");
        target.Descriptor = target.Descriptor with
        {
            Capabilities = target.Descriptor.Capabilities & ~EndpointCapabilities.EmptyDirectoryRecycle,
        };

        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-delete-no-cap-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
            TargetExpectedToExist = true,
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);

            // 目录必须还在，且不得产生任何 journal 记录。
            Assert.Equal(EntryKind.Directory, (await target.GetMetadataAsync(item.RelativePath, CancellationToken.None))?.Kind);
            Assert.Empty(journal.Records);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteRemoveDirectoryBase_WritesDirectoryTombstoneWithoutTouchingEndpoint()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var source = new FakeEndpoint();
        var target = new FakeEndpoint();
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-dir-base-remove-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.RemoveDirectoryBase,
            Direction = PlanDirection.None,
            RelativePath = RelativePath.Parse("gone"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);
            Assert.Equal(new[] { StateRecordType.TombstoneRecorded }, journal.Records.Select(x => x.Type));

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var tombstone = Assert.Single(entries);
            Assert.Equal(EntryKind.Directory, tombstone.Kind);
            Assert.True(tombstone.IsTombstone);
            Assert.Equal(0, tombstone.Length);
            Assert.Null(tombstone.FullHash);
            Assert.Equal(item.OperationId, tombstone.LastOperationId);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCopy_WritesJournalInTransactionOrderAndCommitsVerifiedContent()
    {
        var planPath = NewPlanPath();
        var content = "FileSync transaction test"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", content);
        var target = new FakeEndpoint { IsFlushReliable = true };
        var journal = new RecordingStateStore();
        var item = CopyItem(content, targetExpectedToExist: false);

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.TotalCount);
            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(content, target.ReadFile("docs/readme.txt"));
            Assert.False(File.Exists(planPath + ".base-changes"));

            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationTempCreated,
                    StateRecordType.OperationCopying,
                    StateRecordType.OperationTempFlushed,
                    StateRecordType.OperationVerified,
                    StateRecordType.OperationCommitIntent,
                    StateRecordType.OperationTargetCommitted,
                    StateRecordType.OperationCompleted,
                    StateRecordType.OperationBaselineUpdated,
                },
                journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_AdvancesBaseOnlyAfterVerifiedTargetCommit()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var content = "verified baseline content"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", content);
        var target = new FakeEndpoint { IsFlushReliable = true };
        var journal = new RecordingStateStore();
        var baseStore = new BaseStore(basePath);

        try
        {
            await WritePlanAsync(planPath, CopyItem(content, targetExpectedToExist: false));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, baseStore, CancellationToken.None);

            Assert.True(summary.BaseAdvanced);
            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in baseStore.ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var baseline = Assert.Single(entries);
            Assert.Equal("docs/readme.txt", baseline.Path.Value);
            Assert.Equal(content.Length, baseline.Length);
            Assert.Equal(Fingerprint(content).Value, baseline.FullHash);
            Assert.Equal("op-executor-test-0001", baseline.LastOperationId);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteCopy_RejectsTargetWhoseContentChangedAfterPlanning()
    {
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var baseStore = new BaseStore(basePath);
        var sourceContent = "new content"u8.ToArray();
        var plannedTargetContent = "old content"u8.ToArray();
        var externallyChangedContent = "bad content"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", sourceContent);
        var target = new FakeEndpoint { IsFlushReliable = true }
            .AddFile("docs/readme.txt", externallyChangedContent);
        var journal = new RecordingStateStore();
        var item = CopyItem(sourceContent, targetExpectedToExist: true) with
        {
            ExpectedTargetFingerprint = Fingerprint(plannedTargetContent),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, baseStore, CancellationToken.None);

            Assert.Equal(1, summary.TotalCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.False(summary.BaseAdvanced);
            Assert.False(File.Exists(basePath));
            Assert.Equal(externallyChangedContent, target.ReadFile("docs/readme.txt"));
            Assert.Null(target.LastRecyclePath);
            Assert.False(File.Exists(planPath + ".base-changes"));
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDelete_MovesToRecycleThenJournalsRecycledThenTombstones()
    {
        // 协议：入回收区 → journal 记 Recycled → 正式路径消失 → 墓碑。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var content = "to be deleted"u8.ToArray();
        var target = new FakeEndpoint().AddFile("docs/readme.txt", content);
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-delete-recycle-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("docs/readme.txt"),
            ExpectedTargetFingerprint = Fingerprint(content),
            ExpectedLength = content.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-delete-recycle-0001", "readme.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);

            // 正式路径已消失，内容保留在回收区里。
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.Equal(content, target.ReadRecycleFile(item.RecyclePath!.Value));

            // journal 顺序：Prepared → Recycled → Completed → TombstoneRecorded。
            Assert.Equal(
                new[]
                {
                    StateRecordType.OperationPrepared,
                    StateRecordType.OperationRecycled,
                    StateRecordType.OperationCompleted,
                    StateRecordType.TombstoneRecorded,
                },
                journal.Records.Select(x => x.Type));

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            var tombstone = Assert.Single(entries);
            Assert.True(tombstone.IsTombstone);
            Assert.Equal("docs/readme.txt", tombstone.Path.Value);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDelete_FailsWhenRecycleAreaIsFull()
    {
        // 回收区满：删除必须失败，源文件必须原封不动，基线不得推进。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var content = "too large for the recycle area"u8.ToArray();
        var target = new FakeEndpoint { RecycleCapacityBytes = 4 }
            .AddFile("docs/readme.txt", content);
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-delete-full-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("docs/readme.txt"),
            ExpectedTargetFingerprint = Fingerprint(content),
            ExpectedLength = content.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-delete-full-0001", "readme.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.False(summary.BaseAdvanced);

            // 源文件仍在原处，回收区里什么都没有。
            Assert.Equal(content, target.ReadFile("docs/readme.txt"));
            Assert.Equal(0, target.RecycleCount);
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.OperationRecycled);
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.TombstoneRecorded);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDelete_FailsWhenRecycleMoveFails()
    {
        // 回收失败（权限/端点错误）：删除必须失败，源文件保持原状。
        var planPath = NewPlanPath();
        var content = "kept content"u8.ToArray();
        var target = new FakeEndpoint
        {
            RecycleFailure = new EndpointException(EndpointErrorKind.AccessDenied, "回收区无权限"),
        }.AddFile("docs/readme.txt", content);
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-delete-denied-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("docs/readme.txt"),
            ExpectedTargetFingerprint = Fingerprint(content),
            ExpectedLength = content.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-delete-denied-0001", "readme.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(content, target.ReadFile("docs/readme.txt"));
            Assert.Equal(0, target.RecycleCount);
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteDelete_WhenJournalFailsAfterRecycle_KeepsContentRecoverable()
    {
        // 回收之后、记 Recycled 之前崩溃：内容已在回收区，基线不得推进，
        // journal 保留正确前缀供 T1.6 恢复器判定。
        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var content = "recoverable content"u8.ToArray();
        var target = new FakeEndpoint().AddFile("docs/readme.txt", content);
        var journal = new RecordingStateStore
        {
            FailOnAppendType = StateRecordType.OperationRecycled,
        };
        var item = new SyncPlanItem
        {
            OperationId = "op-delete-crash-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("docs/readme.txt"),
            ExpectedTargetFingerprint = Fingerprint(content),
            ExpectedLength = content.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-delete-crash-0001", "readme.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.False(summary.BaseAdvanced);

            // 内容在回收区里（可恢复），正式路径已空。
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.Equal(content, target.ReadRecycleFile(item.RecyclePath!.Value));

            // journal 前缀：只有 Prepared，供恢复器判断“已开始但未确认”。
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(x => x.Type));

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            Assert.Empty(entries);
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteDelete_RejectsTargetWhoseContentChangedAfterPlanning()
    {
        var planPath = NewPlanPath();
        var plannedContent = "planned content"u8.ToArray();
        var changedContent = "changed content"u8.ToArray();
        var target = new FakeEndpoint().AddFile("docs/readme.txt", changedContent);
        var journal = new RecordingStateStore();
        var item = new SyncPlanItem
        {
            OperationId = "op-delete-stale-0001",
            TaskId = "task-1",
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.DeleteToRecycle,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("docs/readme.txt"),
            ExpectedTargetFingerprint = Fingerprint(plannedContent),
            ExpectedTargetFileId = null,
            ExpectedLength = plannedContent.Length,
            TargetExpectedToExist = true,
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-executor-test-0001", "readme.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(new FakeEndpoint(), target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(changedContent, target.ReadFile("docs/readme.txt"));
            Assert.Null(target.LastRecyclePath);
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_ClassifiesUnavailableTargetAndDoesNotCreatePartialTarget()
    {
        var planPath = NewPlanPath();
        var content = "source content"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", content);
        var target = new FakeEndpoint
        {
            WriteFailure = new EndpointException(EndpointErrorKind.EndpointUnavailable, "NAS offline"),
        };
        var journal = new RecordingStateStore();

        try
        {
            await WritePlanAsync(planPath, CopyItem(content, targetExpectedToExist: false));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.Single(journal.Records);
            Assert.Equal(StateRecordType.OperationPrepared, journal.Records[0].Type);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_RestoresOldTargetWhenCommitMoveFails()
    {
        var planPath = NewPlanPath();
        var newContent = "new content"u8.ToArray();
        var oldContent = "old content"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", newContent);
        var target = new FakeEndpoint
        {
            IsFlushReliable = true,
            MoveFailure = (sourcePath, targetPath) =>
                sourcePath.Name.Contains(".filesync-tmp.", StringComparison.Ordinal)
                && targetPath.Value == "docs/readme.txt",
        }.AddFile("docs/readme.txt", oldContent);
        var journal = new RecordingStateStore();
        var item = CopyItem(newContent, targetExpectedToExist: true) with
        {
            ExpectedTargetFingerprint = Fingerprint(oldContent),
            RecyclePath = RecyclePath.ForOperation(PlanTimestamp, "op-executor-test-0001", "readme.txt"),
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(oldContent, target.ReadFile("docs/readme.txt"));
            Assert.False(target.FileExists(".trash/task-1/docs/readme.txt"));
            Assert.Contains(journal.Records, x => x.Type == StateRecordType.OperationFailed);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_RejectsShortReadAndDeletesTemporaryFile()
    {
        var planPath = NewPlanPath();
        var content = "long source payload"u8.ToArray();
        var source = new FakeEndpoint { ShortReadLimit = 4 }.AddFile("docs/readme.txt", content);
        var target = new FakeEndpoint { IsFlushReliable = true };
        var journal = new RecordingStateStore();
        var item = CopyItem(content, targetExpectedToExist: false);
        var temporaryPath = TemporaryFileNaming.CreatePath(item.RelativePath, item.OperationId);

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.False(target.FileExists(temporaryPath.Value));
            Assert.Contains(journal.Records, x => x.Type == StateRecordType.OperationTempFlushed);
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.OperationTargetCommitted);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_RejectsSourceWhoseContentChangedAfterPlanning()
    {
        var planPath = NewPlanPath();
        var plannedContent = "planned version"u8.ToArray();
        var changedContent = "changed version"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", changedContent);
        var target = new FakeEndpoint { IsFlushReliable = true };
        var journal = new RecordingStateStore();
        var item = CopyItem(plannedContent, targetExpectedToExist: false);
        var temporaryPath = TemporaryFileNaming.CreatePath(item.RelativePath, item.OperationId);

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.False(target.FileExists(temporaryPath.Value));
            Assert.Contains(journal.Records, x => x.Type == StateRecordType.OperationTempFlushed);
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.OperationTargetCommitted);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_RejectsTargetWithDifferentStableFileIdentity()
    {
        var planPath = NewPlanPath();
        var sourceContent = "new version"u8.ToArray();
        var targetContent = "old version"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", sourceContent);
        var target = new FakeEndpoint { IsFlushReliable = true, IsFileIdStable = true }
            .AddFile("docs/readme.txt", targetContent);
        var journal = new RecordingStateStore();
        var item = CopyItem(sourceContent, targetExpectedToExist: true) with
        {
            ExpectedTargetFingerprint = Fingerprint(targetContent),
            ExpectedTargetFileId = "stale-file-id",
        };

        try
        {
            await WritePlanAsync(planPath, item);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(targetContent, target.ReadFile("docs/readme.txt"));
            Assert.Null(target.LastRecyclePath);
            Assert.Equal(new[] { StateRecordType.OperationPrepared }, journal.Records.Select(x => x.Type));
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }


    [Fact]
    public async Task ExecuteCopy_ReportsMissingSourceAsRequiresRescan()
    {
        var planPath = NewPlanPath();
        var plannedContent = "planned source"u8.ToArray();
        var source = new FakeEndpoint();
        var target = new FakeEndpoint { IsFlushReliable = true };
        var journal = new RecordingStateStore();

        try
        {
            await WritePlanAsync(planPath, CopyItem(plannedContent, targetExpectedToExist: false));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.TotalCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(1, summary.SkippedCount);
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.Equal(StateRecordType.OperationPrepared, Assert.Single(journal.Records).Type);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    [Fact]
    public async Task ExecuteCopy_ClassifiesAccessDeniedAsPermanentFailure()
    {
        var planPath = NewPlanPath();
        var content = "source content"u8.ToArray();
        var source = new FakeEndpoint().AddFile("docs/readme.txt", content);
        var target = new FakeEndpoint
        {
            WriteFailure = new EndpointException(EndpointErrorKind.AccessDenied, "permission denied"),
        };
        var journal = new RecordingStateStore();

        try
        {
            await WritePlanAsync(planPath, CopyItem(content, targetExpectedToExist: false));

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, null, CancellationToken.None);

            Assert.Equal(1, summary.TotalCount);
            Assert.Equal(0, summary.SucceededCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.Equal(0, summary.SkippedCount);
            Assert.False(target.FileExists("docs/readme.txt"));
            Assert.DoesNotContain(journal.Records, x => x.Type == StateRecordType.OperationTargetCommitted);
        }
        finally
        {
            DeletePlanFiles(planPath);
        }
    }

    /// <summary>计划里固定使用的回收日期桶（UTC），保证断言可重复。</summary>
    private static readonly DateTimeOffset PlanTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static SyncPlanItem CopyItem(byte[] sourceContent, bool targetExpectedToExist) => new()
    {
        OperationId = "op-executor-test-0001",
        TaskId = "task-1",
        ScanEpochId = Guid.NewGuid(),
        Action = SyncAction.Copy,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse("docs/readme.txt"),
        ExpectedSourceFingerprint = Fingerprint(sourceContent),
        ExpectedLength = sourceContent.Length,
        TargetExpectedToExist = targetExpectedToExist,
    };

    private static ContentFingerprint Fingerprint(byte[] content) =>
        ContentFingerprint.Full(Convert.ToHexString(SHA256.HashData(content)), content.Length);

    [Fact]
    public async Task Execute_基线变更条目超过内存阈值_外部排序段正常落盘且基线推进()
    {
        // 回归（T1.12 低内存验收在 1 千文件规模的同步作业上实测暴露）：
        // 基线变更走的是有界外部排序，条目数超过 MaxBaseChangeEntriesInMemory（1024）时
        // 要写溢写段文件；而溢写目录此前**没有被创建**，
        // 于是任何变更量超过 1024 的真实同步都会以 DirectoryNotFoundException 失败。
        const int Count = 1100;

        var planPath = NewPlanPath();
        var basePath = planPath + ".base";
        var content = "x"u8.ToArray();
        var source = new FakeEndpoint();
        var target = new FakeEndpoint { IsFlushReliable = true };
        var journal = new RecordingStateStore();
        var epoch = Guid.NewGuid();

        var items = new List<SyncPlanItem>(Count);

        for (var index = 0; index < Count; index++)
        {
            var name = $"f{index:D5}.txt";
            source.AddFile(name, content);

            items.Add(new SyncPlanItem
            {
                OperationId = $"op-spill-{index:D5}",
                TaskId = "task-1",
                ScanEpochId = epoch,
                Action = SyncAction.Copy,
                Direction = PlanDirection.ToB,
                RelativePath = RelativePath.Parse(name),
                ExpectedSourceFingerprint = Fingerprint(content),
                ExpectedLength = content.Length,
                TargetExpectedToExist = false,
            });
        }

        try
        {
            await WritePlanAsync(planPath, items);

            var summary = await new Executor(new ExecutionOptions()).ExecuteAsync(
                CreateTask(source, target), planPath, journal, new BaseStore(basePath), CancellationToken.None);

            Assert.Equal(Count, summary.SucceededCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(summary.BaseAdvanced);

            var entries = new List<FileSync.Abstractions.Scans.ScanEntry>();
            await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
            {
                entries.Add(entry);
            }

            Assert.Equal(Count, entries.Count);

            // 溢写目录用完即删：不能在工作目录里留下残骸。
            Assert.False(Directory.Exists(planPath + ".base-changes.spill"));
        }
        finally
        {
            DeletePlanFiles(planPath);
            foreach (var candidate in new[] { basePath, basePath + ".tmp" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }

    /// <summary>审计载荷的测试侧只读投影（生产侧载荷类型是 private）。</summary>
    private sealed record PermanentDeleteAuditView
    {
        public string OperationId { get; init; } = string.Empty;

        public string Side { get; init; } = string.Empty;

        public string Path { get; init; } = string.Empty;

        public string Kind { get; init; } = string.Empty;

        public long Length { get; init; }
    }

    private static SyncTask CreateTask(FakeEndpoint source, FakeEndpoint target) => new()
    {
        TaskId = "task-1",
        Name = "executor-test",
        EndpointA = source,
        EndpointB = target,
        Direction = SyncDirection.TwoWay,
    };

    private static async Task WritePlanAsync(string path, SyncPlanItem item)
    {
        await WritePlanAsync(path, [item]);
    }

    private static async Task WritePlanAsync(string path, IReadOnlyList<SyncPlanItem> items)
    {
        using var writer = new PlanWriter(path, new PlanHeader
        {
            PlanId = "executor-plan",
            TaskId = "task-1",
            ScanEpochId = items.Count > 0 ? items[0].ScanEpochId : Guid.NewGuid(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        foreach (var item in items)
        {
            await writer.WriteAsync(item, CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
    }

    private static string NewPlanPath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-executor-{Guid.NewGuid():N}.plan");

    private static void DeletePlanFiles(string path)
    {
        foreach (var candidate in new[] { path, path + ".tmp", path + ".base-changes", path + ".base-changes.tmp" })
        {
            if (File.Exists(candidate))
            {
                File.Delete(candidate);
            }
        }
    }

    private sealed class RecordingStateStore : IStateStore
    {
        private long _sequence;

        public List<StateRecord> Records { get; } = [];

        public StateRecordType? FailOnAppendType { get; init; }

        public ValueTask InitializeAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<StateRecord> AppendAsync(
            StateRecordType type,
            string taskId,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct)
        {
            if (FailOnAppendType == type)
            {
                throw new IOException($"Injected journal append failure for {type}.");
            }

            var record = new StateRecord
            {
                Sequence = ++_sequence,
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
            foreach (var record in Records.Where(x => x.Sequence > fromSequenceExclusive))
            {
                ct.ThrowIfCancellationRequested();
                yield return record;
                await Task.CompletedTask;
            }
        }

        public ValueTask<StateSnapshotInfo> WriteSnapshotAsync(IAsyncEnumerable<StateRecord> records, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct) =>
            ValueTask.FromResult<StateSnapshotInfo?>(null);

        public ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct) =>
            ValueTask.FromResult(new StateRecoveryReport
            {
                Healthy = true,
                LastCompleteSequence = _sequence,
                TruncatedBytes = 0,
            });
    }
}
