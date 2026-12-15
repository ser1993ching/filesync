using System.Text.Json.Nodes;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// <c>monitor</c> 命令在**远端（SMB）一侧**的事件源接线（阶段 3 T3.3）。
///
/// 三件事：
/// <list type="number">
/// <item>能力探测成立时，远端一侧要装 <b>SMB 变化通知</b> 事件源；</item>
/// <item>装上也必须如实说「仅提示、不可靠」—— 不许让人以为远端一变就立刻同步；</item>
/// <item>本地一侧仍然装 FSW，两侧的事件源不能串（一个必然静默失效）。</item>
/// </list>
///
/// 需要真实 SMB 端点：环境变量 <c>FILESYNC_PROBE_SMB_ROOT</c>。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class HostCliMonitorSmbSourceTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _localRoot;

    private readonly string _nasRoot;

    private readonly string _nasStateRoot;

    public HostCliMonitorSmbSourceTests()
    {
        var shareRoot = SmbTestEndpoint.Root
            ?? throw new InvalidOperationException("SMB 端点未配置。");

        _root = Path.Combine(Path.GetTempPath(), $"filesync-mon-smb-{Guid.NewGuid():N}"[..28]);
        _dataRoot = Path.Combine(_root, "data");
        _localRoot = Path.Combine(_root, "local");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_localRoot);

        _nasRoot = Path.Combine(shareRoot, $"filesync-mon-{Guid.NewGuid():N}"[..36]);
        Directory.CreateDirectory(_nasRoot);

        // NAS 侧的状态目录必须在同一个共享里：否则回收区会变成跨卷复制 + 删除。
        _nasStateRoot = Path.Combine(shareRoot, $"filesync-mon-state-{Guid.NewGuid():N}"[..40]);
        Directory.CreateDirectory(_nasStateRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_nasRoot))
            {
                Directory.Delete(_nasRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        try
        {
            if (Directory.Exists(_nasStateRoot))
            {
                Directory.Delete(_nasStateRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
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

    [SmbFact]
    public void 远端一侧装_smb_变化通知_本地一侧装_fsw()
    {
        var add = Run(
            "task", "add",
            "--name", "监控任务",
            "--root-a", _localRoot,
            "--root-b", _nasRoot,
            "--state-root-b", _nasStateRoot,
            "--task-id", "m1");

        Assert.Equal(ExitCodes.Success, add.Code);

        var result = Run("--json", "monitor", "--task-id", "m1", "--interval", "0", "--max-rounds", "1");

        Assert.Equal(ExitCodes.Success, result.Code);

        var payload = JsonNode.Parse(result.Output)!["result"]!;
        var sources = payload["sources"]!.AsArray();

        Assert.Equal(2, sources.Count);

        var local = sources.Single(s => s!["side"]!.GetValue<string>() == "a")!;
        var remote = sources.Single(s => s!["side"]!.GetValue<string>() == "b")!;

        Assert.Equal("fsw", local["kind"]!.GetValue<string>());
        Assert.Equal("smbcn", remote["kind"]!.GetValue<string>());

        // 两边都自报不可信：提示只是提示。
        Assert.All(sources, source => Assert.False(source!["reliable"]!.GetValue<bool>()));

        // 必须把「只是提示」说清楚。
        var notes = payload["notes"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains(notes, note => note.Contains("仅提示", StringComparison.Ordinal));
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
}
