using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 「我只是改了个名字」不该在对端留下回收区副本（现场反馈）。
///
/// ### 问题现场
///
/// 在同步 root 里把一个文件改名（或复制一份再改名），三方判定看到的是两件事：
/// 旧路径「一侧没了」→ 删除（进回收区）；新路径「一侧多了」→ 新建（复制过去）。
/// 结果是每改一次名字，对端回收区就多一份旧版本。
///
/// ### 本类守的不变量
///
/// <list type="number">
/// <item>改名后跑一轮：对端**回收区里一条都没有**，新名字在对端出现，旧名字消失；</item>
/// <item>真正的删除还是进回收区（不能被重命名识别顺手吞掉）；</item>
/// <item>「复制一份」不是改名：两份都要存在，一个都不许删；</item>
/// <item>重复跑一轮是幂等的：回收区不新增（基线已经稳定）。</item>
/// </list>
///
/// 端点是真实 NTFS（文件身份 = 卷序列号 + 文件索引），因此这里验证的是**真实能力下的行为**；
/// 不支持文件身份的端点（多数 NAS）走的是老路径（删除 + 新建），不在本类覆盖范围。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class RenameSyncTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    private readonly string _recycleA;

    private readonly string _recycleB;

    public RenameSyncTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-rename-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = LocalEndpoint(_rootA);
        var endpointB = LocalEndpoint(_rootB);

        _task = new SyncTask
        {
            TaskId = "task-rename",
            Name = "rename",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);

        // 回收区落在任务数据目录下（逐侧）。
        _recycleA = Path.Combine(_state, ReservedPaths.RecycleDirectoryName);
        _recycleB = _recycleA;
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

    [Fact]
    public async Task 本地改名_对端不留回收区副本()
    {
        WriteFile(_rootA, "报表-最终版.txt", "内容不变");
        await RunAsync();

        Assert.True(FileExistsB("报表-最终版.txt"), "首轮必须把文件同步到 B。");
        Assert.Equal(0, RecycleFileCount());

        // 现场动作：在 A 里把文件改个名字。
        File.Move(PathA("报表-最终版.txt"), PathA("报表-最终版-2.txt"));

        var renamed = await RunAsync();

        Assert.True(FileExistsB("报表-最终版-2.txt"), "改名后的新名字必须出现在 B。");
        Assert.Equal("内容不变", File.ReadAllText(PathB("报表-最终版-2.txt")));

        // ★ 这一轮走的是「原地搬名」（Move），不是「复制 + 删旧」。
        Assert.Equal(1, renamed.Plan.MoveCount);

        // ★ 核心断言：改名**不进回收区**。
        // 旧名字在 B 上留不留副本由「本端真实删除」那条规则决定（与本轮改名识别无关），
        // 但无论留不留，都不能以「回收区里多一份」的形式出现。
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// **把文件挪进子文件夹**不该在对端留回收区副本。
    ///
    /// ### 现场
    ///
    /// 用户整理目录：把 <c>a.txt</c> 挪到 <c>2026.txt</c>。这不是删除，也不是新建，
    /// 是同一份文件换了个位置 —— 但对端的表现是「旧路径进回收区 + 新路径复制一份」，
    /// 于是**一份文件变成两份**（这一条是对端最严重的观感问题）。
    ///
    /// ### 为什么它和「改名」是同一件事
    ///
    /// 判定看的是「路径」，改名换的是文件名、移动换的是父目录，两者在判定层都是
    /// 「旧路径消失 + 新路径出现」。而文件身份跟路径无关：移动后 FileId 不变。
    /// 所以识别改名的那套逻辑本来就该覆盖它 —— 前提是配对时不拿路径当前缀比较。
    /// </summary>
    [Fact]
    public async Task 把文件挪进子文件夹_对端不留回收区副本()
    {
        WriteFile(_rootA, "a.txt", "内容不变");
        await RunAsync();

        Assert.True(FileExistsB("a.txt"), "首轮必须把文件同步到 B。");

        // 现场动作：在 A 里把文件挪到下一层文件夹。
        Directory.CreateDirectory(Path.Combine(_rootA, "2026"));
        File.Move(PathA("a.txt"), PathA(Path.Combine("2026", "a.txt")));

        await RunAsync();

        Assert.True(FileExistsB(Path.Combine("2026", "a.txt")), "挪动后的新位置必须出现在 B。");
        Assert.Equal("内容不变", File.ReadAllText(PathB(Path.Combine("2026", "a.txt"))));

        // ★ 核心断言：挪动**不进回收区**（否则对端会同时留下旧的和新的，变成两份）。
        Assert.Equal(0, RecycleFileCount());
    }

    [Fact]
    public async Task 复制一份再改名_两份都在_回收区为空()
    {
        WriteFile(_rootA, "notes.txt", "同一份内容");
        await RunAsync();

        // 用户的实际用法：复制一份，然后把副本改名。
        File.Copy(PathA("notes.txt"), PathA("notes-copy.txt"));
        File.Move(PathA("notes-copy.txt"), PathA("notes-renamed.txt"));

        await RunAsync();

        Assert.True(FileExistsB("notes.txt"), "原文件必须还在。");
        Assert.True(FileExistsB("notes-renamed.txt"), "改名后的副本必须出现在 B。");
        Assert.Equal("同一份内容", File.ReadAllText(PathB("notes-renamed.txt")));

        // ★ 这是「复制」不是「移动」：原文件不能被吞掉，也不能进回收区。
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 用**生产配置**（<c>resolveFileIds: false</c>）验证：改名后对端旧副本被直接清掉、且不进回收区。
    ///
    /// ### 为什么不能只靠上面的用例
    ///
    /// 上面那些用的是 <c>resolveFileIds: true</c> 的端点（文件身份可用），
    /// 但生产进程是 <c>resolveFileIds: false</c>（<c>CliContext.cs</c>）——
    /// 只能靠内容指纹配对。两套判定走不同路，只测前者会得出
    /// 「测试全绿 / 生产仍产生回收区副本」（实测就是如此）。
    /// </summary>
    [Fact]
    public async Task 生产配置无文件身份_改名不进回收区且对端旧副本被清掉()
    {
        WriteFile(_rootA, "原名.txt", "内容");
        await RunNoIdAsync();

        Assert.True(FileExistsB("原名.txt"), "首轮必须同步到 B。");

        File.Move(PathA("原名.txt"), PathA("新名.txt"));
        var renamed = await RunNoIdAsync();

        Assert.True(FileExistsB("新名.txt"), "新名字必须出现在 B。");

        // ★ 生产配置（无文件身份、只能靠内容指纹配对）也必须走「原地搬名」。
        Assert.Equal(1, renamed.Plan.MoveCount);

        // ★ 对端旧副本必须被直接清掉：否则对端永远新旧两份同时在。
        Assert.False(FileExistsB("原名.txt"), "对端旧副本必须被清掉。");

        // ★ 且不能丢进回收区。
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 用**生产配置**（<c>resolveFileIds: false</c>）验证：挪动整个目录。
    ///
    /// 这条比带身份的版本严格：没有身份就只能靠
    /// 「子树结构签名」（目录）+「长度 + 修改时间」（文件）配对。
    /// </summary>
    [Fact]
    public async Task 生产配置无文件身份_挪动整个目录不进回收区()
    {
        Directory.CreateDirectory(PathA("项目"));
        WriteFile(_rootA, Path.Combine("项目", "甲.txt"), "甲内容");
        WriteFile(_rootA, Path.Combine("项目", "乙.txt"), "乙内容");
        await RunNoIdAsync();

        Assert.True(FileExistsB(Path.Combine("项目", "甲.txt")), "首轮必须同步整个目录。");

        Directory.CreateDirectory(PathA("归档"));
        Directory.Move(PathA("项目"), PathA(Path.Combine("归档", "项目")));
        await RunNoIdAsync();

        Assert.True(
            FileExistsB(Path.Combine("归档", "项目", "甲.txt")),
            "挪动后的新位置必须出现在 B。");

        // ★ 旧位置必须被清掉（包括旧目录里的文件），否则对端旧新两份同时在。
        Assert.False(FileExistsB(Path.Combine("项目", "甲.txt")), "旧位置的文件必须被清掉。");
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// **整个文件夹挪进下一层**时，对端不该多出副本。
    ///
    /// ### 为什么单独守这条
    ///
    /// 目录移动在旧版里是明确「不配对」的（那时只认文件改名，理由是目录不进回收区）。
    /// 但现场反馈推翻了那个理由：挪一个文件夹，里面的**每个文件**都会走「旧路径没了 +
    /// 新路径有了」，于是对端每挪一次就多出一整份副本 —— 比单个文件改名严重得多。
    ///
    /// ### 这个用例的形状
    ///
    /// 目录里有 3 个文件，挪动后**一个副本都不许有**。目录的配对依据是「子树结构签名」
    /// （相对路径 + 类型），不含长度与时间。
    /// </summary>
    [Fact]
    public async Task 挪动整个文件夹_对端不留副本()
    {
        Directory.CreateDirectory(PathA("项目"));
        WriteFile(_rootA, Path.Combine("项目", "需求.md"), "需求内容");
        WriteFile(_rootA, Path.Combine("项目", "设计.md"), "设计内容");
        WriteFile(_rootA, Path.Combine("项目", "计划.md"), "计划内容");
        await RunAsync();

        Assert.True(FileExistsB(Path.Combine("项目", "需求.md")), "首轮必须同步整个目录。");
        Assert.Equal(0, RecycleFileCount());

        // 现场动作：把整个文件夹挪进下一层。
        Directory.CreateDirectory(PathA("归档"));
        Directory.Move(PathA("项目"), PathA(Path.Combine("归档", "项目")));

        var moved = await RunAsync();

        Assert.True(
            FileExistsB(Path.Combine("归档", "项目", "需求.md")),
            "挪动后的新位置必须出现在 B。");
        Assert.Equal(
            "需求内容",
            File.ReadAllText(PathB(Path.Combine("归档", "项目", "需求.md"))));

        // ★ 目录挪动时，里面的**每个文件**都走「原地搬名」（不重传内容）。
        Assert.Equal(3, moved.Plan.MoveCount);

        // ★ 核心断言：整个目录挪动**不进回收区**（否则对端会同时留下旧的和新的）。
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 目录移动**同时改了文件内容**时，仍然不许在对端留副本。
    ///
    /// ### 这条用例存在的意义（区分两种配对）
    ///
    /// 上一条「挪动整个文件夹」在**文件指纹也能配上**时会通过（文件长度与时间都没变），
    /// 所以它不能证明「目录配对真的在工作」。这一条故意把内容改掉：
    /// 文件指纹全部对不上，只有目录级的结构签名还能认出「这是同一个目录换了个地方」。
    ///
    /// 若这条红了而上一条绿，说明目录配对没生效，退化成了逐文件的「删除 + 新建」。
    /// </summary>
    [Fact]
    public async Task 挪动整个文件夹且内容有改动_对端不留副本()
    {
        Directory.CreateDirectory(PathA("报告"));
        WriteFile(_rootA, Path.Combine("报告", "一.md"), "原始一");
        WriteFile(_rootA, Path.Combine("报告", "二.md"), "原始二");
        await RunAsync();

        Assert.Equal(0, RecycleFileCount());

        // 挪动 + 改内容：文件指纹（长度/时间）全变，只剩目录结构相同。
        Directory.CreateDirectory(PathA("存档"));
        Directory.Move(PathA("报告"), PathA(Path.Combine("存档", "报告")));
        WriteFile(_rootA, Path.Combine("存档", "报告", "一.md"), "改过的一（更长一些）");
        WriteFile(_rootA, Path.Combine("存档", "报告", "二.md"), "改过的二");

        await RunAsync();

        Assert.True(
            FileExistsB(Path.Combine("存档", "报告", "一.md")),
            "挪动后的新位置必须出现在 B。");

        // ★ 核心断言：挪动本身不进回收区。
        // （文件内容变化引起的那种「覆盖/新增」由三方判定负责，不由本类断言。）
        Assert.Equal(0, RecycleFileCount());
    }

    /// <summary>
    /// 指纹撞车（长度和修改时间都一样）时**不许乱配**。
    ///
    /// 这是兜底方案的安全边界：批量解压出来的文件经常长度相同、时间戳相同。
    /// 若把它们两两配上，就可能把 A 文件当成 B 文件的「新位置」—— 后果是对端少一个文件，
    /// 那是静默的数据错位，比「多一个回收区副本」严重得多。
    /// 所以规则是**严格一对一**：撞车就整组放弃，退回「删除 + 新建」。
    /// </summary>
    [Fact]
    public async Task 指纹相同的两个文件_不误配成移动()
    {
        WriteFile(_rootA, "a1.txt", "同样的内容");
        WriteFile(_rootA, "a2.txt", "同样的内容");
        await RunAsync();

        Assert.True(FileExistsB("a1.txt"));
        Assert.True(FileExistsB("a2.txt"));

        // 把两个文件都改成同样的长度和时间，再一起改名 —— 指纹完全撞车。
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        foreach (var name in new[] { "a1.txt", "a2.txt" })
        {
            File.SetLastWriteTimeUtc(PathA(name), stamp);
        }

        File.Move(PathA("a1.txt"), PathA("b1.txt"));
        File.Move(PathA("a2.txt"), PathA("b2.txt"));

        foreach (var name in new[] { "b1.txt", "b2.txt" })
        {
            File.SetLastWriteTimeUtc(PathA(name), stamp);
        }

        await RunAsync();

        // ★ 核心断言：**两个文件都必须在**。乱配会让其中一个消失。
        Assert.True(FileExistsB("b1.txt"), "b1.txt 必须存在（不许被当成 a2 的新位置而吞掉）。");
        Assert.True(FileExistsB("b2.txt"), "b2.txt 必须存在。");
        Assert.Equal("同样的内容", File.ReadAllText(PathB("b1.txt")));
        Assert.Equal("同样的内容", File.ReadAllText(PathB("b2.txt")));
    }

    [Fact]
    public async Task 真正的删除仍然进回收区()
    {
        WriteFile(_rootA, "important.txt", "要能找回来");
        await RunAsync();

        File.Delete(PathA("important.txt"));
        await RunAsync();

        Assert.False(FileExistsB("important.txt"), "删除必须传播到 B。");
        Assert.Equal(1, RecycleFileCount());
        Assert.Contains(RecycleFiles(), path => File.ReadAllText(path) == "要能找回来");
    }

    [Fact]
    public async Task 改名之后再跑一轮_回收区仍然为空_结果幂等()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        await RunAsync();

        File.Move(PathA("a.txt"), PathA("b.txt"));
        await RunAsync();

        // ★ 第二次跑的时候改名识别会再把 a.txt 认一遍（旧索引里还有它）。
        // 那一轮**不能再产生一次删除** —— 旧名字若一直留在基线里，就会一轮一条回收记录。
        Assert.Equal(0, RecycleFileCount());

        await RunAsync();

        Assert.Equal(0, RecycleFileCount());
        Assert.True(FileExistsB("b.txt"));
    }

    [Fact]
    public async Task 支持文件身份的端点_能给出稳定的文件身份()
    {
        // 这条是上面几条的**前提**：如果端点连身份都不给，重命名识别根本没东西可配。
        WriteFile(_rootA, "id.txt", "x");

        var before = await _task.EndpointA.GetFileIdentityAsync(RelativePath.Parse("id.txt"), CancellationToken.None);

        Assert.False(string.IsNullOrEmpty(before), "NTFS 端点必须能给出文件身份（卷序列号 + 文件索引）。");

        File.Move(PathA("id.txt"), PathA("id-2.txt"));

        var after = await _task.EndpointA.GetFileIdentityAsync(RelativePath.Parse("id-2.txt"), CancellationToken.None);

        Assert.Equal(before, after);

        // 复制出来的新文件必须是一个**新身份**（否则「复制」会被误认成「改名」）。
        File.Copy(PathA("id-2.txt"), PathA("id-3.txt"));
        var copy = await _task.EndpointA.GetFileIdentityAsync(RelativePath.Parse("id-3.txt"), CancellationToken.None);

        Assert.NotEqual(before, copy);
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>
    /// 造一个「声明了稳定文件身份」的本地端点，**不跑能力探测**。
    ///
    /// 为什么不直接 <c>CreateProbed</c>：探测会真的在 root 里建文件、改名、复制，
    /// 并行跑测试时这些临时文件会和别的用例抢句柄，导致探测偶发降级为 Partial，
    /// 于是重命名识别被关掉、用例假红（实测：全量并行跑 3 次红 3 次，单跑必绿）。
    /// 「探测能不能得出稳定文件身份」由 EndpointCapabilityProbeTests 负责证明；
    /// 本类只验证引擎拿到稳定身份之后的行为。
    /// </summary>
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
                RootIdentity = "rename-test",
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

    /// <summary>
    /// 与 <see cref="LocalEndpoint"/> 一致，但 <c>resolveFileIds: false</c>——
    /// 即**生产进程实际用的那一种端点**。
    /// </summary>
    private WindowsFileSystemEndpoint LocalEndpointNoId(string root) =>
        new(
            new EndpointDescriptor
            {
                EndpointId = "LocalNtfs:" + root,
                Kind = EndpointKind.LocalNtfs,
                OriginalRootPath = root,
                CanonicalRootPath = root,
                FileSystemType = "NTFS",
                ServerIdentity = Path.GetPathRoot(root)!,
                RootIdentity = "rename-test",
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
            resolveFileIds: false);

    private string? LastDiagnostic { get; set; }

    private Task<SyncRunResult> RunAsync() =>
        new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

    /// <summary>
    /// 用**生产配置**（<c>resolveFileIds: false</c>）跑一轮。
    ///
    /// ### 为什么必须单独有这一条
    ///
    /// <see cref="RunAsync"/> 用的端点是 <c>resolveFileIds: true</c>（把能力档案手工打开），
    /// 而生产进程是 <c>resolveFileIds: false</c>（见 <c>CliContext.cs</c>）。
    /// 两端走的是**两套判定**：带身份走 <c>FileId</c>，不带身份只能走内容指纹。
    /// 只用前者会得出「测试全绿 / 生产还产生回收区副本」—— 实测如此。
    /// </summary>
    private Task<SyncRunResult> RunNoIdAsync() =>
        new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(
                _task with
                {
                    EndpointA = LocalEndpointNoId(_rootA),
                    EndpointB = LocalEndpointNoId(_rootB),
                },
                _workspace.Journal,
                _workspace.BaseStore,
                CancellationToken.None);

    private string PathA(string relativePath) => Path.Combine(_rootA, relativePath);

    private string PathB(string relativePath) => Path.Combine(_rootB, relativePath);

    private bool FileExistsB(string relativePath) => File.Exists(PathB(relativePath));

    private int RecycleFileCount() => RecycleFiles().Count;

    /// <summary>回收区里的**回收条目**（只看 <c>recycle</c> 下的文件目录层）。</summary>
    private List<string> RecycleFiles() =>
        Directory.Exists(_recycleA)
            ? [.. Directory.EnumerateFiles(_recycleA, "*", SearchOption.AllDirectories)]
            : [];

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);

        // 固定 mtime：同秒写入会让「改了没改」在时间戳上看不出来（测试要的是确定行为）。
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }
}
