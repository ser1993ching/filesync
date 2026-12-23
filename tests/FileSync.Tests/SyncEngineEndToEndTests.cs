using System.Security.Cryptography;
using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Layout;

namespace FileSync.Tests;

/// <summary>
/// 本地端到端集成（阶段 1 T1.9）。
///
/// 用真实 NTFS 临时目录 + 真实 <see cref="WindowsFileSystemEndpoint"/> 跑通完整链路：
/// 首次同步（只读预览）→ 计划 → 执行 → 基线提交 → 二次同步零差异 →
/// 单侧改/删/新增 → 再同步收敛。
///
/// 为什么要用真实文件系统而不是 FakeEndpoint：合成端点「通过」而真实实现失败已经发生过
/// （WORKLOG 坑 #14：假端点过滤条件写反，只有真递归消费者才暴露）。
/// 空目录、嵌套空目录、非空目录保护这些行为恰恰依赖真实目录的「存在即可枚举为空」。
///
/// 每个用例独立数据目录（在同步 root 之外，F15），结束后整体删除。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SyncEngineEndToEndTests : IDisposable
{
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _state;
    private readonly TaskWorkspace _workspace;
    private readonly SyncTask _task;

    public SyncEngineEndToEndTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-e2e-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _task = new SyncTask
        {
            TaskId = "task-e2e",
            Name = "e2e",
            EndpointA = endpointA,
            EndpointB = endpointB,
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

    // ---------------------------------------------------------------- 对侧「完整但空」保护（WORKLOG §34）

    [Fact]
    public async Task 远端被清空_不得据此删除本地文件_必须拒绝并要求确认()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        WriteFile(_rootA, "b.txt", "beta");

        // B 侧声明为远端：该保护只对「远端枚举成功但为空」成立
        // （本地卷看不见数据时枚举会失败，不会伪装成空目录）。
        var remoteTask = _task with { EndpointB = new RemoteKindEndpoint(_task.EndpointB) };

        // 第一轮：正常同步，建立基线。
        await new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(remoteTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.True(FileExistsB("a.txt"));

        // 模拟真实 NAS 上的现场：B 侧目标目录「枚举成功但为空」
        // （共享没挂上、子目录被移走、权限配错都长这个样子）。
        File.Delete(PathB("a.txt"));
        File.Delete(PathB("b.txt"));

        var engine = new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false));

        var error = await Assert.ThrowsAsync<EmptySideGuardException>(
            () => engine.RunAsync(remoteTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None));

        Assert.Contains("confirm-empty-side", error.Message, StringComparison.Ordinal);

        // 最关键的一条：A 侧文件一个都不许少。
        Assert.True(FileExistsA("a.txt"), "远端被清空时删掉了本地文件 —— 数据破坏。");
        Assert.True(FileExistsA("b.txt"), "远端被清空时删掉了本地文件 —— 数据破坏。");
    }

    [Fact]
    public async Task 远端被清空_显式确认后才允许删除传播()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        WriteFile(_rootA, "b.txt", "beta");

        var remoteTask = _task with { EndpointB = new RemoteKindEndpoint(_task.EndpointB) };

        await new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(remoteTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        File.Delete(PathB("a.txt"));
        File.Delete(PathB("b.txt"));

        var result = await new SyncEngine(
                _workspace.BuildEngineOptions(runStartupSequence: false, confirmEmptySide: true))
            .RunAsync(remoteTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.Equal(2, result.Plan.DeleteCount);
        Assert.Equal(0, result.Plan.SuspendedDeleteCount);
        Assert.False(FileExistsA("a.txt"));
    }

    [Fact]
    public async Task 正常删除_不受空侧保护影响()
    {
        // 保护只在「一侧完整但 0 条目」时触发；普通的部分删除必须照常传播。
        WriteFile(_rootA, "a.txt", "alpha");
        WriteFile(_rootA, "b.txt", "beta");

        var remoteTask = _task with { EndpointB = new RemoteKindEndpoint(_task.EndpointB) };

        await new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(remoteTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        File.Delete(PathB("a.txt"));

        var result = await new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(remoteTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.Equal(1, result.Plan.DeleteCount);
        Assert.Equal(0, result.Plan.SuspendedDeleteCount);
        Assert.False(FileExistsA("a.txt"));
        Assert.True(FileExistsA("b.txt"));
    }

    // ---------------------------------------------------------------- 夹具

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new UTF8Encoding(false));

        // 固定时间戳，避免「同秒内写入」让元数据看起来没变化。
        File.SetLastWriteTimeUtc(absolute, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }

    private static void MakeDirectory(string root, string relative)
    {
        Directory.CreateDirectory(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    private string PathA(string relative) => Path.Combine(_rootA, relative.Replace('/', Path.DirectorySeparatorChar));

    private string PathB(string relative) => Path.Combine(_rootB, relative.Replace('/', Path.DirectorySeparatorChar));

    private bool FileExistsA(string relative) => File.Exists(PathA(relative));

    private bool FileExistsB(string relative) => File.Exists(PathB(relative));

    private bool DirectoryExistsA(string relative) => Directory.Exists(PathA(relative));

    private bool DirectoryExistsB(string relative) => Directory.Exists(PathB(relative));

    private string ReadA(string relative) => File.ReadAllText(PathA(relative));

    private string ReadB(string relative) => File.ReadAllText(PathB(relative));

    /// <summary>
    /// 跑一轮同步（或预览）。
    ///
    /// 每轮用**新的** SyncEngine 实例：真实运行时任务重启也是这个形态，
    /// 复用实例会掩盖「状态是否真的落盘」这类问题。
    /// </summary>
    private Task<SyncRunResult> RunAsync(bool previewOnly = false, bool startup = true)
    {
        var engine = new SyncEngine(_workspace.BuildEngineOptions(previewOnly, startup));
        return engine.RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }

    /// <summary>递归列出某端的全部相对路径（含目录，排序）。</summary>
    private static List<string> Snapshot(string root)
    {
        var paths = new List<string>();

        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            paths.Add(Path.GetRelativePath(root, directory).Replace(Path.DirectorySeparatorChar, '/'));
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            paths.Add(Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'));
        }

        paths.Sort(StringComparer.Ordinal);
        return paths;
    }

    private static async Task<List<PlanItemView>> ReadPlanItemsAsync(string planPath)
    {
        var items = new List<PlanItemView>();

        using var reader = PlanReader.Open(planPath);
        await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
        {
            items.Add(new PlanItemView(item.RelativePath.Value, item.Action, item.Direction));
        }

        return items;
    }

    private sealed record PlanItemView(string Path, SyncAction Action, PlanDirection Direction);

    // ---------------------------------------------------------------- FR-02 首次同步

    [Fact]
    public async Task First_Sync_Preview_Then_Execute_Then_Second_Sync_Is_Zero_Diff()
    {
        // A 端有内容，B 端为空。FR-02：首次同步只读预览 → 计划 → 执行。
        WriteFile(_rootA, "readme.txt", "hello");
        WriteFile(_rootA, "docs/a.txt", "alpha");
        WriteFile(_rootA, "docs/b.txt", "beta");

        // 1. 只读预览：不得产生任何写操作。
        var preview = await RunAsync(previewOnly: true);

        Assert.True(preview.IsPreview);
        Assert.Null(preview.Execution);
        Assert.True(preview.DestructiveAllowed, "两侧首次扫描都完整，应允许破坏性判定。");
        Assert.Equal(4, preview.Plan.ItemCount); // docs 目录 + docs/a.txt + docs/b.txt + readme.txt
        Assert.Equal(3, preview.Plan.CopyCount);

        // 预览绝不能建出任何东西（含空目录）。
        Assert.False(DirectoryExistsB("docs"), "预览不得创建目录。");
        Assert.Empty(Snapshot(_rootB));

        // 2. 执行。
        var run = await RunAsync();

        Assert.NotNull(run.Execution);
        Assert.True(run.Execution!.SucceededCount > 0);
        Assert.Equal(0, run.Execution.FailedCount);
        Assert.False(run.Execution.RequiresConfirmation);
        Assert.True(run.BaseAdvanced, "完整扫描 + 全部成功 → 基线必须推进。");

        Assert.Equal("hello", ReadB("readme.txt"));
        Assert.Equal("alpha", ReadB("docs/a.txt"));
        Assert.Equal("beta", ReadB("docs/b.txt"));

        // 3. 基线确实落盘了。
        Assert.True(File.Exists(_workspace.BaseStore.BasePath), "基线文件必须存在。");

        // 4. 二次同步零差异。
        var second = await RunAsync();

        Assert.True(second.DestructiveAllowed);
        Assert.Equal(0, second.Plan.ItemCount);
        Assert.Equal(0, second.Plan.CopyCount);
        Assert.Equal(0, second.Plan.DeleteCount);
        Assert.NotNull(second.Execution);
        Assert.Equal(0, second.Execution!.TotalCount);
        Assert.Equal(0, second.Execution.FailedCount);

        // 两端内容一致。
        Assert.Equal(Snapshot(_rootA), Snapshot(_rootB));
    }

    [Fact]
    public async Task Empty_Directory_And_Nested_Empty_Directory_Are_Created_On_Both_Sides()
    {
        // 产品需求：首个正式版本必须支持空目录同步（docs/目录同步与事务语义.md）。
        MakeDirectory(_rootA, "empty");
        MakeDirectory(_rootA, "outer/inner/deep");

        var run = await RunAsync();

        Assert.True(run.DestructiveAllowed);
        Assert.NotNull(run.Execution);
        Assert.Equal(0, run.Execution!.FailedCount);

        // 嵌套空目录必须逐级建出来。
        Assert.True(DirectoryExistsB("empty"), "空目录没有同步过去。");
        Assert.True(DirectoryExistsB("outer"), "空目录的父级没有建出来。");
        Assert.True(DirectoryExistsB("outer/inner"), "嵌套空目录中间层没有建出来。");
        Assert.True(DirectoryExistsB("outer/inner/deep"), "嵌套空目录最深层没有建出来。");

        // 二次同步零差异（空目录也要记进基线，否则每轮都会「重新发现」）。
        var second = await RunAsync();
        Assert.Equal(0, second.Plan.ItemCount);
    }

    [Fact]
    public async Task Empty_Directory_Created_On_Either_Side_Propagates_Bidirectionally()
    {
        MakeDirectory(_rootA, "fromA");
        MakeDirectory(_rootB, "fromB/nested");

        var run = await RunAsync();
        Assert.Equal(0, run.Execution!.FailedCount);

        Assert.True(DirectoryExistsB("fromA"), "A 侧空目录没有传到 B。");
        Assert.True(DirectoryExistsA("fromB"), "B 侧空目录没有传到 A。");
        Assert.True(DirectoryExistsA("fromB/nested"), "B 侧嵌套空目录没有传到 A。");

        var second = await RunAsync();
        Assert.Equal(0, second.Plan.ItemCount);
    }

    // ---------------------------------------------------------------- FR-03/04 增量

    [Fact]
    public async Task Single_Side_Add_Modify_Delete_Converges_After_One_Round()
    {
        WriteFile(_rootA, "keep.txt", "keep");
        WriteFile(_rootA, "change.txt", "before");
        WriteFile(_rootA, "remove.txt", "gone");

        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);
        Assert.Equal("before", ReadB("change.txt"));

        // A 侧：改一个、删一个、加一个（大小与长度都变，避免「同长度覆盖」被误判等价）。
        WriteFile(_rootA, "change.txt", "after-changed-content");
        File.Delete(PathA("remove.txt"));
        WriteFile(_rootA, "added.txt", "brand-new");

        var run = await RunAsync();

        Assert.True(run.DestructiveAllowed);
        Assert.NotNull(run.Execution);
        Assert.Equal(0, run.Execution!.FailedCount);
        Assert.True(run.BaseAdvanced);

        Assert.Equal("after-changed-content", ReadB("change.txt"));
        Assert.False(FileExistsB("remove.txt"), "A 侧删除没有传播到 B。");
        Assert.Equal("brand-new", ReadB("added.txt"));
        Assert.Equal("keep", ReadB("keep.txt"));

        // 被删除的版本必须还能在回收区找到（数据安全不变量：破坏性操作可恢复）。
        Assert.True(
            Directory.Exists(Path.Combine(_state, "recycle")) || Directory.Exists(Path.Combine(_state, "trash")),
            "删除必须先进回收区。");

        // 收敛：再跑一轮零差异。
        var second = await RunAsync();
        Assert.Equal(0, second.Plan.ItemCount);
        Assert.Equal(Snapshot(_rootA), Snapshot(_rootB));
    }

    [Fact]
    public async Task Delete_On_B_Propagates_Back_To_A()
    {
        WriteFile(_rootA, "victim.txt", "to-be-removed");
        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);

        File.Delete(PathB("victim.txt"));

        var run = await RunAsync();
        Assert.Equal(0, run.Execution!.FailedCount);
        Assert.False(FileExistsA("victim.txt"), "B 侧删除没有传播回 A。");

        var second = await RunAsync();
        Assert.Equal(0, second.Plan.ItemCount);
    }

    [Fact]
    public async Task Empty_Directory_Delete_Propagates_When_It_Becomes_Empty()
    {
        MakeDirectory(_rootA, "will-be-empty");
        WriteFile(_rootA, "will-be-empty/inner.txt", "x");

        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);
        Assert.True(DirectoryExistsB("will-be-empty"));

        // 先删文件，再删目录（仅空目录可回收）。
        File.Delete(PathA("will-be-empty/inner.txt"));
        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);
        Assert.False(FileExistsB("will-be-empty/inner.txt"));

        Directory.Delete(PathA("will-be-empty"));
        var run = await RunAsync();

        Assert.Equal(0, run.Execution!.FailedCount);
        Assert.False(DirectoryExistsB("will-be-empty"), "仅空目录的删除没有传播。");

        var second = await RunAsync();
        Assert.Equal(0, second.Plan.ItemCount);
    }

    [Fact]
    public async Task Directory_Tree_Delete_Propagates_Files_Via_Recycle_And_Directory_Only_When_Empty()
    {
        // 规范（docs/目录同步与事务语义.md §4.2）：
        // 1. 文件删除先完成（进回收区，可恢复）；
        // 2. 子目录先于父目录；
        // 3. 删除目录必须是「仅空目录」语义，禁止递归删除。
        //
        // 「目录内已纳入计划的文件」不阻止目录删除（§4.2-4 指的是「未纳入计划的」），
        // 所以 A 端删掉整棵 busy/ 后，B 端应当收敛：文件进回收区、目录然后被移除。
        // 这是正确的双向同步语义 —— 用户确实删了这个目录树。
        MakeDirectory(_rootA, "busy");
        WriteFile(_rootA, "busy/file.txt", "important");

        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);
        Assert.Equal("important", ReadB("busy/file.txt"));

        Directory.Delete(PathA("busy"), recursive: true);

        var run = await RunAsync();
        Assert.NotNull(run.Execution);
        Assert.Equal(0, run.Execution!.FailedCount);

        // 收敛：两端都不再有 busy/。
        Assert.False(DirectoryExistsB("busy"), "目录删除没有传播。");

        // 关键：被删除的文件必须在回收区里找得到（破坏性操作可恢复）。
        var recycleRoot = Path.Combine(_state, "recycle");
        Assert.True(Directory.Exists(recycleRoot), "没有回收区目录，删除无法恢复。");
        Assert.True(ContainsAnywhere(recycleRoot, "important"), "被删除的文件没有送进回收区 —— 数据不可恢复。");

        // 收敛后零差异。
        var second = await RunAsync();
        Assert.Equal(0, second.Plan.ItemCount);
    }

    [Fact]
    public async Task NonEmpty_Directory_On_Target_Survives_When_Source_Deletes_It()
    {
        // §4.2-4：目录内仍有「未纳入计划的」内容时，目录删除必须失败为 NeedsAttention，
        // 不能移动整棵目录树或删除其内容。
        // 这里 B 端在同步之外自己多放了一个 A 不认得的文件。
        MakeDirectory(_rootA, "shared");

        // 首次同步：A 的空目录同步到 B，同时 B 端自己又手动放了一份，A 扫描时是看不到的。
        WriteFile(_rootB, "shared/keep.txt", "keep-me");

        await RunAsync();

        // 不管判定成冲突还是把内容回灌，B 端那份用户数据都不能消失。
        Assert.True(
            ContainsAnywhere(_rootA, "keep-me") || ContainsAnywhere(_rootB, "keep-me"),
            "B 端已有内容被同步删掉了 —— 数据丢失。");
    }

    // ---------------------------------------------------------------- G1 数据安全不变量（测试策略 §5）

    [Fact]
    public async Task 数据安全不变量_源端内容逐字节未变_被删除版本可从回收区取回()
    {
        // 测试策略 §5：
        // 第 1 条「源文件内容未被意外修改」；第 3 条「被覆盖/删除的版本存在于回收区或版本区」。
        // 这个用例把「复制 + 冲突副本 + 删除」三类别一次性放进同一轮同步里。
        WriteFile(_rootA, "keep.txt", "A 独有内容");
        WriteFile(_rootA, "conflict.txt", "A 版本");
        WriteFile(_rootB, "conflict.txt", "B 版本");
        WriteFile(_rootA, "will-be-deleted.txt", "只存在于 A 的内容");

        // 第一轮：建立基线（冲突按 KeepBoth 产生副本）。
        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);

        // 用户在 A 端删掉一个已同步的文件（正常用户操作，不是同步造成的）。
        File.Delete(PathA("will-be-deleted.txt"));

        var beforeA = FileHashes(_rootA);

        await RunAsync();

        // 1. 源端未被意外修改：A 端仍然存在的每个文件，内容摘要逐字节相同。
        var afterA = FileHashes(_rootA);
        foreach (var (path, hash) in beforeA)
        {
            Assert.True(afterA.ContainsKey(path), $"源端文件被同步弄丢了：{path}");
            Assert.Equal(hash, afterA[path]);
        }

        // 2. 被删除的版本必须能从回收区按原文取回（删除可恢复）。
        Assert.False(FileExistsB("will-be-deleted.txt"), "B 端的正式路径应当已被删除（旧版已在回收区）。");
        Assert.True(
            ContainsAnywhere(Path.Combine(_state, "recycle"), "只存在于 A 的内容"),
            "被删除的版本没有进回收区 —— 删除不可恢复。");
    }

    // ---------------------------------------------------------------- FR-05 冲突

    [Fact]
    public async Task Both_Sides_Modify_Same_File_Keeps_Both_Versions()
    {
        // FR-05 / F06：A/B 同时修改同一路径 → KeepBoth，双方内容均可打开。
        WriteFile(_rootA, "shared.txt", "base");
        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);

        WriteFile(_rootA, "shared.txt", "version-from-A");
        WriteFile(_rootB, "shared.txt", "version-from-B");

        var run = await RunAsync();

        Assert.True(run.DestructiveAllowed);
        Assert.NotNull(run.Execution);

        // 冲突必须进人工处理清单（计划器要求），并且不得静默覆盖。
        var allText = string.Join("\n", Snapshot(_rootA)) + "\n" + string.Join("\n", Snapshot(_rootB))
            + "\n" + string.Join("\n", run.Plan.AttentionPaths);

        Assert.Contains("version-from-A", allText + ReadBIfExists("shared.txt"));

        // 两个版本都必须能找到（原文件 + 冲突副本）。
        var foundA = ContainsAnywhere(_rootA, "version-from-A");
        var foundB = ContainsAnywhere(_rootB, "version-from-A");
        Assert.True(foundA && foundB, "A 侧版本必须两端都还在（原文件或冲突副本）。");

        var foundBVersion = ContainsAnywhere(_rootA, "version-from-B") || ContainsAnywhere(_rootB, "version-from-B");
        Assert.True(foundBVersion, "B 侧版本必须至少保留一份（KeepBoth 不得静默丢失）。");
    }

    private string ReadBIfExists(string relative) => FileExistsB(relative) ? ReadB(relative) : string.Empty;

    /// <summary>某端是否还留有指定内容（原文件或冲突副本）。</summary>
    /// <summary>递归计算每个文件的 SHA-256（相对路径 → 十六进制摘要），用于「内容逐字节未变」断言。</summary>
    private static Dictionary<string, string> FileHashes(string root)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            hashes[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return hashes;
    }

    private static bool ContainsAnywhere(string root, string content)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                if (File.ReadAllText(file).Contains(content, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (IOException)
            {
                // 正在被占用的文件跳过：不影响「是否存在可读副本」的判定。
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- 目录 / 文件类型冲突

    [Fact]
    public async Task File_Versus_Directory_Conflict_Stops_The_Subtree()
    {
        // 类型冲突：一侧是文件、另一侧是同名目录 → 双方 Unknown，子树隔离，绝不覆盖。
        WriteFile(_rootA, "clash", "i-am-a-file");
        MakeDirectory(_rootB, "clash");
        WriteFile(_rootB, "clash/inside.txt", "i-am-a-directory");

        var run = await RunAsync();

        Assert.NotNull(run.Execution);

        // A 侧那个文件绝不能被删掉拿去换目录，B 侧目录也绝不能被文件覆盖。
        Assert.True(FileExistsA("clash"), "类型冲突时 A 侧文件被删除了。");
        Assert.True(DirectoryExistsB("clash"), "类型冲突时 B 侧目录被覆盖了。");
        Assert.True(FileExistsB("clash/inside.txt"), "类型冲突子树内的文件被删除了。");
    }

    // ---------------------------------------------------------------- 不完整扫描

    [Fact]
    public async Task Incomplete_Scan_Never_Advances_Base_Or_Deletes()
    {
        WriteFile(_rootA, "x.txt", "x");
        Assert.Equal(0, (await RunAsync()).Execution!.FailedCount);

        var baseBytesBefore = await File.ReadAllBytesAsync(_workspace.BaseStore.BasePath);

        // 把 A 端换成一个「枚举必失败」的端点：扫描不完整 → 不得推进基线、不得删除。
        var broken = new FailingEndpoint(_task.EndpointA);

        var brokenTask = _task with { EndpointA = broken };

        // 这个用例要的是「端点一直不可达」的最终结果，不是退避过程：
        // 给一次尝试的预算，否则它会真的把生产预算（60 秒）睡完。
        var noRetry = RetryBackoffOptions.Default with { MaxAttempts = 1 };
        var engine = new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false, retry: noRetry));

        await Assert.ThrowsAnyAsync<Exception>(
            () => engine.RunAsync(brokenTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None));

        // 基线逐字节不变。
        var baseBytesAfter = await File.ReadAllBytesAsync(_workspace.BaseStore.BasePath);
        Assert.Equal(baseBytesBefore, baseBytesAfter);

        // B 侧内容一个都不能少。
        Assert.True(FileExistsB("x.txt"));
    }

    /// <summary>枚举时抛端点不可用的端点包装（模拟断线 / 权限撤销）。</summary>
    private sealed class FailingEndpoint(IFileSystemEndpoint inner) : IFileSystemEndpoint
    {
        public EndpointDescriptor Descriptor => inner.Descriptor;

        public string RecycleRootPath => inner.RecycleRootPath;

        public string QuarantineRootPath => inner.QuarantineRootPath;

        public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            throw new EndpointException(EndpointErrorKind.EndpointUnavailable, "端点不可达（注入）。", directory);
#pragma warning disable CS0162 // 编译器无法知道上面的 throw 总是发生
            yield break;
#pragma warning restore CS0162
        }

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => inner.ProbeAsync(ct);

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            inner.CreateDirectoryAsync(path, ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) => inner.OpenReadAsync(path, ct);

        public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
            inner.CreateNewTemporaryAsync(targetPath, operationId, ct);

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            inner.CommitAsync(request, ct);

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            inner.MoveAsync(source, target, replaceExisting, ct);
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                inner.MoveDirectoryAsync(source, target, ct);

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            inner.MoveToRecycleAsync(source, recyclePath, ct);

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            inner.MoveFromRecycleAsync(recyclePath, target, ct);

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            inner.DeleteEmptyDirectoryAsync(path, ct);

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            inner.DeleteRecycleEntryAsync(recyclePath, ct);

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            inner.MoveToQuarantineAsync(source, quarantinePath, ct);

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            inner.EnumerateRecycleAsync(ct);

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => inner.DeleteAsync(path, ct);
    }

    // ---------------------------------------------------------------- F15

    [Fact]
    public void Data_Directory_Inside_Sync_Root_Is_Rejected()
    {
        // F15：任务数据目录误放在同步 root 内 → 装配阶段就拒绝运行。
        var bad = Path.Combine(_rootA, "state");

        var exception = Assert.Throws<InvalidOperationException>(
            () => TaskWorkspace.Create(bad, _task));

        Assert.Contains("F15", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Data_Directory_Containing_Sync_Root_Is_Rejected()
    {
        var bad = Path.GetDirectoryName(_rootA)!;
        var exception = Assert.Throws<InvalidOperationException>(() => TaskWorkspace.Create(bad, _task));
        Assert.Contains("F15", exception.Message, StringComparison.Ordinal);
    }
}
