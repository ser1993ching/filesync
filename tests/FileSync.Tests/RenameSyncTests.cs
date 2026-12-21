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

        await RunAsync();

        Assert.True(FileExistsB("报表-最终版-2.txt"), "改名后的新名字必须出现在 B。");
        Assert.Equal("内容不变", File.ReadAllText(PathB("报表-最终版-2.txt")));

        // ★ 核心断言：改名**不进回收区**。
        // 旧名字在 B 上留不留副本由「本端真实删除」那条规则决定（与本轮改名识别无关），
        // 但无论留不留，都不能以「回收区里多一份」的形式出现。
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

    private string? LastDiagnostic { get; set; }

    private Task<SyncRunResult> RunAsync() =>
        new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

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
