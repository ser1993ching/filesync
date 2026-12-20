using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 排除规则（T4.5）的语义验收。
///
/// ★ 三条硬边界（写在这里是因为它们都是**数据安全**级别的）：
/// <list type="number">
/// <item><b>排除不得产生删除结论</b>：被排除的路径在判定表里等价于「不存在」，
/// 所以「加了规则」最多让某些文件不再同步，**绝不可能多删一个文件**；</item>
/// <item><b>排除不改已提交的 Base</b>：加规则不动基线；</item>
/// <item><b>摘掉规则后按正常三方判定回来</b>：文件重新出现，不误删也不误恢复。</item>
/// </list>
///
/// 本文件里的用例**都过真实 <see cref="SyncEngine"/>**（真实 NTFS 临时目录 + 真实端点）——
/// 只测匹配函数等于「规则写了但没人调」项目栽过的坑（判定写了但没接线）。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class ExcludeRuleTests : IDisposable
{
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _state;
    private readonly TaskWorkspace _workspace;

    public ExcludeRuleTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-exclude-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _workspace = TaskWorkspace.Create(_state, new SyncTask
        {
            TaskId = "task-exclude",
            Name = "exclude",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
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

    // ---------------------------------------------------------------- 语义（匹配器）

    [Theory]
    [InlineData("*.tmp", "a.tmp", true)]
    [InlineData("*.tmp", "a.txt", false)]
    [InlineData("*.tmp", "dir/a.tmp", true)] // ★ 单段通配自动跨层（等价 **/*.tmp）
    [InlineData("*.tmp", "a/b/c/a.tmp", true)]
    [InlineData("*.tmp", "dir/a.tmp.bak", false)]
    [InlineData("**/*.tmp", "dir/a.tmp", true)]
    [InlineData("**/*.tmp", "a.tmp", true)]
    [InlineData("a?.txt", "ab.txt", true)]
    [InlineData("a?.txt", "abc.txt", false)]
    [InlineData("a*b.txt", "axxb.txt", true)]
    [InlineData("a*b.txt", "axb.txt", true)]
    [InlineData("a*b.txt", "axxb_b.txt", true)] // '*' 可以跨下划线
    [InlineData("a*b.txt", "b.txt", false)]
    [InlineData("build/", "build", true)]
    [InlineData("build/", "build/x.txt", true)]
    [InlineData("build/", "builds/x.txt", false)]
    [InlineData("build/", "other/x.txt", false)]
    [InlineData("a/**/b.txt", "a/b.txt", true)]
    [InlineData("a/**/b.txt", "a/x/b.txt", true)]
    [InlineData("a/**/b.txt", "a/x/y/b.txt", true)]
    public void 匹配_通配符与目录前缀按最小语义走(string pattern, string path, bool expected)
    {
        var rules = new ExcludeRuleSet([pattern]);

        Assert.Equal(expected, rules.Matches(RelativePath.Parse(path)));
    }

    [Fact]
    public void 匹配_比较规则跟随任务_默认不区分大小写()
    {
        var insensitive = new ExcludeRuleSet(["Build/"], StringComparison.OrdinalIgnoreCase);
        var sensitive = new ExcludeRuleSet(["Build/"], StringComparison.Ordinal);

        Assert.True(insensitive.Matches(RelativePath.Parse("build/x.txt")));
        Assert.False(sensitive.Matches(RelativePath.Parse("build/x.txt")));
        Assert.True(sensitive.Matches(RelativePath.Parse("Build/x.txt")));
    }

    [Theory]
    [InlineData("", "排除规则不能为空")]
    [InlineData("/abs", "相对路径")]
    [InlineData("C:/x", "盘符")]
    [InlineData("a\\b", "分隔符")]
    [InlineData("../up", "'.' 或 '..'")]
    [InlineData("a//b", "空段")]
    public void 解析_非法写法一律拒绝(string pattern, string expected)
    {
        Assert.False(ExcludeRuleSet.TryParse(pattern, out _, out var error));
        Assert.Contains(expected, error!, StringComparison.Ordinal);
    }

    [Fact]
    public void 解析_目录前缀与普通规则都能解析()
    {
        Assert.True(ExcludeRuleSet.TryParse("build/", out var directory, out _));
        Assert.True(directory.IsDirectoryPrefix);

        Assert.True(ExcludeRuleSet.TryParse("*.tmp", out var file, out _));
        Assert.False(file.IsDirectoryPrefix);
    }

    // ---------------------------------------------------------------- 引擎（真跑）

    [Fact]
    public async Task 加了排除规则_删除数不得增加_被排除的文件不许被删()
    {
        WriteFile(_rootA, "keep.txt", "keep");
        WriteFile(_rootA, "gone.txt", "gone");

        // 第一轮：正常同步，B 侧拿到两个文件，基线建立。
        await RunAsync(ExcludeRuleSet.Empty);

        Assert.True(FileExistsB("keep.txt"));
        Assert.True(FileExistsB("gone.txt"));

        // A 侧删掉 gone.txt：正常情况下这个删除会传播到 B 侧。
        File.Delete(Path.Combine(_rootA, "gone.txt"));

        // ★ 现在加上排除规则：gone.txt 在判定表里「不存在」——
        // 因此**绝不能**产生删除结论，B 侧那个文件必须还在。
        var result = await RunAsync(new ExcludeRuleSet(["gone.txt"]));

        Assert.Equal(0, result.Plan.DeleteCount);
        Assert.True(FileExistsB("gone.txt"), "排除规则产生了删除结论 —— 这是数据事故。");
    }

    [Fact]
    public async Task 排除项必须被如实报出来_不进计划也不进待人工()
    {
        WriteFile(_rootA, "keep.txt", "keep");
        WriteFile(_rootA, "skip.txt", "skip");

        var result = await RunAsync(new ExcludeRuleSet(["skip.txt"]));

        // 排除项被单独计数（不是「跳过」、不是「需人工」）；
        // 没被排除的 keep.txt 照常同步。
        Assert.Equal(1, result.Plan.ExcludedCount);
        Assert.Equal(1, result.Plan.ItemCount);
        Assert.Equal(1, result.Plan.CopyCount);
        Assert.Empty(result.Plan.AttentionPaths);
        Assert.True(FileExistsB("keep.txt"));
        Assert.False(FileExistsB("skip.txt"));
    }

    [Fact]
    public async Task 排除不改基线_摘掉规则后文件按正常判定回来()
    {
        WriteFile(_rootA, "later.txt", "later");

        // 第一轮：later.txt 被排除 → 不同步，基线里也没有它。
        var first = await RunAsync(new ExcludeRuleSet(["later.txt"]));

        Assert.Equal(0, first.Plan.ItemCount);
        Assert.False(FileExistsB("later.txt"));

        // 第二轮：摘掉规则 → later.txt 按正常三方判定回来（Base 没有它 → 新建）。
        var second = await RunAsync(ExcludeRuleSet.Empty);

        Assert.Equal(1, second.Plan.CopyCount);
        Assert.True(FileExistsB("later.txt"), "摘掉规则后文件没有按正常判定回来。");
    }

    [Fact]
    public async Task 摘掉规则后_既不误删也不误恢复()
    {
        WriteFile(_rootA, "a.txt", "a");
        WriteFile(_rootA, "b.txt", "b");

        // 第一轮：两个都同步，基线建立。
        await RunAsync(ExcludeRuleSet.Empty);

        Assert.True(FileExistsB("a.txt"));
        Assert.True(FileExistsB("b.txt"));

        // 第二轮：把 a.txt 排除掉，同时 A 侧删掉 b.txt。
        // 预期：a.txt 不再参与判定（但 B 侧已有它，不该被删）；b.txt 的删除照常传播。
        File.Delete(Path.Combine(_rootA, "b.txt"));

        var second = await RunAsync(new ExcludeRuleSet(["a.txt"]));

        // 只有 b.txt 的删除被传播（a.txt 被排除 → 不参与判定）。
        Assert.Equal(1, second.Plan.DeleteCount);
        Assert.True(FileExistsB("a.txt"), "被排除的文件被删了 —— 排除绝不能变成删除。");
        Assert.False(FileExistsB("b.txt"), "没被排除的删除没有传播。");
    }

    [Fact]
    public async Task 目录前缀规则_整棵子树都不参与判定()
    {
        WriteFile(_rootA, "build/out.txt", "out");
        WriteFile(_rootA, "keep.txt", "keep");

        var result = await RunAsync(new ExcludeRuleSet(["build/"]));

        Assert.Equal(1, result.Plan.CopyCount);
        Assert.True(FileExistsB("keep.txt"));
        Assert.False(FileExistsB("build/out.txt"));
    }

    // ---------------------------------------------------------------- 夹具

    /// <summary>跑一轮同步（带排除规则）。</summary>
    private async Task<SyncRunResult> RunAsync(ExcludeRuleSet excludes)
    {
        var task = new SyncTask
        {
            TaskId = "task-exclude",
            Name = "exclude",
            EndpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state),
            EndpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state),
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            Excludes = excludes,
        };

        return await new SyncEngine(_workspace.BuildEngineOptions(runStartupSequence: false))
            .RunAsync(task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new System.Text.UTF8Encoding(false));
        File.SetLastWriteTimeUtc(absolute, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }

    private bool FileExistsB(string relative) =>
        File.Exists(Path.Combine(_rootB, relative.Replace('/', Path.DirectorySeparatorChar)));
}
