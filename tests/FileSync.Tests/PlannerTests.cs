using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Merge;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Reconcile;
using FileSync.Engine.State;

namespace FileSync.Tests;

public sealed class PlannerTests
{
    [Fact]
    public async Task Planner_MapsCreateOnBToCopyInToB()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var decision = CreateDecision(
            "report.txt",
            SyncDecision.CreateOnB,
            a: Existing("a"),
            b: SideObservation.Missing(ObservationConfidence.Complete),
            destructive: false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), epoch, path, CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);
            Assert.Equal(1, summary.CopyCount);
            Assert.Equal(0, summary.DeleteCount);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.Copy, item.Action);
            Assert.Equal(PlanDirection.ToB, item.Direction);
            Assert.Equal("report.txt", item.RelativePath.Value);
            Assert.Equal(ContentFingerprint.Full(new string('a', 64), 5).Value, item.ExpectedSourceFingerprint?.Value);
            Assert.False(item.TargetExpectedToExist);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_PersistsCreateDirectoryWithoutFileFingerprint()
    {
        var path = NewPlanPath();
        var source = new SideObservation
        {
            Confidence = ObservationConfidence.Complete,
            Exists = true,
            Kind = FileSync.Abstractions.Endpoints.EntryKind.Directory,
            Length = 0,
        };
        var target = SideObservation.Missing(ObservationConfidence.Complete);
        var decision = CreateDecision("empty/nested", SyncDecision.CreateDirectoryOnB, source, target, false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);
            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.CreateDirectory, item.Action);
            Assert.Equal(PlanDirection.ToB, item.Direction);
            Assert.Null(item.ExpectedSourceFingerprint);
            Assert.Null(item.ExpectedTargetFingerprint);
            Assert.False(item.TargetExpectedToExist);
            Assert.True(reader.IsVerified);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_AdoptsExistingDirectoriesWithoutFileFingerprints()
    {
        var path = NewPlanPath();
        var directory = new SideObservation
        {
            Confidence = ObservationConfidence.Complete,
            Exists = true,
            Kind = FileSync.Abstractions.Endpoints.EntryKind.Directory,
            Length = 0,
        };
        var decision = CreateDecision("same-dir", SyncDecision.AdoptDirectoryBase, directory, directory, false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);
            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.AdoptBase, item.Action);
            Assert.Equal(PlanDirection.None, item.Direction);
            Assert.Null(item.ExpectedSourceFingerprint);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsReverseDirectoryCreationForOneWayTask()
    {
        var path = NewPlanPath();
        var source = SideObservation.Missing(ObservationConfidence.Complete);
        var target = new SideObservation
        {
            Confidence = ObservationConfidence.Complete,
            Exists = true,
            Kind = FileSync.Abstractions.Endpoints.EntryKind.Directory,
        };
        var decision = CreateDecision("empty", SyncDecision.CreateDirectoryOnA, source, target, false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.OneWayToB), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsUnknownAndDirectionDisallowedActions()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var unknown = CreateDecision(
            "uncertain.txt",
            SyncDecision.Unknown,
            a: null,
            b: null,
            destructive: false);
        var reverseOnly = CreateDecision(
            "reverse.txt",
            SyncDecision.CreateOnB,
            a: Existing("b"),
            b: SideObservation.Missing(ObservationConfidence.Complete),
            destructive: false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                Many(unknown, reverseOnly),
                CreateTask(SyncDirection.OneWayToA),
                epoch,
                path,
                CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(2, summary.SkippedCount);
            Assert.Equal(new[] { "uncertain.txt" }, summary.AttentionPaths);
            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);
            Assert.Empty(items);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_DoesNotPlanDeleteWhenEitherObservationIsIncomplete()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var decision = CreateDecision(
            "stale.txt",
            SyncDecision.DeleteOnB,
            a: SideObservation.Missing(ObservationConfidence.Incomplete),
            b: Existing("b"),
            destructive: true,
            aConfidence: ObservationConfidence.Incomplete);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), epoch, path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
            Assert.Equal(0, summary.DeleteCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsCreateOnAForOneWayToBTask()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "reverse.txt",
            SyncDecision.CreateOnA,
            SideObservation.Missing(ObservationConfidence.Complete),
            Existing("b"),
            destructive: false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.OneWayToB), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsOverwriteWhenTargetHasNoFullFingerprint()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "existing.txt",
            SyncDecision.UpdateOnB,
            a: Existing("a"),
            b: new SideObservation
            {
                Confidence = ObservationConfidence.Complete,
                Exists = true,
                Length = 5,
            },
            destructive: false);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_DeletePlanCapturesExistingTargetFingerprintAndPresence()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "deleted-on-a.txt",
            SyncDecision.DeleteOnB,
            a: SideObservation.Missing(ObservationConfidence.Complete),
            b: Existing("b"),
            destructive: true);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.DeleteCount);
            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.DeleteToRecycle, item.Action);
            Assert.True(item.TargetExpectedToExist);
            Assert.Equal(new string('b', 64), item.ExpectedTargetFingerprint?.Value);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_PermanentDeleteMode_TurnsRecycleDeleteIntoPermanent()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "deleted-on-a.txt",
            SyncDecision.DeleteOnB,
            a: SideObservation.Missing(ObservationConfidence.Complete),
            b: Existing("b"),
            destructive: true);

        try
        {
            var task = CreateTask(SyncDirection.TwoWay) with { DeleteModeB = DeleteMode.Permanent };

            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), task, Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.DeleteCount);
            Assert.Equal(1, summary.PermanentDeleteCount);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.DeletePermanent, item.Action);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_PermanentDeleteModeIsPerSide_RecycleSideStaysRecycle()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "deleted-on-b.txt",
            SyncDecision.DeleteOnA,
            a: Existing("a"),
            b: SideObservation.Missing(ObservationConfidence.Complete),
            destructive: true);

        try
        {
            // 只有 B 侧 permanent；A 侧仍是 recycle，所以删 A 的动作必须保持进回收区。
            var task = CreateTask(SyncDirection.TwoWay) with { DeleteModeB = DeleteMode.Permanent };

            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), task, Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.PermanentDeleteCount);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.DeleteToRecycle, item.Action);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_PermanentDeleteMode_NeverBypassesDeleteGate()
    {
        var path = NewPlanPath();

        // 一侧观察不完整：即便该侧策略是 permanent，也不得产生任何删除。
        var decision = CreateDecision(
            "unsafe.txt",
            SyncDecision.DeleteOnB,
            a: SideObservation.Missing(ObservationConfidence.Incomplete),
            b: Existing("b"),
            destructive: true,
            aConfidence: ObservationConfidence.Incomplete);

        try
        {
            var task = CreateTask(SyncDirection.TwoWay) with { DeleteModeB = DeleteMode.Permanent };

            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), task, Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(0, summary.PermanentDeleteCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_PermanentDeleteMode_SurvivesSuppressDeletions()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "deleted-on-a.txt",
            SyncDecision.DeleteOnB,
            a: SideObservation.Missing(ObservationConfidence.Complete),
            b: Existing("b"),
            destructive: true);

        try
        {
            // 补偿对账窗口（T2.3）：permanent 也不许绕过去。
            var task = CreateTask(SyncDirection.TwoWay) with { DeleteModeB = DeleteMode.Permanent };
            var options = new PlannerOptions { SuppressDeletions = true };

            var summary = await new Planner(options).PlanAsync(
                One(decision), task, Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Contains("deleted-on-a.txt", summary.AttentionPaths);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_ProducesStableOperationIdsForSameEpochAndInputOrder()
    {
        var firstPath = NewPlanPath();
        var secondPath = NewPlanPath();
        var epoch = Guid.NewGuid();
        var decisions = new[]
        {
            CreateDecision("a.txt", SyncDecision.CreateOnB, Existing("a"), SideObservation.Missing(ObservationConfidence.Complete), false),
            CreateDecision("b.txt", SyncDecision.CreateOnB, Existing("b"), SideObservation.Missing(ObservationConfidence.Complete), false),
        };

        try
        {
            var planner = new Planner(new PlannerOptions());
            await planner.PlanAsync(Many(decisions), CreateTask(SyncDirection.TwoWay), epoch, firstPath, CancellationToken.None);
            await planner.PlanAsync(Many(decisions), CreateTask(SyncDirection.TwoWay), epoch, secondPath, CancellationToken.None);

            using var firstReader = PlanReader.Open(firstPath);
            using var secondReader = PlanReader.Open(secondPath);
            var first = await ReadAllAsync(firstReader);
            var second = await ReadAllAsync(secondReader);

            Assert.Equal(first.Select(x => x.OperationId), second.Select(x => x.OperationId));
            Assert.Equal(new[] { "a.txt", "b.txt" }, first.Select(x => x.RelativePath.Value));
        }
        finally
        {
            DeletePlan(firstPath);
            DeletePlan(secondPath);
        }
    }

    [Fact]
    public async Task Planner_MapsCreateOnAToCopyInToA()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "from-b.txt",
            SyncDecision.CreateOnA,
            SideObservation.Missing(ObservationConfidence.Complete),
            Existing("b"),
            destructive: false);

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.Copy, item.Action);
            Assert.Equal(PlanDirection.ToA, item.Direction);
            Assert.Equal(new string('b', 64), item.ExpectedSourceFingerprint?.Value);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_MapsUpdateOnAToCopyWithExistingTargetFingerprint()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "update-a.txt",
            SyncDecision.UpdateOnA,
            Existing("a"),
            Existing("b"),
            destructive: false);

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.Copy, item.Action);
            Assert.Equal(PlanDirection.ToA, item.Direction);
            Assert.True(item.TargetExpectedToExist);
            Assert.Equal(new string('a', 64), item.ExpectedTargetFingerprint?.Value);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_MapsKeepBothConflictToAlternateTargetPath()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "conflict.txt",
            SyncDecision.KeepBothConflict,
            Existing("a"),
            Existing("b"),
            destructive: false);

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.KeepBoth, item.Action);
            Assert.Equal(PlanDirection.ToB, item.Direction);
            Assert.NotNull(item.AlternateTargetPath);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_MapsAdoptAsBaseWithoutEndpointWriteDirection()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "same.txt",
            SyncDecision.AdoptAsBase,
            Existing("a"),
            Existing("a"),
            destructive: false);

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.AdoptBase, item.Action);
            Assert.Equal(PlanDirection.None, item.Direction);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_MapsDeleteBothToBaseRemoval()
    {
        var path = NewPlanPath();
        var missing = SideObservation.Missing(ObservationConfidence.Complete);
        var decision = CreateDecision(
            "removed-on-both.txt",
            SyncDecision.DeleteBoth,
            missing,
            missing,
            destructive: false);

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.RemoveBase, item.Action);
            Assert.Equal(PlanDirection.None, item.Direction);
        }
        finally
        {
            DeletePlan(path);
        }
    }


    [Fact]
    public async Task Planner_ProducesEquivalentPlansAcrossConfiguredBatchSizes()
    {
        var smallBatchPath = NewPlanPath();
        var largeBatchPath = NewPlanPath();
        var epoch = Guid.NewGuid();
        var decisions = Enumerable.Range(0, 7)
            .Select(index => CreateDecision(
                $"docs/{index:D3}.txt",
                SyncDecision.CreateOnB,
                Existing(index.ToString()),
                SideObservation.Missing(ObservationConfidence.Complete),
                destructive: false))
            .Concat(new[]
            {
                CreateDecision(
                    "empty",
                    SyncDecision.CreateDirectoryOnB,
                    ExistingDirectory(),
                    SideObservation.Missing(ObservationConfidence.Complete),
                    destructive: false),
                CreateDecision(
                    "shared",
                    SyncDecision.AdoptDirectoryBase,
                    ExistingDirectory(),
                    ExistingDirectory(),
                    destructive: false),
            })
            .ToArray();

        try
        {
            var smallBatchSummary = await new Planner(new PlannerOptions { MaxEntriesPerBatch = 1 })
                .PlanAsync(Many(decisions), CreateTask(SyncDirection.TwoWay), epoch, smallBatchPath, CancellationToken.None);
            var largeBatchSummary = await new Planner(new PlannerOptions { MaxEntriesPerBatch = 4 })
                .PlanAsync(Many(decisions), CreateTask(SyncDirection.TwoWay), epoch, largeBatchPath, CancellationToken.None);

            Assert.Equal(decisions.Length, smallBatchSummary.ItemCount);
            Assert.Equal(smallBatchSummary.ItemCount, largeBatchSummary.ItemCount);

            using var smallReader = PlanReader.Open(smallBatchPath);
            using var largeReader = PlanReader.Open(largeBatchPath);
            var smallItems = await ReadAllAsync(smallReader);
            var largeItems = await ReadAllAsync(largeReader);

            Assert.Equal(
                smallItems.Select(item => new
                {
                    item.OperationId,
                    item.Action,
                    item.Direction,
                    Path = item.RelativePath.Value,
                    SourceHash = item.ExpectedSourceFingerprint?.Value,
                    item.ExpectedLength,
                }),
                largeItems.Select(item => new
                {
                    item.OperationId,
                    item.Action,
                    item.Direction,
                    Path = item.RelativePath.Value,
                    SourceHash = item.ExpectedSourceFingerprint?.Value,
                    item.ExpectedLength,
                }));
            Assert.True(smallReader.IsVerified);
            Assert.True(largeReader.IsVerified);
        }
        finally
        {
            DeletePlan(smallBatchPath);
            DeletePlan(largeBatchPath);
        }
    }

    [Fact]
    public void Planner_RejectsNonPositiveMaxEntriesPerBatch()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Planner(new PlannerOptions { MaxEntriesPerBatch = 0 }));
    }

    // ---------------------------------------------------------------- 目录动作

    [Fact]
    public async Task Planner_WritesDirectoryDeleteActionWithoutFileFingerprint()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "empty",
            SyncDecision.DeleteDirectoryOnB,
            SideObservation.Missing(ObservationConfidence.Complete),
            ExistingDirectory(),
            destructive: true);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);
            Assert.Equal(1, summary.DirectoryDeleteCount);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.DeleteDirectory, item.Action);
            Assert.Equal(PlanDirection.ToB, item.Direction);
            Assert.True(item.TargetExpectedToExist);
            Assert.Null(item.ExpectedTargetFingerprint);
            Assert.Null(item.ExpectedSourceFingerprint);
            Assert.Equal(0, item.ExpectedLength);
            Assert.True(reader.IsVerified);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsDirectoryDeleteWhenObservationIsIncomplete()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "empty",
            SyncDecision.DeleteDirectoryOnB,
            SideObservation.Missing(ObservationConfidence.Complete),
            ExistingDirectory(),
            destructive: true,
            aConfidence: ObservationConfidence.Incomplete);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
            Assert.Equal(0, summary.DirectoryDeleteCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsReverseDirectoryDeleteForOneWayTask()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "empty",
            SyncDecision.DeleteDirectoryOnA,
            ExistingDirectory(),
            SideObservation.Missing(ObservationConfidence.Complete),
            destructive: true);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.OneWayToB), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_WritesRemoveDirectoryBaseActionForBothSidesDeleted()
    {
        var path = NewPlanPath();
        var missing = SideObservation.Missing(ObservationConfidence.Complete);
        var decision = CreateDecision("gone", SyncDecision.RemoveDirectoryBase, missing, missing, destructive: true);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);

            using var reader = PlanReader.Open(path);
            var item = await SingleItemAsync(reader);
            Assert.Equal(SyncAction.RemoveDirectoryBase, item.Action);
            Assert.Equal(PlanDirection.None, item.Direction);
            Assert.Null(item.ExpectedTargetFingerprint);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsRemoveDirectoryBaseWhenObservationIsIncomplete()
    {
        var path = NewPlanPath();
        var decision = CreateDecision(
            "gone",
            SyncDecision.RemoveDirectoryBase,
            SideObservation.Missing(ObservationConfidence.Incomplete),
            SideObservation.Missing(ObservationConfidence.Complete),
            destructive: true,
            aConfidence: ObservationConfidence.Incomplete);

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_ProducesNoItemsForTypeConflictSubtree()
    {
        // 类型冲突路径及其后代全部是 Unknown：不得产生任何写入动作，只报告人工处理。
        var path = NewPlanPath();
        var decisions = new[]
        {
            CreateDecision("node", SyncDecision.Unknown, null, null, destructive: false),
            CreateDecision("node/child.txt", SyncDecision.Unknown, null, null, destructive: false),
        };

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                Many(decisions), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(2, summary.SkippedCount);
            Assert.Equal(new[] { "node", "node/child.txt" }, summary.AttentionPaths);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);
            Assert.Empty(items);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    // ---------------------------------------------------------------- 顺序与方向

    [Fact]
    public async Task Planner_OrdersParentDirectoryBeforeChildDirectory()
    {
        var path = NewPlanPath();
        var decisions = new[]
        {
            CreateDecision("a", SyncDecision.CreateDirectoryOnB, ExistingDirectory(), SideObservation.Missing(ObservationConfidence.Complete), false),
            CreateDecision("a/b", SyncDecision.CreateDirectoryOnB, ExistingDirectory(), SideObservation.Missing(ObservationConfidence.Complete), false),
            CreateDecision("a/b/c", SyncDecision.CreateDirectoryOnB, ExistingDirectory(), SideObservation.Missing(ObservationConfidence.Complete), false),
        };

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                Many(decisions), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);

            Assert.Equal(new[] { "a", "a/b", "a/b/c" }, items.Select(x => x.RelativePath.Value));
            Assert.All(items, item => Assert.Equal(SyncAction.CreateDirectory, item.Action));
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_OrdersDirectoryCreationBeforeFilesInsideIt()
    {
        var path = NewPlanPath();
        var decisions = new[]
        {
            CreateDecision("a", SyncDecision.CreateDirectoryOnB, ExistingDirectory(), SideObservation.Missing(ObservationConfidence.Complete), false),
            CreateDecision("a/f.txt", SyncDecision.CreateOnB, Existing("a"), SideObservation.Missing(ObservationConfidence.Complete), false),
        };

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                Many(decisions), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);

            Assert.Equal(new[] { "a", "a/f.txt" }, items.Select(x => x.RelativePath.Value));
            Assert.Equal(SyncAction.CreateDirectory, items[0].Action);
            Assert.Equal(SyncAction.Copy, items[1].Action);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_PlacesFileDeletesBeforeDirectoryDeletes()
    {
        var path = NewPlanPath();
        var decisions = new[]
        {
            CreateDecision("d", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
            CreateDecision("d/f.txt", SyncDecision.DeleteOnB, SideObservation.Missing(ObservationConfidence.Complete), Existing("b"), true),
        };

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                Many(decisions), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);

            Assert.Equal(new[] { "d/f.txt", "d" }, items.Select(x => x.RelativePath.Value));
            Assert.Equal(SyncAction.DeleteToRecycle, items[0].Action);
            Assert.Equal(SyncAction.DeleteDirectory, items[1].Action);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_OrdersChildDirectoryDeletesBeforeParentDirectoryDeletes()
    {
        var path = NewPlanPath();
        var decisions = new[]
        {
            CreateDecision("d", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
            CreateDecision("d/s", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
            CreateDecision("d/s/t", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
            CreateDecision("e", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
        };

        try
        {
            await new Planner(new PlannerOptions()).PlanAsync(
                Many(decisions), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);

            Assert.Equal(new[] { "d/s/t", "d/s", "d", "e" }, items.Select(x => x.RelativePath.Value));
            Assert.All(items, item => Assert.Equal(SyncAction.DeleteDirectory, item.Action));
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_SkipsOutOfOrderDecisionsAndReportsAttention()
    {
        var path = NewPlanPath();
        var decisions = new[]
        {
            CreateDecision("b", SyncDecision.CreateDirectoryOnB, ExistingDirectory(), SideObservation.Missing(ObservationConfidence.Complete), false),
            CreateDecision("a", SyncDecision.CreateDirectoryOnB, ExistingDirectory(), SideObservation.Missing(ObservationConfidence.Complete), false),
        };

        try
        {
            var summary = await new Planner(new PlannerOptions()).PlanAsync(
                Many(decisions), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
            Assert.Equal(new[] { "a" }, summary.AttentionPaths);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);
            Assert.Equal(new[] { "b" }, items.Select(x => x.RelativePath.Value));
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_ProducesEquivalentPlansAcrossBatchSizesWithDirectoryActions()
    {
        var smallBatchPath = NewPlanPath();
        var largeBatchPath = NewPlanPath();
        var epoch = Guid.NewGuid();
        var decisions = new[]
        {
            CreateDecision("d", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
            CreateDecision("d/f.txt", SyncDecision.DeleteOnB, SideObservation.Missing(ObservationConfidence.Complete), Existing("b"), true),
            CreateDecision("d/s", SyncDecision.DeleteDirectoryOnB, SideObservation.Missing(ObservationConfidence.Complete), ExistingDirectory(), true),
            CreateDecision("gone", SyncDecision.RemoveDirectoryBase, SideObservation.Missing(ObservationConfidence.Complete), SideObservation.Missing(ObservationConfidence.Complete), true),
        };

        try
        {
            var smallBatchSummary = await new Planner(new PlannerOptions { MaxEntriesPerBatch = 1 })
                .PlanAsync(Many(decisions), CreateTask(SyncDirection.TwoWay), epoch, smallBatchPath, CancellationToken.None);
            var largeBatchSummary = await new Planner(new PlannerOptions { MaxEntriesPerBatch = 8 })
                .PlanAsync(Many(decisions), CreateTask(SyncDirection.TwoWay), epoch, largeBatchPath, CancellationToken.None);

            Assert.Equal(decisions.Length, smallBatchSummary.ItemCount);
            Assert.Equal(smallBatchSummary.ItemCount, largeBatchSummary.ItemCount);

            using var smallReader = PlanReader.Open(smallBatchPath);
            using var largeReader = PlanReader.Open(largeBatchPath);
            var smallItems = await ReadAllAsync(smallReader);
            var largeItems = await ReadAllAsync(largeReader);

            Assert.Equal(
                smallItems.Select(item => new { item.OperationId, item.Action, item.Direction, Path = item.RelativePath.Value }),
                largeItems.Select(item => new { item.OperationId, item.Action, item.Direction, Path = item.RelativePath.Value }));
            Assert.Equal(new[] { "d/f.txt", "gone", "d/s", "d" }, smallItems.Select(item => item.RelativePath.Value));
            Assert.True(smallReader.IsVerified);
            Assert.True(largeReader.IsVerified);
        }
        finally
        {
            DeletePlan(smallBatchPath);
            DeletePlan(largeBatchPath);
        }
    }

    [Fact]
    public async Task Planner_SkipsSuppressedPaths_AndReportsThemForManualAttention()
    {
        // 连续永久失败已达阈值的路径：不再进计划（不再每轮重试），但必须明确报出来。
        var path = NewPlanPath();
        var decision = CreateDecision(
            "report.txt",
            SyncDecision.CreateOnB,
            a: Existing("a"),
            b: SideObservation.Missing(ObservationConfidence.Complete),
            destructive: false);

        var key = PermanentFailureLedger.KeyOf("b", SyncAction.Copy, "report.txt");

        try
        {
            var summary = await new Planner(new PlannerOptions
            {
                SuppressedKeys = new HashSet<string>(StringComparer.Ordinal) { key },
            }).PlanAsync(One(decision), CreateTask(SyncDirection.TwoWay), Guid.NewGuid(), path, CancellationToken.None);

            Assert.Equal(0, summary.ItemCount);
            Assert.Equal(1, summary.SkippedCount);
            Assert.Contains("report.txt", summary.AttentionPaths);

            using var reader = PlanReader.Open(path);
            Assert.Empty(await ReadAllAsync(reader));
        }
        finally
        {
            DeletePlan(path);
        }
    }

    [Fact]
    public async Task Planner_KeepsOtherPathsWhenOneIsSuppressed()
    {
        // 抑制只影响被降级的那一个路径：其它路径照常进计划。
        var path = NewPlanPath();
        var suppressedDecision = CreateDecision(
            "a.txt",
            SyncDecision.CreateOnB,
            a: Existing("a"),
            b: SideObservation.Missing(ObservationConfidence.Complete),
            destructive: false);

        var keptDecision = CreateDecision(
            "b.txt",
            SyncDecision.CreateOnB,
            a: Existing("b"),
            b: SideObservation.Missing(ObservationConfidence.Complete),
            destructive: false);

        var key = PermanentFailureLedger.KeyOf("b", SyncAction.Copy, "a.txt");

        try
        {
            var summary = await new Planner(new PlannerOptions
            {
                SuppressedKeys = new HashSet<string>(StringComparer.Ordinal) { key },
            }).PlanAsync(
                Many(suppressedDecision, keptDecision),
                CreateTask(SyncDirection.TwoWay),
                Guid.NewGuid(),
                path,
                CancellationToken.None);

            Assert.Equal(1, summary.ItemCount);
            Assert.Contains("a.txt", summary.AttentionPaths);

            using var reader = PlanReader.Open(path);
            var items = await ReadAllAsync(reader);
            Assert.Equal("b.txt", Assert.Single(items).RelativePath.Value);
        }
        finally
        {
            DeletePlan(path);
        }
    }

    private static SyncTask CreateTask(SyncDirection direction) => new()
    {
        TaskId = "task-1",
        Name = "test",
        EndpointA = new FakeEndpoint(),
        EndpointB = new FakeEndpoint(),
        Direction = direction,
    };

    private static SideObservation ExistingDirectory() => new()
    {
        Confidence = ObservationConfidence.Complete,
        Exists = true,
        Length = 0,
        Kind = FileSync.Abstractions.Endpoints.EntryKind.Directory,
        Fingerprint = null,
    };

    private static SideObservation Existing(string hash) => new()
    {
        Confidence = ObservationConfidence.Complete,
        Exists = true,
        Length = 5,
        Fingerprint = ContentFingerprint.Full(new string(hash[0], 64), 5),
    };

    private static PathDecision CreateDecision(
        string path,
        SyncDecision decision,
        SideObservation? a,
        SideObservation? b,
        bool destructive,
        ObservationConfidence aConfidence = ObservationConfidence.Complete,
        ObservationConfidence bConfidence = ObservationConfidence.Complete) => new()
        {
            Path = RelativePath.Parse(path),
            Result = new MergeResult
            {
                Decision = decision,
                Reason = "test",
                IsDestructive = destructive,
                RequiresConflictCopy = false,
            },
            AConfidence = aConfidence,
            BConfidence = bConfidence,
            A = a,
            B = b,
        };

    private static async IAsyncEnumerable<PathDecision> One(PathDecision item)
    {
        yield return item;
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<PathDecision> Many(params PathDecision[] items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.CompletedTask;
        }
    }

    private static async Task<SyncPlanItem> SingleItemAsync(PlanReader reader)
    {
        var items = await ReadAllAsync(reader);
        return Assert.Single(items);
    }

    private static async Task<List<SyncPlanItem>> ReadAllAsync(PlanReader reader)
    {
        var items = new List<SyncPlanItem>();
        await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
        {
            items.Add(item);
        }

        return items;
    }

    private static string NewPlanPath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-planner-{Guid.NewGuid():N}.bin");

    private static void DeletePlan(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (File.Exists(path + ".tmp"))
        {
            File.Delete(path + ".tmp");
        }
    }
}
