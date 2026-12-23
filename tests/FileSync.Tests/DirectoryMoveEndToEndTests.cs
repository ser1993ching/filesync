using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 改名就地搬移**阶段 2：目录整棵搬**的**端到端**行为（真 NTFS 两端 + 真实引擎）。
///
/// 与 <see cref="DirectoryMoveTests"/> 的分工：那一类用手写计划项守改写层 / 执行层 / 恢复器；
/// 本类走完整链路（扫描 → 改名配对 → 三方判定 → Planner → RenameMoveRewriter → Executor → 基线），
/// 守住：
/// <list type="number">
/// <item>整棵目录改名后，对端是**一次整棵目录搬**（不许改内容、不许重传、不许动回收区）；</item>
/// <item>目录里只要有一个成员内容对不上，**整组退回文件级**（DirectoryMoveCount 必须为 0）；</item>
/// <item>搬完后的下一轮必须**自动收敛**（不再有搬移、不再有复制）。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class DirectoryMoveEndToEndTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    public DirectoryMoveEndToEndTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-dirmove-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        _task = new SyncTask
        {
            TaskId = "task-dirmove",
            Name = "dirmove",
            EndpointA = LocalEndpoint(_rootA),
            EndpointB = LocalEndpoint(_rootB),
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);
    }

    public void Dispose()
    {
        _workspace.Dispose();

        var basePath = Path.GetDirectoryName(_rootA)!;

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

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 整棵目录改名：对端一次整棵搬（文件身份不变），回收区为空，下一轮自动收敛。
    /// </summary>
    [Fact]
    public async Task 整棵目录改名_对端一次整棵搬_身份不变_回收区为空_下一轮收敛()
    {
        WriteFile(_rootA, "photos/2024/a.txt", "aaa");
        WriteFile(_rootA, "photos/2024/b.txt", "bbb");
        WriteFile(_rootA, "photos/2024/sub/c.txt", "ccc");
        await RunAsync();

        Assert.True(FileExistsB("photos/2024/a.txt"));
        Assert.True(FileExistsB("photos/2024/b.txt"));
        Assert.True(FileExistsB("photos/2024/sub/c.txt"));

        var identityBefore = await _task.EndpointB.GetFileIdentityAsync(
            RelativePath.Parse("photos/2024/a.txt"),
            CancellationToken.None);
        Assert.False(string.IsNullOrEmpty(identityBefore));

        // 现场动作：整棵目录改名（真 NTFS Directory.Move）。
        Directory.Move(PathA("photos"), PathA("pics"));

        var result = await RunAsync();

        Assert.Equal(1, result.Plan.MoveCount);
        Assert.Equal(1, result.Plan.DirectoryMoveCount);
        Assert.Equal(0, result.Plan.CopyCount);
        Assert.Equal(1, result.Plan.ItemCount);

        Assert.True(Directory.Exists(PathB("pics")));
        Assert.False(Directory.Exists(PathB("photos")));
        Assert.Equal("aaa", File.ReadAllText(PathB("pics/2024/a.txt")));
        Assert.Equal("bbb", File.ReadAllText(PathB("pics/2024/b.txt")));
        Assert.Equal("ccc", File.ReadAllText(PathB("pics/2024/sub/c.txt")));

        // ★ 身份不变 = 同一个文件被整棵搬走了（没被复制过）。
        var identityAfter = await _task.EndpointB.GetFileIdentityAsync(
            RelativePath.Parse("pics/2024/a.txt"),
            CancellationToken.None);
        Assert.Equal(identityBefore, identityAfter);

        // 回收区一条都没有。
        Assert.Equal(0, RecycleFileCount());

        // 下一轮自动收敛：不再有搬移，也不再有复制。
        var second = await RunAsync();
        Assert.Equal(0, second.Plan.MoveCount);
        Assert.Equal(0, second.Plan.DirectoryMoveCount);
        Assert.Equal(0, second.Plan.CopyCount);
    }

    /// <summary>
    /// 目录里有一个成员「改名 + 改内容」：整组放弃，退回文件级（DirectoryMoveCount 必须为 0），
    /// 但结果仍然正确——新的内容同步过去，旧路径不残留。
    /// </summary>
    [Fact]
    public async Task 目录里有一个成员内容不同源_不整棵搬_退回文件级但结果正确()
    {
        WriteFile(_rootA, "photos/2024/a.txt", "aaa");
        WriteFile(_rootA, "photos/2024/b.txt", "旧内容");
        await RunAsync();

        Assert.True(FileExistsB("photos/2024/b.txt"));

        // 现场动作：整棵目录改名 + 同时改了其中一个成员的内容。
        Directory.Move(PathA("photos"), PathA("pics"));
        WriteFile(_rootA, "pics/2024/b.txt", "新内容，比原来长一些");

        var result = await RunAsync();

        Assert.Equal(0, result.Plan.DirectoryMoveCount);
        Assert.Equal(1, result.Plan.MoveCount);

        // 两份复制项变成 1 项文件级 Move + 1 项 Copy。
        Assert.Equal(1, result.Plan.CopyCount);

        Assert.True(Directory.Exists(PathB("pics")));
        Assert.False(Directory.Exists(PathB("photos")));
        Assert.Equal("aaa", File.ReadAllText(PathB("pics/2024/a.txt")));
        Assert.Equal("新内容，比原来长一些", File.ReadAllText(PathB("pics/2024/b.txt")));

        Assert.Equal(0, RecycleFileCount());

        // 下一轮同样收敛。
        var second = await RunAsync();
        Assert.Equal(0, second.Plan.MoveCount);
        Assert.Equal(0, second.Plan.DirectoryMoveCount);
        Assert.Equal(0, second.Plan.CopyCount);
    }

    // ---------------------------------------------------------------- 辅助

    private WindowsFileSystemEndpoint LocalEndpoint(string root) =>
        new(
            new EndpointDescriptor
            {
                EndpointId = "LocalNtfs:" + root,
                Kind = EndpointKind.LocalNtfs,
                OriginalRootPath = root,
                CanonicalRootPath = root,
                FileSystemType = "NTFS",
                ServerIdentity = Path.GetPathRoot(root)!,
                RootIdentity = "dirmove-test",
                StateRootPath = _state,
                Comparison = PathComparisonRules.WindowsNtfs,
                Timestamps = new TimestampSemantics(TimestampPrecision.Nanosecond, true, false),
                FileIdentity = new FileIdentitySemantics(IsStable: true, Scope: "卷", SurvivesRestart: false),
                Capabilities = EndpointCapabilities.StableFileId
                    | EndpointCapabilities.SameDirectoryRename
                    | EndpointCapabilities.AtomicCreate
                    | EndpointCapabilities.AtomicReplace,
                CapabilityVersion = 1,
            },
            resolveFileIds: true);

    private Task<SyncRunResult> RunAsync() =>
        new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

    private string PathA(string relativePath) => Path.Combine(_rootA, relativePath);

    private string PathB(string relativePath) => Path.Combine(_rootB, relativePath);

    private bool FileExistsB(string relativePath) => File.Exists(PathB(relativePath));

    private int RecycleFileCount()
    {
        var recycle = Path.Combine(_state, ReservedPaths.RecycleDirectoryName);

        return Directory.Exists(recycle)
            ? Directory.EnumerateFiles(recycle, "*", SearchOption.AllDirectories).Count()
            : 0;
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }
}
