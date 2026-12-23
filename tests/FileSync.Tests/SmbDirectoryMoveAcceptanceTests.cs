using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Host;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 改名就地搬移**阶段 2：目录整棵搬**在**真 NAS**上的验收（待办 #42）。
///
/// 前面 <see cref="DirectoryMoveEndToEndTests"/> 只跑真 NTFS 两端；
/// 这里把 B 端换成真实 SMB UNC 根（<c>FILESYNC_PROBE_SMB_ROOT</c>），走 **Host CLI 全链路**，
/// 守住真 NAS 上的三条：
/// <list type="number">
/// <item>整棵目录改名 → 对端是**一次整棵目录搬**（远端文件身份不变 = 没重传）、远端旧目录不在、
/// 远端回收区为空、下一轮自动收敛；</item>
/// <item>目录里有一个成员「改名 + 改内容」→ <c>directoryMoveCount = 0</c>，退回文件级但结果正确；</item>
/// <item>目录整棵搬的端点语义在 SMB 上成立：目标已存在一律拒绝（绝不覆盖）、源是文件 / 不存在一律失败。</item>
/// </list>
///
/// 未设置 <c>FILESYNC_PROBE_SMB_ROOT</c> 时整类跳过（<see cref="SmbFactAttribute"/>）。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SmbDirectoryMoveAcceptanceTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _localRoot;

    private readonly string _nasRoot;

    private readonly string _nasStateRoot;

    private readonly WindowsFileSystemEndpoint _nasEndpoint;

    private readonly List<string> _createdOnNas = [];

    public SmbDirectoryMoveAcceptanceTests()
    {
        var shareRoot = SmbTestEndpoint.Root
            ?? throw new InvalidOperationException("SMB 端点未配置。");

        _root = Path.Combine(Path.GetTempPath(), $"filesync-smbdirmove-{Guid.NewGuid():N}"[..34]);
        _dataRoot = Path.Combine(_root, "data");
        _localRoot = Path.Combine(_root, "local");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_localRoot);

        _nasRoot = Path.Combine(shareRoot, $"filesync-dirmove-{Guid.NewGuid():N}"[..36]);
        Directory.CreateDirectory(_nasRoot);
        _createdOnNas.Add(_nasRoot);

        // NAS 侧状态目录必须落在同一个共享里（回收区不得跨卷复制 + 删除）。
        _nasStateRoot = Path.Combine(shareRoot, $"filesync-dirmove-state-{Guid.NewGuid():N}"[..44]);
        Directory.CreateDirectory(_nasStateRoot);
        _createdOnNas.Add(_nasStateRoot);

        // 只用来读远端文件身份：真 NAS 探针会给端点声明 StableFileId。
        _nasEndpoint = WindowsFileSystemEndpoint.CreateProbed(_nasRoot, resolveFileIds: true);
    }

    public void Dispose()
    {
        foreach (var path in _createdOnNas)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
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

    /// <summary>
    /// 真 NAS：整棵目录改名 → 对端一次整棵搬（远端文件身份不变）、内容一致、旧目录不在、
    /// 远端回收区为空、下一轮自动收敛。
    /// </summary>
    [SmbFact]
    public async Task 真NAS_整棵目录改名_对端一次整棵搬_文件ID不变_回收区为空_下一轮收敛()
    {
        WriteFile(_localRoot, "photos/2024/a.txt", "aaa");
        WriteFile(_localRoot, "photos/2024/b.txt", "bbb");
        WriteFile(_localRoot, "photos/2024/sub/c.txt", "ccc");

        var taskId = AddTask("dirmove");
        var first = Run("--json", "sync", "--task-id", taskId, "--run");
        Assert.Equal(ExitCodes.Success, first.Code);

        Assert.True(File.Exists(Path.Combine(_nasRoot, "photos/2024/a.txt")));
        Assert.True(File.Exists(Path.Combine(_nasRoot, "photos/2024/sub/c.txt")));

        var identityBefore = await _nasEndpoint.GetFileIdentityAsync(
            RelativePath.Parse("photos/2024/a.txt"),
            CancellationToken.None);
        Assert.False(string.IsNullOrEmpty(identityBefore));

        // 现场动作：本地整棵目录改名（真 NTFS Directory.Move）。
        Directory.Move(Path.Combine(_localRoot, "photos"), Path.Combine(_localRoot, "pics"));

        var result = Run("--json", "sync", "--task-id", taskId, "--run");
        Assert.Equal(ExitCodes.Success, result.Code);

        var plan = JsonNode.Parse(result.Output)!["result"]!["plan"]!;
        Assert.Equal(1, plan["moveCount"]!.GetValue<int>());
        Assert.Equal(1, plan["directoryMoveCount"]!.GetValue<int>());
        Assert.Equal(0, plan["copyCount"]!.GetValue<int>());
        Assert.Equal(1, plan["itemCount"]!.GetValue<int>());

        Assert.True(Directory.Exists(Path.Combine(_nasRoot, "pics")));
        Assert.False(Directory.Exists(Path.Combine(_nasRoot, "photos")));
        Assert.Equal("aaa", File.ReadAllText(Path.Combine(_nasRoot, "pics/2024/a.txt")));
        Assert.Equal("bbb", File.ReadAllText(Path.Combine(_nasRoot, "pics/2024/b.txt")));
        Assert.Equal("ccc", File.ReadAllText(Path.Combine(_nasRoot, "pics/2024/sub/c.txt")));

        // ★ 身份不变 = 远端是同一个文件被整棵搬走了（SMB Directory.Move 没退化成复制）。
        var identityAfter = await _nasEndpoint.GetFileIdentityAsync(
            RelativePath.Parse("pics/2024/a.txt"),
            CancellationToken.None);
        Assert.Equal(identityBefore, identityAfter);

        // 远端回收区一条都没有。
        Assert.Equal(0, RecycleFileCount());

        // 下一轮自动收敛：不再有搬移，也不再有复制。
        var second = Run("--json", "sync", "--task-id", taskId, "--run");
        Assert.Equal(ExitCodes.Success, second.Code);

        var secondPlan = JsonNode.Parse(second.Output)!["result"]!["plan"]!;
        Assert.Equal(0, secondPlan["moveCount"]!.GetValue<int>());
        Assert.Equal(0, secondPlan["directoryMoveCount"]!.GetValue<int>());
        Assert.Equal(0, secondPlan["copyCount"]!.GetValue<int>());
    }

    /// <summary>
    /// 真 NAS：目录里有一个成员「改名 + 改内容」→ 整组放弃，退回文件级
    /// （<c>directoryMoveCount</c> 必须为 0），结果仍然正确、远端回收区为空、下一轮收敛。
    /// </summary>
    [SmbFact]
    public void 真NAS_目录成员内容不同源_不整棵搬_退回文件级但结果正确()
    {
        WriteFile(_localRoot, "photos/2024/a.txt", "aaa");
        WriteFile(_localRoot, "photos/2024/b.txt", "旧内容");

        var taskId = AddTask("dirmovefallback");
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", taskId, "--run").Code);
        Assert.True(File.Exists(Path.Combine(_nasRoot, "photos/2024/b.txt")));

        // 现场动作：整棵目录改名 + 同时改了其中一个成员的内容。
        Directory.Move(Path.Combine(_localRoot, "photos"), Path.Combine(_localRoot, "pics"));
        WriteFile(_localRoot, "pics/2024/b.txt", "新内容，比原来长一些");

        var result = Run("--json", "sync", "--task-id", taskId, "--run");
        Assert.Equal(ExitCodes.Success, result.Code);

        var plan = JsonNode.Parse(result.Output)!["result"]!["plan"]!;
        Assert.Equal(0, plan["directoryMoveCount"]!.GetValue<int>());
        Assert.Equal(1, plan["moveCount"]!.GetValue<int>());

        Assert.True(Directory.Exists(Path.Combine(_nasRoot, "pics")));
        Assert.False(Directory.Exists(Path.Combine(_nasRoot, "photos")));
        Assert.Equal("aaa", File.ReadAllText(Path.Combine(_nasRoot, "pics/2024/a.txt")));
        Assert.Equal("新内容，比原来长一些", File.ReadAllText(Path.Combine(_nasRoot, "pics/2024/b.txt")));

        Assert.Equal(0, RecycleFileCount());

        var second = Run("--json", "sync", "--task-id", taskId, "--run");
        Assert.Equal(ExitCodes.Success, second.Code);

        var secondPlan = JsonNode.Parse(second.Output)!["result"]!["plan"]!;
        Assert.Equal(0, secondPlan["moveCount"]!.GetValue<int>());
        Assert.Equal(0, secondPlan["directoryMoveCount"]!.GetValue<int>());
        Assert.Equal(0, secondPlan["copyCount"]!.GetValue<int>());
    }

    /// <summary>
    /// 真 NAS 上的端点语义：目录整棵搬「目标已存在一律拒绝、绝不覆盖」；
    /// 源是文件 / 源不存在一律失败（让上层退回复制路径，而不是把文件当目录搬）。
    /// </summary>
    [SmbFact]
    public async Task 真NAS_目录搬移目标已存在_拒绝不覆盖_源是文件或不存在_失败()
    {
        Directory.CreateDirectory(Path.Combine(_nasRoot, "src/sub"));
        File.WriteAllText(Path.Combine(_nasRoot, "src/sub/x.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_nasRoot, "dst"));
        File.WriteAllText(Path.Combine(_nasRoot, "dst/keep.txt"), "不得被覆盖");

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(_nasRoot);

        var blocked = await endpoint.MoveDirectoryAsync(
            RelativePath.Parse("src"),
            RelativePath.Parse("dst"),
            CancellationToken.None);
        Assert.False(blocked.Succeeded);
        Assert.True(Directory.Exists(Path.Combine(_nasRoot, "src/sub")));
        Assert.Equal("不得被覆盖", File.ReadAllText(Path.Combine(_nasRoot, "dst/keep.txt")));

        File.WriteAllText(Path.Combine(_nasRoot, "plain.txt"), "file");
        var sourceIsFile = await endpoint.MoveDirectoryAsync(
            RelativePath.Parse("plain.txt"),
            RelativePath.Parse("plain-moved.txt"),
            CancellationToken.None);
        Assert.False(sourceIsFile.Succeeded);
        Assert.True(File.Exists(Path.Combine(_nasRoot, "plain.txt")));

        var missingSource = await endpoint.MoveDirectoryAsync(
            RelativePath.Parse("no-such-dir"),
            RelativePath.Parse("no-such-dir-new"),
            CancellationToken.None);
        Assert.False(missingSource.Succeeded);
        Assert.False(Directory.Exists(Path.Combine(_nasRoot, "no-such-dir-new")));
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>建任务并返回 task id。</summary>
    private string AddTask(string suffix)
    {
        var taskId = $"smbdm-{suffix}-{Guid.NewGuid():N}"[..24];

        var result = Run([
            "task", "add",
            "--name", "目录搬移验收",
            "--root-a", _localRoot,
            "--root-b", _nasRoot,
            "--state-root-b", _nasStateRoot,
            "--task-id", taskId,
        ]);

        Assert.Equal(ExitCodes.Success, result.Code);

        return taskId;
    }

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }

    private int RecycleFileCount()
    {
        var recycle = Path.Combine(_nasStateRoot, ReservedPaths.RecycleDirectoryName);

        return Directory.Exists(recycle)
            ? Directory.EnumerateFiles(recycle, "*", SearchOption.AllDirectories).Count()
            : 0;
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
    }
}
