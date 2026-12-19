using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Engine.Scan;
using FileSync.Host;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 端点级状态目录（回收区 / 隔离区落点）落在**同步 root 内**的保留目录
/// <c>&lt;root&gt;\.filesync-trash</c>（2026-12-19 产品拍板）。
///
/// 盯五条：
/// <list type="number">
/// <item><b>默认落点</b>：没配置该侧数据目录时 = <c>&lt;root&gt;\.filesync-trash</c>；</item>
/// <item><b>跨卷报错消失</b>：远端 root 不再因为「未配置数据目录」被拒（默认落点天然同卷）；</item>
/// <item><b>F15 拆两条</b>：任务级状态目录仍禁止与 root 重叠；端点级只允许落在那个保留目录里；</item>
/// <item><b>不参与同步</b>：任意层级的 <c>.filesync-trash</c> 都不进扫描索引（否则旧版本会被同步到对端）；</item>
/// <item><b>旧版本不进对端</b>：A 侧回收区里的旧文件不会出现在 B 侧。</item>
/// </list>
/// </summary>
public sealed class EndpointStateRootTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public EndpointStateRootTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-endpoint-state-" + Guid.NewGuid().ToString("N"));
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    // ---------------------------------------------------------------- 默认落点

    [Fact]
    public void 端点状态目录可以落在root内的保留目录()
    {
        var reserved = Path.Combine(_rootA, ReservedPaths.TrashDirectoryName);

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(_rootA, stateRootPath: reserved);

        Assert.Equal(Path.GetFullPath(reserved), endpoint.Descriptor.StateRootPath);
    }

    [Fact]
    public void 保留目录允许落在root内_但root内的其它位置拒绝()
    {
        // 允许：就是那个保留目录。
        StateRootGuard.EnsureEndpointStateRootAllowed(
            Path.Combine(_rootA, ReservedPaths.TrashDirectoryName),
            _rootA);

        // 允许：保留目录之下。
        StateRootGuard.EnsureEndpointStateRootAllowed(
            Path.Combine(_rootA, ReservedPaths.TrashDirectoryName, "sub"),
            _rootA);

        // 拒绝：root 内的用户数据区。
        Assert.Throws<InvalidOperationException>(() => StateRootGuard.EnsureEndpointStateRootAllowed(
            Path.Combine(_rootA, "我的资料"),
            _rootA));

        // 拒绝：就是 root 本身。
        Assert.Throws<InvalidOperationException>(() => StateRootGuard.EnsureEndpointStateRootAllowed(_rootA, _rootA));
    }

    // ---------------------------------------------------------------- CLI 行为

    [Fact]
    public void 远端root不配数据目录也能建任务_不再因跨卷被拒()
    {
        // 旧行为：远端 + 未配置数据目录 → 回落本机任务目录 → 跨卷 → 拒绝。
        // 新行为：默认落点 = <root>\.filesync-trash（在共享内）→ 天然同卷 → 放行。
        var result = Run(
            "task", "add",
            "--name", "远端默认落点",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share\data");

        Assert.Equal(ExitCodes.Success, result.Code);
    }

    [Fact]
    public void 显式配了跨卷的数据目录仍然被拒()
    {
        // 用户显式把端点数据目录放到别处 → 仍要同卷（跨卷回收 = 复制 + 删除）。
        // 远端 root（\\nas\share）与本机 C: 不同卷 → 拒绝。
        var result = Run(
            "task", "add",
            "--name", "跨卷显式",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share\data",
            "--state-root-b", Path.Combine(_dataRoot, "elsewhere"));

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("同一卷", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务级数据目录落在root内仍然被拒_F15不变()
    {
        var result = Run(
            "--data-root", Path.Combine(_rootA, "数据目录"),
            "task", "add",
            "--name", "危险配置",
            "--root-a", _rootA,
            "--root-b", _rootB);

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("F15", result.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 扫描排除

    [Fact]
    public async Task 任意层级的回收区目录都不进扫描索引()
    {
        var state = Path.Combine(_root, "scan-state");
        Directory.CreateDirectory(state);

        File.WriteAllText(Path.Combine(_rootA, "user.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_rootA, "sub", ReservedPaths.TrashDirectoryName));
        File.WriteAllText(Path.Combine(_rootA, "sub", ReservedPaths.TrashDirectoryName, "old.bin"), "old");

        var scanner = new Scanner(new ScanOptions
        {
            IndexDirectory = Path.Combine(state, "index"),
            SpillDirectory = Path.Combine(state, "spill"),
        });

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(_rootA);
        var result = await scanner.ScanAsync(endpoint, CancellationToken.None);

        var paths = new List<string>();
        using var reader = ScanIndexReader.Open(result.IndexPath!);
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            paths.Add(entry.Path.Value);
        }

        Assert.DoesNotContain(paths, p => p.Contains(ReservedPaths.TrashDirectoryName, StringComparison.Ordinal));
        Assert.Contains("user.txt", paths);
    }

    // ---------------------------------------------------------------- 端到端

    [Fact]
    public void 删除的旧版本落在目标侧root内的回收区()
    {
        // A 侧建一个文件 → 同步到 B → 删掉 A 的文件 → 再同步。
        var add = Run("task", "add", "--task-id", "esr", "--name", "端点状态", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        File.WriteAllText(Path.Combine(_rootA, "f.txt"), "v1");
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "esr", "--run").Code);
        Assert.True(File.Exists(Path.Combine(_rootB, "f.txt")));

        // 删掉 A 侧的源文件 → 下一轮把删除传播到 B，并把 **B 侧的旧版本**挪进回收区。
        File.Delete(Path.Combine(_rootA, "f.txt"));
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "esr", "--run").Code);

        Assert.False(File.Exists(Path.Combine(_rootB, "f.txt")));

        // 回收区落在**被删那一侧**的 root 里（这里是被删的 B 侧）。
        var trash = Path.Combine(_rootB, ReservedPaths.TrashDirectoryName);
        Assert.True(Directory.Exists(trash), "回收区目录必须落在同步 root 内。");

        var recycled = Directory.GetFiles(trash, "f.txt", SearchOption.AllDirectories);
        Assert.NotEmpty(recycled);
    }

    [Fact]
    public void root里的回收区目录不会被同步到对端()
    {
        // 扫描器排除任意层级的 .filesync-trash —— 否则旧版本会被同步到对端，
        // 并在对端也长出一个回收区（回环）。
        Directory.CreateDirectory(Path.Combine(_rootA, ReservedPaths.TrashDirectoryName));
        File.WriteAllText(Path.Combine(_rootA, ReservedPaths.TrashDirectoryName, "old.txt"), "old");

        var add = Run("task", "add", "--task-id", "esr2", "--name", "不回收区", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "esr2", "--run").Code);

        Assert.False(Directory.Exists(Path.Combine(_rootB, ReservedPaths.TrashDirectoryName)));
        Assert.Empty(Directory.GetDirectories(_rootB, ReservedPaths.TrashDirectoryName, SearchOption.AllDirectories));
    }

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error, new StringReader(string.Empty));

        return (code, output.ToString(), error.ToString());
    }
}
