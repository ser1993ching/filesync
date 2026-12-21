using FileSync.Abstractions.Paths;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;

namespace FileSync.Tests;

/// <summary>
/// 改名就地搬移的**计划改写层**（详案 §5.3）。
///
/// 这一层只做一件事：把计划里的「复制新路径 + 永久删旧路径」改成「目标端原地搬名」。
/// 四道硬门（详案 §4）缺一不可，任何一条不满足就**保持原样**（退回今天的复制 + 永久删）。
/// </summary>
public sealed class RenameMoveRewriterTests
{
    private const string HashA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private const string HashB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    [Fact]
    public async Task 复制项带来源路径且内容同源_改写成Move且旧删除项消失()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();

        try
        {
            // 旧路径的删除项（改名清理）+ 新路径的复制项（带来源路径）。
            await WritePlanAsync(path, epoch,
            [
                DeleteItem(epoch, "old.txt", HashA),
                CopyItem(epoch, "new.txt", "old.txt", HashA),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);
            Assert.Equal(1, result.MoveCount);
            Assert.Equal(1, result.RemovedDeleteCount);
            Assert.Equal(1, result.ConvertedCopyCount);

            var items = await ReadAllAsync(path);
            var move = Assert.Single(items);

            Assert.Equal(SyncAction.Move, move.Action);
            Assert.Equal("new.txt", move.RelativePath.Value);
            Assert.Equal("old.txt", move.MoveSourcePath?.Value);
            Assert.Equal(PlanDirection.ToB, move.Direction);
            Assert.False(move.TargetExpectedToExist);
            Assert.True(move.RenameCleanup);
            Assert.Null(move.RecyclePath);
            Assert.Null(move.AlternateTargetPath);

            // 目标端旧文件的指纹（搬之前要复核它没被改过）。
            Assert.Equal(HashA, move.ExpectedTargetFingerprint?.Value);
            // 源端新文件的指纹（要落到新路径的内容）。
            Assert.Equal(HashA, move.ExpectedSourceFingerprint?.Value);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
            DeleteIfExists(path + ".rewrite");
            DeleteIfExists(path + ".rewrite.tmp");
        }
    }

    [Fact]
    public async Task 内容不同源_不配对_计划保持复制加永久删()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();

        try
        {
            // 「改名 + 同时改内容」：源端新文件的指纹与对端旧文件的指纹不同。
            await WritePlanAsync(path, epoch,
            [
                DeleteItem(epoch, "old.txt", HashA),
                CopyItem(epoch, "new.txt", "old.txt", HashB),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.False(result.Changed);
            Assert.Equal(0, result.MoveCount);

            var items = await ReadAllAsync(path);
            Assert.Equal(2, items.Count);
            Assert.Equal(SyncAction.DeletePermanent, items[0].Action);
            Assert.Equal(SyncAction.Copy, items[1].Action);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task 用户配置的永久删除不参与配对_计划原样保留()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();

        try
        {
            // 旧路径的删除项**不是**「改名清理」（RenameCleanup = false）：
            // 这是用户自己配置 DeleteMode.Permanent 删掉的文件，绝不能被当成改名而搬走。
            await WritePlanAsync(path, epoch,
            [
                DeleteItem(epoch, "old.txt", HashA) with { RenameCleanup = false },
                CopyItem(epoch, "new.txt", "old.txt", HashA),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.False(result.Changed);

            var items = await ReadAllAsync(path);
            Assert.Equal(2, items.Count);
            Assert.Equal(SyncAction.DeletePermanent, items[0].Action);
            Assert.Equal(SyncAction.Copy, items[1].Action);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task 两侧方向不同_不配对()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();

        try
        {
            await WritePlanAsync(path, epoch,
            [
                DeleteItem(epoch, "old.txt", HashA) with { Direction = PlanDirection.ToA },
                CopyItem(epoch, "new.txt", "old.txt", HashA) with { Direction = PlanDirection.ToB },
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.False(result.Changed);
            Assert.Equal(2, (await ReadAllAsync(path)).Count);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task 旧路径没有对应删除项_不配对()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();

        try
        {
            // 复制项说「我是 old.txt 改名来的」，但计划里没有 old.txt 的删除项
            // （例如删除被安全门禁抑制了）→ 不能搬。
            await WritePlanAsync(path, epoch,
            [
                CopyItem(epoch, "new.txt", "old.txt", HashA),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.False(result.Changed);
            Assert.Equal(SyncAction.Copy, Assert.Single(await ReadAllAsync(path)).Action);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task 改写后仍然严格按路径递增()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();

        try
        {
            // 两对改名。计划本来就是按路径序写的（计划器的硬要求），
            // 其中 a 这一对「新路径排在旧路径前面」—— 正是不能在判定流里就地合成的那种形状。
            await WritePlanAsync(path, epoch,
            [
                CopyItem(epoch, "a-new.txt", "a-old.txt", HashA),
                DeleteItem(epoch, "a-old.txt", HashA),
                CopyItem(epoch, "b-new.txt", "b-old.txt", HashA),
                DeleteItem(epoch, "b-old.txt", HashA),
            ]);

            var result = await RenameMoveRewriter.RewriteAsync(path, CancellationToken.None);

            Assert.True(result.Changed);
            Assert.Equal(2, result.MoveCount);

            var items = await ReadAllAsync(path);
            Assert.Equal(2, items.Count);

            // 顺序必须仍然是路径递增（计划顺序校验靠它）。
            Assert.Equal("a-new.txt", items[0].RelativePath.Value);
            Assert.Equal("b-new.txt", items[1].RelativePath.Value);
            Assert.All(items, item => Assert.Equal(SyncAction.Move, item.Action));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    // ---------------------------------------------------------------- 辅助

    private static SyncPlanItem DeleteItem(Guid epoch, string relativePath, string hash) => new()
    {
        OperationId = $"op-{epoch:N}-del-{relativePath}",
        TaskId = "task-1",
        ScanEpochId = epoch,
        Action = SyncAction.DeletePermanent,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse(relativePath),
        ExpectedTargetFingerprint = new ContentFingerprint { Kind = FingerprintKind.Full, Value = hash, Length = 4 },
        TargetExpectedToExist = true,
        RenameCleanup = true,
    };

    private static SyncPlanItem CopyItem(Guid epoch, string relativePath, string source, string hash) => new()
    {
        OperationId = $"op-{epoch:N}-copy-{relativePath}",
        TaskId = "task-1",
        ScanEpochId = epoch,
        Action = SyncAction.Copy,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse(relativePath),
        ExpectedSourceFingerprint = new ContentFingerprint { Kind = FingerprintKind.Full, Value = hash, Length = 4 },
        ExpectedLength = 4,
        TargetExpectedToExist = false,
        MoveSourcePath = RelativePath.Parse(source),
    };

    private static async Task WritePlanAsync(string path, Guid epoch, IReadOnlyList<SyncPlanItem> items)
    {
        using var writer = new PlanWriter(path, new PlanHeader
        {
            PlanId = "plan-move",
            TaskId = "task-1",
            ScanEpochId = epoch,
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

    private static string NewPlanPath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-move-plan-{Guid.NewGuid():N}.plan");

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
