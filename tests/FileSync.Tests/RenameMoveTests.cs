using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 「改名就地搬移」的**端到端**行为（真 NTFS 两端 + 真实引擎）。
///
/// 与 <see cref="RenameSyncTests"/> 的分工：那一类守的是「改名不产生回收区副本」
/// （判定层的行为），本类守的是「改名**不再重传内容**」这一层：
///
/// <list type="number">
/// <item>改名后对端是**原地改名**（同一个文件，身份不变）—— 不是「复制一份 + 删旧的」；</item>
/// <item>「改名 + 同时改内容」时**不许搬**（内容不同源）—— 必须退回复制 + 永久删；</item>
/// <item>搬移不产生回收区副本。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class RenameMoveTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    public RenameMoveTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-move-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        _task = new SyncTask
        {
            TaskId = "task-move",
            Name = "move",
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
    /// 改名后对端是**同一个文件改了名**（文件身份不变），不是「复制一份 + 删旧的」。
    ///
    /// 这是「不重传内容」最硬的证据：复制出来的新文件必然是**新身份**。
    /// </summary>
    [Fact]
    public async Task 改名后对端是原地改名_文件身份不变_没有重传内容()
    {
        WriteFile(_rootA, "old.txt", "内容不变");
        await RunAsync();

        Assert.True(FileExistsB("old.txt"), "首轮必须把文件同步到 B。");

        // 对端旧文件的身份（搬移之后应当还是它）。
        var identityBefore = await _task.EndpointB.GetFileIdentityAsync(RelativePath.Parse("old.txt"), CancellationToken.None);
        Assert.False(string.IsNullOrEmpty(identityBefore));

        // 现场动作：改名。
        File.Move(PathA("old.txt"), PathA("new.txt"));

        var result = await RunAsync();

        Assert.Equal(1, result.Plan.MoveCount);
        Assert.True(FileExistsB("new.txt"));
        Assert.False(FileExistsB("old.txt"));
        Assert.Equal("内容不变", File.ReadAllText(PathB("new.txt")));

        // ★ 身份不变 = 同一个文件被改了名（没被复制过）。
        var identityAfter = await _task.EndpointB.GetFileIdentityAsync(RelativePath.Parse("new.txt"), CancellationToken.None);
        Assert.Equal(identityBefore, identityAfter);

        // 回收区一条都没有。
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 「改名 + 同时改内容」时**不许搬**。
    ///
    /// ### 为什么
    ///
    /// 改名配对证明的是「同一份文件换了位置」，**不是「内容相同」**。
    /// 内容变了还去搬，对端旧内容就留在新名字下 → 下一轮被当成「已同步」→ 静默数据错位。
    /// 所以内容不同源必须退回「复制 + 永久删」。
    /// </summary>
    [Fact]
    public async Task 改名同时改了内容_不搬移_退回复制加永久删()
    {
        WriteFile(_rootA, "old.txt", "原始内容");
        await RunAsync();

        Assert.True(FileExistsB("old.txt"), "首轮必须把文件同步到 B。");

        // 现场动作：改名 **并且** 改内容。
        File.Move(PathA("old.txt"), PathA("new.txt"));
        File.WriteAllText(PathA("new.txt"), "改过的内容，更长一些");

        var result = await RunAsync();

        // ★ 不搬移（内容不同源）。
        Assert.Equal(0, result.Plan.MoveCount);
        Assert.Equal(1, result.Plan.CopyCount);

        // 新内容必须到位（退回复制的效果）。
        Assert.True(FileExistsB("new.txt"));
        Assert.Equal("改过的内容，更长一些", File.ReadAllText(PathB("new.txt")));

        // 旧副本被永久删掉（改名清理不进回收区）。
        Assert.False(FileExistsB("old.txt"));
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 挪进子文件夹同样是「搬名」：每个文件一次搬名，不重传内容。
    /// </summary>
    [Fact]
    public async Task 挪进子文件夹_对端原地改名_文件身份不变()
    {
        WriteFile(_rootA, "a.txt", "内容不变");
        await RunAsync();

        var identityBefore = await _task.EndpointB.GetFileIdentityAsync(RelativePath.Parse("a.txt"), CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(_rootA, "2026"));
        File.Move(PathA("a.txt"), PathA(Path.Combine("2026", "a.txt")));

        var result = await RunAsync();

        Assert.Equal(1, result.Plan.MoveCount);
        Assert.True(FileExistsB(Path.Combine("2026", "a.txt")));
        Assert.False(FileExistsB("a.txt"));

        var identityAfter = await _task.EndpointB.GetFileIdentityAsync(
            RelativePath.Parse(Path.Combine("2026", "a.txt")), CancellationToken.None);

        Assert.Equal(identityBefore, identityAfter);
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 源端在**扫描之后**被改（长度一样、修改时间还原成扫描那一刻）→ 这一轮仍然搬，
    /// 搬过去的是**旧内容**；但**下一轮**会把新内容同步过去 —— 不丢数据。
    ///
    /// ### 这是什么
    ///
    /// 搬移在目标端改名，源端只读不动，所以源端复核只做到**元数据级**
    /// （长度 + 修改时间 + 文件身份）。同长度、同修改时间的内容改动
    /// （只有完整摘要能发现的那种）拦不住 —— 这是本特性刻意接受的取舍。
    ///
    /// 本测试是那个取舍的兜底证明：拦不住不等于丢数据 ——
    /// 基线记的仍然是「目标端持有扫描时那份」（所以不会误判成已同步），
    /// 下一轮三方判定看到「源端变了、目标端没变」就把新内容同步过去。
    /// </summary>
    [Fact]
    public async Task 源端在扫描后被改_这一轮搬的是旧内容_下一轮自动同步新内容()
    {
        WriteFile(_rootA, "old.txt", "内容不变");
        await RunAsync();

        Assert.True(FileExistsB("old.txt"), "首轮必须把文件同步到 B。");

        // 改名 → 下一轮会识别成改名（计划里是一条搬移项）。
        File.Move(PathA("old.txt"), PathA("new.txt"));

        // 只出计划，不执行（相当于用户还没点「执行」）。
        var preview = await new SyncEngine(_workspace.BuildEngineOptions(previewOnly: true, runStartupSequence: false))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.Equal(1, preview.Plan.MoveCount);

        // ★ 现场动作：源端被**就地**改了 —— 长度一样（都是 12 字节）、修改时间还原成扫描那一刻。
        //    这是最刁钻的一种改动：只有完整摘要能发现它，而源端现在只查元数据。
        var sourcePath = PathA("new.txt");
        File.WriteAllText(sourcePath, "内容已改");
        File.SetLastWriteTimeUtc(sourcePath, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        // 执行刚才那份计划（「用户批了预览之后、执行之前文件变了」）。
        var execution = await new Executor(new ExecutionOptions()).ExecuteAsync(
            _task, preview.PlanPath, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.Equal(1, execution.SucceededCount);
        Assert.False(FileExistsB("old.txt"));
        Assert.True(FileExistsB("new.txt"));

        // 这一轮搬过去的是**旧内容**（目标端搬的是它自己那份旧文件）。
        Assert.Equal("内容不变", File.ReadAllText(PathB("new.txt")));

        // ★ 下一轮：源端的新内容必须自动同步过去（自愈，不丢数据）。
        await RunAsync();

        Assert.Equal("内容已改", File.ReadAllText(PathB("new.txt")));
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
                RootIdentity = "move-test",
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
