using System.Text.Json.Nodes;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Host;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// journal 自动收敛阈值**可配**（Q2 定稿 + P6，WORKLOG §151.9 / §155）。
///
/// 用户拍板：阈值 8 MB（对内存峰值的正解方向）；原台账的 256 MB / 未收敛数上限 /
/// 按天保留 / 压缩前备份作废。缺的最后一格是**CLI 可配**：<c>task add --journal-compact-mb</c>。
///
/// 盯四条：
/// <list type="number">
/// <item><b>默认值</b>：不配置 = 引擎默认 8 MB（老任务零行为变化）；</item>
/// <item><b>CLI 可配</b>：<c>--journal-compact-mb</c>，0 = 显式关闭，负数 / 非数字 = 用法错误；</item>
/// <item><b>真的接到引擎上</b>：配置值要进 <c>SyncEngineOptions.JournalCompactThresholdBytes</c>；</item>
/// <item><b>看得见 + 往返不丢</b>：<c>status --json</c> 可见；UI 改配置不能把 CLI 配的值抹回默认。</item>
/// </list>
/// </summary>
public sealed class JournalCompactThresholdTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public JournalCompactThresholdTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-journal-compact-" + Guid.NewGuid().ToString("N"));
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
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 不配置时引擎用默认8MB_老任务零行为变化()
    {
        var workspace = Workspace(thresholdMb: null);

        Assert.Equal(8L * 1024 * 1024, workspace.BuildEngineOptions().JournalCompactThresholdBytes);
    }

    [Fact]
    public void 配置的阈值真的接到引擎上()
    {
        var workspace = Workspace(thresholdMb: 16);

        Assert.Equal(16L * 1024 * 1024, workspace.BuildEngineOptions().JournalCompactThresholdBytes);
    }

    [Fact]
    public void 零表示显式关闭_引擎收到非正值即不收敛()
    {
        var workspace = Workspace(thresholdMb: 0);

        Assert.Equal(0, workspace.BuildEngineOptions().JournalCompactThresholdBytes);
    }

    [Fact]
    public void CLI可以配置阈值并回填生效值()
    {
        var add = Run("task", "add", "--name", "16MB", "--root-a", _rootA, "--root-b", _rootB, "--journal-compact-mb", "16");
        Assert.Equal(ExitCodes.Success, add.Code);

        var compact = FirstTask()["journalCompact"]!.AsObject();
        Assert.True(compact["configured"]!.GetValue<bool>());
        Assert.Equal(16, compact["thresholdMb"]!.GetValue<long>());
    }

    [Fact]
    public void 不配置时状态里标未配置_并回填默认值()
    {
        var add = Run("task", "add", "--name", "默认", "--root-a", _rootA, "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var compact = FirstTask()["journalCompact"]!.AsObject();
        Assert.False(compact["configured"]!.GetValue<bool>());
        Assert.Equal(8, compact["thresholdMb"]!.GetValue<long>());
    }

    [Fact]
    public void 零会落盘并如实显示关闭()
    {
        var add = Run("task", "add", "--name", "关闭", "--root-a", _rootA, "--root-b", _rootB, "--journal-compact-mb", "0");
        Assert.Equal(ExitCodes.Success, add.Code);

        var compact = FirstTask()["journalCompact"]!.AsObject();
        Assert.True(compact["configured"]!.GetValue<bool>());
        Assert.Equal(0, compact["thresholdMb"]!.GetValue<long>());

        var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("journalCompactThresholdMb", raw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    public void 非法阈值是用法错误_退出码2(string value)
    {
        var add = Run("task", "add", "--name", "非法", "--root-a", _rootA, "--root-b", _rootB, "--journal-compact-mb", value);

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains("--journal-compact-mb", add.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    private JsonObject FirstTask()
    {
        var list = Run("--json", "task", "list");
        Assert.Equal(ExitCodes.Success, list.Code);

        return JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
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

    private TaskWorkspace Workspace(long? thresholdMb)
    {
        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, stateRootPath: _dataRoot);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, stateRootPath: _dataRoot);

        var task = new SyncTask
        {
            TaskId = "journal-compact",
            Name = "journal-compact",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
            JournalCompactThresholdMb = thresholdMb,
        };

        return TaskWorkspace.Create(_dataRoot, task);
    }
}
