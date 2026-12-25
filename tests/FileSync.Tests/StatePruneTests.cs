using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Cleanup;
using FileSync.Storage.Index;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 任务状态目录瘦身（待办 #31）的门禁。
///
/// 盯四件事：
/// <list type="number">
/// <item>**旧扫描索引会被删**：上一轮 / 上上轮的产物不再无限堆积；</item>
/// <item>**在用的不会被删**：续扫要用的部分索引（有 checkpoint 指着它）受保护，
///       刚写完的（可能正被预览流程读）也受保护；</item>
/// <item>**超上限按最旧清**：状态目录总量有上限，清理有顺序；</item>
/// <item>**只删自己生成的 + 写审计**：不认识的文件一律不动，删了什么进 journal。</item>
/// </list>
/// </summary>
public sealed class StatePruneTests : IDisposable
{
    private const string TaskId = "prune";

    private readonly string _root;

    public StatePruneTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-prune-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 常规清理

    [Fact]
    public async Task 旧扫描索引_下一轮开头被删()
    {
        var index = WriteIndex("a", "11111111111111111111111111111111", 4096, hoursOld: 2);

        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root, MinimumAge = TimeSpan.Zero });

        Assert.False(File.Exists(index));
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(4096, result.DeletedBytes);
        Assert.Equal(StateArtifactKind.ScanIndex, result.Deleted[0].Kind);
        Assert.Equal(StateArtifactPruner.ReasonStaleIndex, result.Deleted[0].Reason);
    }

    [Fact]
    public async Task 两侧索引目录里的旧索引_都被删()
    {
        var a = WriteIndex("a", "11111111111111111111111111111111", 128, hoursOld: 3);
        var b = WriteIndex("b", "22222222222222222222222222222222", 128, hoursOld: 3);

        await PruneAsync(new StatePruneOptions { DataRoot = _root, MinimumAge = TimeSpan.Zero });

        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
    }

    [Fact]
    public async Task 续扫要用的部分索引_受保护不被删()
    {
        var partial = WriteIndex("a", "33333333333333333333333333333333", 512, hoursOld: 5);

        // checkpoint 指着它 → 续扫要用 → 受保护。
        await ScanCheckpoint.WriteAsync(
            Path.Combine(_root, "scans", "a", "scan.ckpt"),
            new ScanCheckpointData
            {
                EpochId = Guid.Parse("33333333333333333333333333333333"),
                EndpointId = "endpoint-a",
                RootIdentity = "root-a",
                NameComparison = "OrdinalIgnoreCase",
                ScannerVersion = "1.1",
                PartialIndexFileName = Path.GetFileName(partial),
                ObservedEntryCount = 3,
                CompletedDirectoryCount = 1,
                CompletedDirectoryPrefix = [string.Empty],
            },
            CancellationToken.None);

        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root, MinimumAge = TimeSpan.Zero });

        Assert.True(File.Exists(partial));
        Assert.Equal(0, result.DeletedCount);
        Assert.Contains(partial, result.Skipped);
    }

    [Fact]
    public async Task checkpoint_本身永远不被删()
    {
        var checkpoint = Path.Combine(_root, "scans", "a", "scan.ckpt");
        await ScanCheckpoint.WriteAsync(
            checkpoint,
            new ScanCheckpointData
            {
                EndpointId = "endpoint-a",
                PartialIndexFileName = "scan-33333333333333333333333333333333.idx",
                ObservedEntryCount = 1,
                CompletedDirectoryCount = 1,
                CompletedDirectoryPrefix = [string.Empty],
            },
            CancellationToken.None);

        await PruneAsync(new StatePruneOptions { DataRoot = _root, MinimumAge = TimeSpan.Zero });

        Assert.True(File.Exists(checkpoint));
    }

    [Fact]
    public async Task 刚写完的索引_视为在用_不动()
    {
        var index = WriteIndex("a", "44444444444444444444444444444444", 256, hoursOld: 0);

        // 默认门槛 10 分钟：刚写出来的东西一律当「在用」。
        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root });

        Assert.True(File.Exists(index));
        Assert.Equal(0, result.DeletedCount);
    }

    // ---------------------------------------------------------------- 总量上限

    [Fact]
    public async Task 总量超上限_按最旧先清()
    {
        var oldest = WritePlan("11111111111111111111111111111111", 1000, hoursOld: 5);
        var middle = WritePlan("22222222222222222222222222222222", 1000, hoursOld: 3);
        var newest = WritePlan("33333333333333333333333333333333", 1000, hoursOld: 1);

        // 另有一个不是候选的文件（journal）：它占着空间但不许被删。
        var journal = Path.Combine(_root, "journal", "state.log");
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        await File.WriteAllTextAsync(journal, new string('x', 1000));

        // 上限 2500 字节：总量 4000 → 删掉最旧的计划（1000）后还剩 3000，仍超 → 再删一个（1000）→ 2000 ≤ 2500。
        var result = await PruneAsync(new StatePruneOptions
        {
            DataRoot = _root,
            MinimumAge = TimeSpan.Zero,
            MaxTotalBytes = 2500,
        });

        Assert.True(result.OverLimitBefore);
        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(middle));
        Assert.True(File.Exists(newest));
        Assert.True(File.Exists(journal));
        Assert.False(result.LimitStillExceeded);
    }

    [Fact]
    public async Task 总量没超上限_计划文件不被删()
    {
        var plan = WritePlan("11111111111111111111111111111111", 1000, hoursOld: 5);

        var result = await PruneAsync(new StatePruneOptions
        {
            DataRoot = _root,
            MinimumAge = TimeSpan.Zero,
            MaxTotalBytes = StatePruneOptions.DefaultMaxTotalBytes,
        });

        Assert.True(File.Exists(plan));
        Assert.False(result.OverLimitBefore);
        Assert.Equal(0, result.DeletedCount);
    }

    [Fact]
    public async Task 清理后仍超上限_如实报告()
    {
        // 一个不是候选的大文件：清无可清 → 仍然超限（如实报告，不假装达标）。
        var big = Path.Combine(_root, "snapshots", "base.idx");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        await File.WriteAllTextAsync(big, new string('x', 4096));

        var result = await PruneAsync(new StatePruneOptions
        {
            DataRoot = _root,
            MinimumAge = TimeSpan.Zero,
            MaxTotalBytes = 1024,
        });

        Assert.True(result.OverLimitBefore);
        Assert.True(result.LimitStillExceeded);
        Assert.True(File.Exists(big));
    }

    // ---------------------------------------------------------------- 只删自己生成的

    [Fact]
    public async Task 不认识的文件_一律不动()
    {
        var notes = Path.Combine(_root, "notes.txt");
        await File.WriteAllTextAsync(notes, "用户的文件");

        var foreignPlan = Path.Combine(_root, "plans", "keep-me.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(foreignPlan)!);
        await File.WriteAllTextAsync(foreignPlan, "别的工具写的");

        var foreignIndex = Path.Combine(_root, "scans", "a", "scan-notanepoch.idx");
        Directory.CreateDirectory(Path.GetDirectoryName(foreignIndex)!);
        await File.WriteAllTextAsync(foreignIndex, "不是我们写的");

        var result = await PruneAsync(new StatePruneOptions
        {
            DataRoot = _root,
            MinimumAge = TimeSpan.Zero,
            MaxTotalBytes = 1,
        });

        Assert.True(File.Exists(notes));
        Assert.True(File.Exists(foreignPlan));
        Assert.True(File.Exists(foreignIndex));
        Assert.Equal(0, result.DeletedCount);
    }

    [Fact]
    public async Task 溢写段_属于自己生成的产物_会被清()
    {
        var spill = Path.Combine(_root, "scans", "spill", "a", "run-1-2-000003.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(spill)!);
        await File.WriteAllTextAsync(spill, new string('x', 512));
        File.SetLastWriteTimeUtc(spill, DateTime.UtcNow.AddHours(-3));

        var result = await PruneAsync(new StatePruneOptions
        {
            DataRoot = _root,
            MinimumAge = TimeSpan.Zero,
            MaxTotalBytes = 100,
        });

        Assert.False(File.Exists(spill));
        Assert.Equal(StateArtifactKind.SpillRun, result.Deleted[0].Kind);
    }

    // ---------------------------------------------------------------- 审计

    [Fact]
    public async Task 每个被删的文件_都有审计记录()
    {
        var journalPath = Path.Combine(_root, "journal", "state.log");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);

        using var store = new JournalStateStore(journalPath);
        await store.InitializeAsync(CancellationToken.None);

        var index = WriteIndex("a", "55555555555555555555555555555555", 777, hoursOld: 4);

        var result = await StateArtifactPruner.PruneAsync(
            new StatePruneOptions { DataRoot = _root, MinimumAge = TimeSpan.Zero },
            store,
            TaskId,
            CancellationToken.None);

        Assert.Equal(1, result.DeletedCount);

        var records = new List<StateRecord>();
        var reader = new JournalReader(journalPath);
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            records.Add(record);
        }

        var pruned = Assert.Single(records, r => r.Type == StateRecordType.StateArtifactPruned);

        using var document = JsonDocument.Parse(pruned.Payload);
        var root = document.RootElement;
        Assert.Equal(index, root.GetProperty("Path").GetString());
        Assert.Equal("ScanIndex", root.GetProperty("Kind").GetString());
        Assert.Equal(777, root.GetProperty("Bytes").GetInt64());
        Assert.Equal(StateArtifactPruner.ReasonStaleIndex, root.GetProperty("Reason").GetString());
        Assert.Equal(TaskId, pruned.TaskId);
    }

    [Fact]
    public async Task 审计记录_压缩后必须保留()
    {
        // 「删了就没证据了」：清理记录属于 NeverDrop，压缩不许把它吃掉。
        var journalPath = Path.Combine(_root, "journal", "state.log");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);

        using (var store = new JournalStateStore(journalPath))
        {
            await store.InitializeAsync(CancellationToken.None);

            WriteIndex("a", "66666666666666666666666666666666", 128, hoursOld: 4);

            await StateArtifactPruner.PruneAsync(
                new StatePruneOptions { DataRoot = _root, MinimumAge = TimeSpan.Zero },
                store,
                TaskId,
                CancellationToken.None);
        }

        var compacted = await JournalCompactor.CompactAsync(journalPath, TaskId, CancellationToken.None);

        var records = new List<StateRecord>();
        var reader = new JournalReader(journalPath);
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            records.Add(record);
        }

        Assert.Contains(records, r => r.Type == StateRecordType.StateArtifactPruned);
        Assert.True(compacted.Performed || records.Count > 0);
    }

    // ---------------------------------------------------------------- 引擎接线

    [Fact]
    public async Task 引擎跑两轮_上一轮的扫描索引被删掉()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"filesync-prune-e2e-{Guid.NewGuid():N}");
        var rootA = Path.Combine(basePath, "A");
        var rootB = Path.Combine(basePath, "B");
        var state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(state);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(rootA, "a.txt"), "alpha");

            var endpointA = WindowsFileSystemEndpoint.CreateProbed(rootA, resolveFileIds: false, stateRootPath: state);
            var endpointB = WindowsFileSystemEndpoint.CreateProbed(rootB, resolveFileIds: false, stateRootPath: state);

            var task = new SyncTask
            {
                TaskId = "prune-e2e",
                Name = "prune-e2e",
                EndpointA = endpointA,
                EndpointB = endpointB,
                Direction = SyncDirection.TwoWay,
                ConflictPolicy = ConflictPolicy.KeepBoth,
            };

            using var workspace = TaskWorkspace.Create(state, task);

            // 门槛设成 0：测试要看到「下一轮开头就清掉上一轮的索引」。
            var options = workspace.BuildEngineOptions(runStartupSequence: false) with
            {
                StatePrune = new StatePruneOptions { DataRoot = state, MinimumAge = TimeSpan.Zero },
            };

            var first = await new SyncEngine(options)
                .RunAsync(task, workspace.Journal, workspace.BaseStore, CancellationToken.None);

            var scanA = Path.Combine(state, "scans", "a");
            var scanB = Path.Combine(state, "scans", "b");

            Assert.Single(Directory.GetFiles(scanA, "scan-*.idx"));
            Assert.Single(Directory.GetFiles(scanB, "scan-*.idx"));

            var second = await new SyncEngine(options)
                .RunAsync(task, workspace.Journal, workspace.BaseStore, CancellationToken.None);

            // 第二轮开头把第一轮的索引清掉了：每侧只剩本轮那一份。
            Assert.Single(Directory.GetFiles(scanA, "scan-*.idx"));
            Assert.Single(Directory.GetFiles(scanB, "scan-*.idx"));

            Assert.NotNull(second.StatePrune);
            Assert.Equal(2, second.StatePrune!.DeletedCount);
            Assert.Equal(StateArtifactPruner.ReasonStaleIndex, second.StatePrune.Deleted[0].Reason);

            // 计划文件按「总量上限」清，不在常规清理范围里：两轮各留一份（取证用）。
            Assert.Equal(2, Directory.GetFiles(Path.Combine(state, "plans"), "plan-*.plan").Length);

            Assert.NotNull(first.StatePrune);
        }
        finally
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(basePath))
                    {
                        Directory.Delete(basePath, recursive: true);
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
        }
    }

    // ---------------------------------------------------------------- 数量上限（L6）

    [Fact]
    public async Task 每侧索引数量超上限_保留最新三份_更旧的即使新鲜也清()
    {
        // 5 份都在年龄门槛内（模拟高频轮次）：常规清理动不了它们，数量上限必须能兜住。
        var paths = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            paths.Add(WriteIndex("a", i.ToString("X").PadLeft(32, '0'), 128, minutesOld: i));
        }

        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root });

        // 保留最新 3 份（minutesOld 1/2/3），清掉更旧的 2 份。
        Assert.True(File.Exists(paths[0]));
        Assert.True(File.Exists(paths[1]));
        Assert.True(File.Exists(paths[2]));
        Assert.False(File.Exists(paths[3]));
        Assert.False(File.Exists(paths[4]));
        Assert.Equal(2, result.DeletedCount);
        Assert.All(result.Deleted, d => Assert.Equal(StateArtifactPruner.ReasonCountCap, d.Reason));
        Assert.All(result.Deleted, d => Assert.Equal(StateArtifactKind.ScanIndex, d.Kind));
    }

    [Fact]
    public async Task 数量上限_每侧独立计数()
    {
        for (var i = 1; i <= 5; i++)
        {
            WriteIndex("a", i.ToString("X").PadLeft(32, '0'), 128, minutesOld: i);
        }

        for (var i = 1; i <= 2; i++)
        {
            WriteIndex("b", (i + 10).ToString("X").PadLeft(32, '0'), 128, minutesOld: i);
        }

        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root });

        // a 侧清 2 份；b 侧 2 ≤ 3 一份不动。
        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_root, "scans", "a"), "scan-*.idx").Length);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "scans", "b"), "scan-*.idx").Length);
    }

    [Fact]
    public async Task checkpoint保护的部分索引_不参与数量上限也不被清()
    {
        var partial = WriteIndex("a", "33333333333333333333333333333333", 512, hoursOld: 5);
        await ScanCheckpoint.WriteAsync(
            Path.Combine(_root, "scans", "a", "scan.ckpt"),
            new ScanCheckpointData
            {
                EpochId = Guid.Parse("33333333333333333333333333333333"),
                EndpointId = "endpoint-a",
                RootIdentity = "root-a",
                NameComparison = "OrdinalIgnoreCase",
                ScannerVersion = "1.1",
                PartialIndexFileName = Path.GetFileName(partial),
                ObservedEntryCount = 3,
                CompletedDirectoryCount = 1,
                CompletedDirectoryPrefix = [string.Empty],
            },
            CancellationToken.None);

        for (var i = 1; i <= 3; i++)
        {
            WriteIndex("a", i.ToString("X").PadLeft(32, '0'), 128, minutesOld: i);
        }

        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root });

        // 受保护的部分索引不算进 N：3 份普通索引都在上限内，一份不删；部分索引照旧受保护。
        Assert.True(File.Exists(partial));
        Assert.Equal(0, result.DeletedCount);
    }

    [Fact]
    public async Task 计划数量超上限_保留最新五个_整组清含临时段()
    {
        var ids = new List<string>();
        for (var i = 1; i <= 7; i++)
        {
            ids.Add(i.ToString("X").PadLeft(32, '0'));
            WritePlan(ids[^1], 1000, hoursOld: 8 - i);
        }

        // 最旧那个计划还留着一个 .dir-delete 临时段：整组清，不能只删正式文件留下孤儿段。
        var oldestTemp = Path.Combine(_root, "plans", $"plan-{ids[0]}.plan.dir-delete");
        Directory.CreateDirectory(Path.GetDirectoryName(oldestTemp)!);
        await File.WriteAllTextAsync(oldestTemp, "temp");
        File.SetLastWriteTimeUtc(oldestTemp, DateTime.UtcNow.AddHours(-8));

        var result = await PruneAsync(new StatePruneOptions { DataRoot = _root });

        // 保留最新 5 个计划，清掉最旧 2 个（含临时段）。
        Assert.False(File.Exists(Path.Combine(_root, "plans", $"plan-{ids[0]}.plan")));
        Assert.False(File.Exists(oldestTemp));
        Assert.False(File.Exists(Path.Combine(_root, "plans", $"plan-{ids[1]}.plan")));
        for (var i = 2; i < 7; i++)
        {
            Assert.True(File.Exists(Path.Combine(_root, "plans", $"plan-{ids[i]}.plan")));
        }

        Assert.Equal(3, result.DeletedCount);
        Assert.All(result.Deleted, d => Assert.Equal(StateArtifactPruner.ReasonCountCap, d.Reason));
    }

    [Fact]
    public async Task 数量上限设零_退回只按总量与常规清理()
    {
        for (var i = 1; i <= 5; i++)
        {
            WriteIndex("a", i.ToString("X").PadLeft(32, '0'), 128, minutesOld: i);
        }

        var stale = WriteIndex("a", "F0000000000000000000000000000000", 128, hoursOld: 2);

        var result = await PruneAsync(new StatePruneOptions
        {
            DataRoot = _root,
            MaxScanIndexesPerSide = 0,
            MaxPlanFiles = 0,
        });

        // 上限关掉：常规清理仍删旧索引（stale），年龄门槛内的一律不动（旧行为）。
        Assert.False(File.Exists(stale));
        Assert.Equal(StateArtifactPruner.ReasonStaleIndex, result.Deleted[0].Reason);
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(5, Directory.GetFiles(Path.Combine(_root, "scans", "a"), "scan-*.idx").Length);
    }

    // ---------------------------------------------------------------- 辅助

    private Task<StatePruneResult> PruneAsync(StatePruneOptions options) =>
        StateArtifactPruner.PruneAsync(options, null, TaskId, CancellationToken.None);

    private string WriteIndex(string side, string epoch, int size, int hoursOld = 0, int minutesOld = 0)
    {
        var directory = Path.Combine(_root, "scans", side);
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, $"scan-{epoch}.idx");
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursOld).AddMinutes(-minutesOld));

        return path;
    }

    private string WritePlan(string id, int size, int hoursOld)
    {
        var directory = Path.Combine(_root, "plans");
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, $"plan-{id}.plan");
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursOld));

        return path;
    }
}
