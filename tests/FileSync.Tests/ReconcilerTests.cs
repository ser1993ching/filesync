using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Reconcile;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 三方判定接入扫描结果的回归门禁（阶段 1 里程碑 1-3）。
///
/// 判定表与阶段 0 实验三一致（`ThreeWayMergeTableTests` 逐行覆盖），
/// 这里验证的是**接入层**：扫描索引 → 观察 → 判定，
/// 以及三条安全底线：
/// 1. 扫描不完整时，缺失不得产生删除结论；
/// 2. 缺完整指纹时不得猜测（Unknown）；
/// 3. 名称冲突优先于一切判定。
/// </summary>
public sealed class ReconcilerTests : IDisposable
{
    private const string HashA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string HashB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string HashC = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    private readonly string _state = Path.Combine(Path.GetTempPath(), "filesync-rec-" + Guid.NewGuid().ToString("N"));

    public ReconcilerTests() => Directory.CreateDirectory(_state);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_state))
            {
                Directory.Delete(_state, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private static ScanEntry File(string path, string? hash, long length = 4) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = EntryKind.File,
        Length = length,
        LastWriteTimeUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Attributes = FileAttributes.Normal,
        FullHash = hash,
    };

    private static ScanEntry DirectoryEntryFor(string path) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = EntryKind.Directory,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
        Attributes = FileAttributes.Directory,
    };

    /// <summary>带内容指纹的目录条目（现实中不应出现，用于验证目录判定不看指纹）。</summary>
    private static ScanEntry DirectoryEntryWithHash(string path, string hash) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = EntryKind.Directory,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
        Attributes = FileAttributes.Directory,
        FullHash = hash,
    };

    private static ScanEntry Tombstone(string path) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = EntryKind.File,
        Length = 0,
        LastWriteTimeUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Attributes = FileAttributes.Normal,
        IsTombstone = true,
    };

    private async Task<string> WriteIndexAsync(string name, IEnumerable<ScanEntry> entries)
    {
        var path = Path.Combine(_state, name + ".idx");
        var sorted = entries
            .OrderBy(e => e.Path, PathOrder.Comparer(StringComparison.OrdinalIgnoreCase))
            .ToList();

        using var writer = new ScanIndexWriter(path, Guid.NewGuid(), name);
        foreach (var entry in sorted)
        {
            await writer.WriteAsync(entry, CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
        return path;
    }

    private async Task<ScanResult> ScanAsync(
        string name,
        IEnumerable<ScanEntry> entries,
        bool complete = true,
        IReadOnlyList<string>? failedDirectories = null)
    {
        var path = await WriteIndexAsync(name, entries);

        return new ScanResult
        {
            Epoch = new ScanEpoch
            {
                Id = Guid.NewGuid(),
                EndpointId = name,
                StartedAtUtc = DateTimeOffset.UtcNow,
                ScannerVersion = "test",
            },
            EndpointId = name,
            RootIdentity = "root-" + name,
            Capabilities = EndpointCapabilities.None,
            IsComplete = complete,
            FailedDirectories = failedDirectories ?? [],
            IndexPath = path,
        };
    }

    private static async Task<PathDecision> DecideAsync(
        ScanResult a,
        ScanResult b,
        string? baseIndex,
        string path)
    {
        var reconciler = new Reconciler(new ReconcileOptions());

        await foreach (var decision in reconciler.ReconcileAsync(a, b, baseIndex, CancellationToken.None))
        {
            if (decision.Path.Value == path)
            {
                return decision;
            }
        }

        throw new Xunit.Sdk.XunitException($"未对路径 '{path}' 产出判定。");
    }

    // ---------------------------------------------------------------- 判定表

    [Fact]
    public async Task Without_Base_A_Has_File_B_Does_Not()
    {
        var a = await ScanAsync("A", [File("x.txt", HashA)]);
        var b = await ScanAsync("B", []);

        var decision = await DecideAsync(a, b, null, "x.txt");

        Assert.Equal(SyncDecision.CreateOnB, decision.Result.Decision);
        Assert.True(decision.RequiresAction);
    }

    [Fact]
    public async Task Without_Base_B_Has_File_A_Does_Not()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, null, "x.txt");

        Assert.Equal(SyncDecision.CreateOnA, decision.Result.Decision);
    }

    [Fact]
    public async Task Without_Base_Same_Content_Adopts_Base()
    {
        var a = await ScanAsync("A", [File("x.txt", HashA)]);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, null, "x.txt");

        Assert.Equal(SyncDecision.AdoptAsBase, decision.Result.Decision);
    }

    [Fact]
    public async Task Without_Base_Different_Content_Conflicts()
    {
        var a = await ScanAsync("A", [File("x.txt", HashA)]);
        var b = await ScanAsync("B", [File("x.txt", HashB)]);

        var decision = await DecideAsync(a, b, null, "x.txt");

        Assert.Equal(SyncDecision.KeepBothConflict, decision.Result.Decision);
        Assert.True(decision.Result.RequiresConflictCopy);
    }

    [Fact]
    public async Task With_Base_B_Changed_Updates_A()
    {
        var a = await ScanAsync("A", [File("x.txt", HashA)]);
        var b = await ScanAsync("B", [File("x.txt", HashB)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.UpdateOnA, decision.Result.Decision);
    }

    [Fact]
    public async Task With_Base_A_Changed_Updates_B()
    {
        var a = await ScanAsync("A", [File("x.txt", HashB)]);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.UpdateOnB, decision.Result.Decision);
    }

    [Fact]
    public async Task With_Base_Both_Changed_Same_Content_Adopts_Base()
    {
        var a = await ScanAsync("A", [File("x.txt", HashB)]);
        var b = await ScanAsync("B", [File("x.txt", HashB)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.AdoptAsBase, decision.Result.Decision);
    }

    [Fact]
    public async Task With_Base_Both_Changed_Different_Content_Conflicts()
    {
        var a = await ScanAsync("A", [File("x.txt", HashB)]);
        var b = await ScanAsync("B", [File("x.txt", HashC)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.KeepBothConflict, decision.Result.Decision);
    }

    [Fact]
    public async Task With_Base_A_Deleted_B_Unchanged_Deletes_B()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.DeleteOnB, decision.Result.Decision);
        Assert.True(decision.Result.IsDestructive);
        Assert.True(decision.CanDelete);
    }

    [Fact]
    public async Task With_Base_B_Deleted_A_Unchanged_Deletes_A()
    {
        var a = await ScanAsync("A", [File("x.txt", HashA)]);
        var b = await ScanAsync("B", []);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.DeleteOnA, decision.Result.Decision);
        Assert.True(decision.CanDelete);
    }

    [Fact]
    public async Task With_Base_A_Deleted_B_Changed_Is_DeleteModify_Conflict()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", [File("x.txt", HashB)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.DeleteModifyConflict, decision.Result.Decision);
        Assert.False(decision.CanDelete);
    }

    [Fact]
    public async Task With_Base_Both_Deleted_Confirms_Tombstone()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", []);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.DeleteBoth, decision.Result.Decision);
        Assert.True(decision.Result.IsDestructive);
    }

    [Fact]
    public async Task Tombstone_Base_And_Recreated_File_Propagates()
    {
        // 墓碑等价于「Base 不存在」：文件在一侧重现时向另一侧传播。
        var a = await ScanAsync("A", [File("x.txt", HashA)]);
        var b = await ScanAsync("B", []);
        var baseline = await WriteIndexAsync("base", [Tombstone("x.txt")]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.CreateOnB, decision.Result.Decision);
    }

    // ---------------------------------------------------------------- 安全底线

    [Fact]
    public async Task Incomplete_Scan_Produces_No_Deletion()
    {
        // "sub" 子树枚举失败 → 该子树下的缺失不得视为删除。
        var a = await ScanAsync("A", [], complete: false, failedDirectories: ["sub"]);
        var b = await ScanAsync("B", [File("sub/x.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("sub/x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "sub/x.txt");

        // 「未扫描到」不能写成「不存在」→ 不产生删除结论。
        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
        Assert.False(decision.CanDelete);
        Assert.Equal(ObservationConfidence.Incomplete, decision.AConfidence);
    }

    [Fact]
    public async Task Truncated_Failure_List_Degrades_Everywhere()
    {
        // 失败清单被截断 → 无法定位全部失败原因 → 保守地整体降级为 Incomplete。
        var a = await ScanAsync("A", [], complete: false, failedDirectories: ["sub"]);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var truncated = a with { FailedDirectoryCount = 5 };
        var decision = await DecideAsync(truncated, b, baseline, "x.txt");

        Assert.Equal(ObservationConfidence.Incomplete, decision.AConfidence);
        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
    }

    [Fact]
    public async Task Incomplete_Scan_Outside_Failed_Subtree_Still_Decides()
    {
        var a = await ScanAsync("A", [], complete: false, failedDirectories: ["sub"]);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        // 失败子树是 "sub"，"x.txt" 不在其中 → 观察仍然完整。
        Assert.Equal(ObservationConfidence.Complete, decision.AConfidence);
        Assert.Equal(SyncDecision.DeleteOnB, decision.Result.Decision);
    }

    [Fact]
    public async Task Missing_Full_Fingerprint_Produces_Unknown()
    {
        // 没有完整指纹就不能证明「已变」→ 不得猜测。
        var a = await ScanAsync("A", [File("x.txt", null)]);
        var b = await ScanAsync("B", [File("x.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("x.txt", HashA)]);

        var decision = await DecideAsync(a, b, baseline, "x.txt");

        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
        Assert.False(decision.CanDelete);
    }

    [Fact]
    public async Task Name_Conflict_Produces_Unknown()
    {
        // 两侧文件名只差大小写：比较键相同但原始名称不同 → 名称冲突优先于一切判定。
        var a = await ScanAsync("A", [File("Report.txt", HashA)]);
        var b = await ScanAsync("B", [File("report.txt", HashB)]);

        var reconciler = new Reconciler(new ReconcileOptions());
        var decisions = new List<PathDecision>();
        await foreach (var decision in reconciler.ReconcileAsync(a, b, null, CancellationToken.None))
        {
            decisions.Add(decision);
        }

        Assert.Equal(2, decisions.Count);
        Assert.All(decisions, d => Assert.Equal(SyncDecision.Unknown, d.Result.Decision));
        Assert.All(decisions, d => Assert.True(d.NeedsAttention));
    }

    [Fact]
    public async Task Type_Conflict_Produces_Unknown()
    {
        var directory = new ScanEntry
        {
            Path = RelativePath.Parse("x"),
            Kind = EntryKind.Directory,
            Length = 0,
            LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
            Attributes = FileAttributes.Directory,
        };

        var a = await ScanAsync("A", [directory]);
        var b = await ScanAsync("B", [File("x", HashA)]);

        var decision = await DecideAsync(a, b, null, "x");

        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
    }

    [Fact]
    public async Task Directories_On_Both_Sides_Adopt_Directory_Base()
    {
        var a = await ScanAsync("A", [DirectoryEntryFor("d")]);
        var b = await ScanAsync("B", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, null, "d");

        Assert.Equal(SyncDecision.AdoptDirectoryBase, decision.Result.Decision);
        Assert.Null(decision.A?.Fingerprint);
        Assert.Null(decision.B?.Fingerprint);
        Assert.Equal(EntryKind.Directory, decision.A?.Kind);
    }

    [Fact]
    public async Task Empty_Directory_On_A_Produces_Create_On_B()
    {
        var a = await ScanAsync("A", [DirectoryEntryFor("empty")]);
        var b = await ScanAsync("B", []);

        var decision = await DecideAsync(a, b, null, "empty");

        Assert.Equal(SyncDecision.CreateDirectoryOnB, decision.Result.Decision);
        Assert.Equal(EntryKind.Directory, decision.A?.Kind);
        Assert.False(decision.B?.Exists ?? true);
        Assert.Null(decision.A?.Fingerprint);
    }

    [Fact]
    public async Task Empty_Directory_On_B_Produces_Create_On_A()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", [DirectoryEntryFor("empty")]);

        var decision = await DecideAsync(a, b, null, "empty");

        Assert.Equal(SyncDecision.CreateDirectoryOnA, decision.Result.Decision);
    }

    [Fact]
    public async Task Existing_Base_Directory_Missing_On_A_Produces_Delete_Candidate_On_B()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", [DirectoryEntryFor("empty")]);
        var baseline = await WriteIndexAsync("base-dir", [DirectoryEntryFor("empty")]);

        var decision = await DecideAsync(a, b, baseline, "empty");

        Assert.Equal(SyncDecision.DeleteDirectoryOnB, decision.Result.Decision);
        Assert.True(decision.Result.IsDestructive);
        Assert.True(decision.CanDelete);
    }

    [Fact]
    public async Task Incomplete_Observation_Does_Not_Produce_Directory_Create_Or_Delete()
    {
        var a = await ScanAsync("A", [], complete: false, failedDirectories: ["empty"]);
        var b = await ScanAsync("B", [DirectoryEntryFor("empty")]);
        var baseline = await WriteIndexAsync("base-incomplete-dir", [DirectoryEntryFor("empty")]);

        var decision = await DecideAsync(a, b, baseline, "empty");

        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
        Assert.False(decision.CanDelete);
    }

    [Fact]
    public async Task Type_Conflict_Blocks_The_Entire_Descendant_Subtree()
    {
        var a = await ScanAsync("A", [DirectoryEntryFor("node"), File("node/child.txt", HashA)]);
        var b = await ScanAsync("B", [File("node", HashB)]);

        var reconciler = new Reconciler(new ReconcileOptions());
        var decisions = new List<PathDecision>();
        await foreach (var decision in reconciler.ReconcileAsync(a, b, null, CancellationToken.None))
        {
            decisions.Add(decision);
        }

        Assert.Equal(2, decisions.Count);
        Assert.All(decisions, decision => Assert.Equal(SyncDecision.Unknown, decision.Result.Decision));
        Assert.Contains("整个子树", decisions[0].Result.Reason);
        Assert.Contains("类型冲突子树", decisions[1].Result.Reason);
    }

    [Fact]
    public async Task Decisions_Are_Produced_In_Path_Order_And_Cover_Union()
    {
        var a = await ScanAsync("A", [File("b.txt", HashA), File("a.txt", HashA)]);
        var b = await ScanAsync("B", [File("c.txt", HashA), File("a.txt", HashA)]);
        var baseline = await WriteIndexAsync("base", [File("d.txt", HashA)]);

        var reconciler = new Reconciler(new ReconcileOptions());
        var paths = new List<string>();
        await foreach (var decision in reconciler.ReconcileAsync(a, b, baseline, CancellationToken.None))
        {
            paths.Add(decision.Path.Value);
        }

        Assert.Equal(["a.txt", "b.txt", "c.txt", "d.txt"], paths);
    }

    // ---------------------------------------------------------------- 目录专用判定

    [Fact]
    public async Task Directory_Decision_Does_Not_Compare_Content_Fingerprints()
    {
        // 目录没有可比较的内容摘要：两侧目录即便带不同指纹也不得产生任何动作。
        var a = await ScanAsync("A", [DirectoryEntryWithHash("d", HashA)]);
        var b = await ScanAsync("B", [DirectoryEntryWithHash("d", HashB)]);
        var baseline = await WriteIndexAsync("base-dir-hash", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, baseline, "d");

        Assert.Equal(SyncDecision.NoAction, decision.Result.Decision);
        Assert.False(decision.Result.IsDestructive);
        Assert.False(decision.RequiresAction);
    }

    [Fact]
    public async Task Base_Directory_On_Both_Sides_Produces_No_Action()
    {
        var a = await ScanAsync("A", [DirectoryEntryFor("d")]);
        var b = await ScanAsync("B", [DirectoryEntryFor("d")]);
        var baseline = await WriteIndexAsync("base-dir-both", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, baseline, "d");

        Assert.Equal(SyncDecision.NoAction, decision.Result.Decision);
        Assert.False(decision.Result.IsDestructive);
    }

    [Fact]
    public async Task Base_Directory_Missing_On_Both_Sides_Produces_Remove_Directory_Base()
    {
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", []);
        var baseline = await WriteIndexAsync("base-dir-gone", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, baseline, "d");

        Assert.Equal(SyncDecision.RemoveDirectoryBase, decision.Result.Decision);
        Assert.Null(decision.A?.Fingerprint);
        Assert.Null(decision.B?.Fingerprint);
    }

    [Fact]
    public async Task Base_Directory_With_File_On_One_Side_Produces_Type_Conflict()
    {
        var a = await ScanAsync("A", [File("d", HashA)]);
        var b = await ScanAsync("B", [DirectoryEntryFor("d")]);
        var baseline = await WriteIndexAsync("base-dir-file", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, baseline, "d");

        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
        Assert.True(decision.NeedsAttention);
    }

    [Fact]
    public async Task Directory_Delete_Candidate_Is_Never_Produced_Without_A_Base_Directory()
    {
        // 没有基线目录记录时，单侧目录只是「新增」，绝不产生删除结论。
        var a = await ScanAsync("A", []);
        var b = await ScanAsync("B", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, null, "d");

        Assert.Equal(SyncDecision.CreateDirectoryOnA, decision.Result.Decision);
        Assert.False(decision.Result.IsDestructive);
        Assert.False(decision.CanDelete);
    }

    [Fact]
    public async Task Incomplete_Scan_On_The_Missing_Side_Blocks_Directory_Deletion()
    {
        // 缺失侧观察不完整 → 不得产生删除结论（未观察到 ≠ 不存在）。
        var a = await ScanAsync("A", [], complete: false, failedDirectories: ["d"]);
        var b = await ScanAsync("B", [DirectoryEntryFor("d")]);
        var baseline = await WriteIndexAsync("base-dir-incomplete", [DirectoryEntryFor("d")]);

        var decision = await DecideAsync(a, b, baseline, "d");

        Assert.Equal(SyncDecision.Unknown, decision.Result.Decision);
        Assert.False(decision.CanDelete);
        Assert.False(decision.Result.IsDestructive);
    }
}
