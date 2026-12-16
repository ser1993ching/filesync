using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Model;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Sync;
using FileSync.Host;
using FileSync.Host.Commands;
using FileSync.Storage.Leases;

namespace FileSync.Tests;

/// <summary>
/// T2.4 Host 侧开关：<c>task add --lease</c> → <c>sync</c> / <c>monitor</c> 走任务租约。
///
/// 守三条不变量（都是数据安全级）：
/// <list type="number">
/// <item>不启用（默认）时不建租约文件、行为与单客户端完全一致；</item>
/// <item>启用后租约文件在 <c>&lt;tasks/&gt;&lt;taskId&gt;/lease.json</c>（与 IPC 列表读的是同一份），
/// 被别的客户端持有时 <c>sync --run</c> **整轮不启动**（退出码 6、一个文件都不写），
/// 而 <c>--preview</c> 仍可用（预览不拿租约）；</item>
/// <item>端点能力档案里没有 <c>ReliableLease</c> 时明确拒绝（退出码 3）——
/// 在不支持可靠锁的服务端上开多客户端 = 假装互斥。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class LeaseHostCliTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _rootA;

    private readonly string _rootB;

    public LeaseHostCliTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-leasecli-{Guid.NewGuid():N}"[..28]);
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

    // ---------------------------------------------------------------- 默认不启用

    [Fact]
    public void 默认不启用租约_同步不带leaseId_且不建lease文件()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_rootB, "b.txt"), "b");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "t-def", "--name", "默认",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var sync = Run("--json", "sync", "--task-id", "t-def", "--run");
        Assert.Equal(ExitCodes.Success, sync.Code);

        var lease = JsonNode.Parse(sync.Output)!["result"]!["lease"]!.AsObject();
        Assert.False(lease["enabled"]!.GetValue<bool>());
        Assert.Null(lease["leaseId"]);
        Assert.False(lease["verifiedBeforeExecution"]!.GetValue<bool>());

        Assert.False(File.Exists(LeasePath("t-def")), "未启用租约时不得写 lease.json");

        var list = Run("--json", "task", "list");
        var task = JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
        Assert.False(task["lease"]!.GetValue<bool>());
    }

    // ---------------------------------------------------------------- 启用

    [Fact]
    public void task_add_lease_任务定义可见()
    {
        var add = Run(
            "task", "add", "--task-id", "t-on", "--name", "租约",
            "--root-a", _rootA, "--root-b", _rootB, "--lease");

        Assert.Equal(ExitCodes.Success, add.Code);

        var list = Run("--json", "task", "list");
        var task = JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
        Assert.True(task["lease"]!.GetValue<bool>());

        var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("\"lease\": true", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void 启用租约跑一轮_拿到leaseId_复核过_结束后释放()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_rootB, "b.txt"), "b");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "t-ok", "--name", "正常",
            "--root-a", _rootA, "--root-b", _rootB, "--lease").Code);

        var sync = Run("--json", "sync", "--task-id", "t-ok", "--run");
        Assert.Equal(ExitCodes.Success, sync.Code);

        var lease = JsonNode.Parse(sync.Output)!["result"]!["lease"]!.AsObject();
        Assert.True(lease["enabled"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(lease["leaseId"]!.GetValue<string>()), "本轮必须持有租约标识");
        Assert.True(lease["verifiedBeforeExecution"]!.GetValue<bool>());

        // 同步真的做了（文件被复制），且结束后租约被释放（文件不在）。
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));
        Assert.False(File.Exists(LeasePath("t-ok")), "本轮结束后必须释放自己的租约");
    }

    [Fact]
    public async Task 租约被别的客户端持有_run整体不启动退出6_一个文件都不写()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "a-from-A");
        File.WriteAllText(Path.Combine(_rootB, "b.txt"), "b-from-B");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "t-held", "--name", "被占用",
            "--root-a", _rootA, "--root-b", _rootB, "--lease").Code);

        // 模拟另一个客户端先拿到租约（未过期）。
        var held = await new FileLeaseProvider(LeasePath("t-held"))
            .TryAcquireAsync("t-held", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(held.Acquired, "测试自己要先拿到租约");
        var holderId = held.Lease!.LeaseId.Value;

        var sync = Run("--json", "sync", "--task-id", "t-held", "--run");

        // 另一个客户端拿着租约 = 本轮整轮不启动（环境问题，等对方释放/过期后重试）。
        Assert.Equal(ExitCodes.EndpointUnavailable, sync.Code);

        var error = JsonNode.Parse(sync.Output)!["error"]!.AsObject();
        var message = error["message"]!.GetValue<string>();
        Assert.Contains("租约", message, StringComparison.Ordinal);
        Assert.Contains(holderId, message, StringComparison.Ordinal);
        Assert.Contains("不启动", message, StringComparison.Ordinal);

        // **一个字节都没写**：A 没来、B 没走。
        Assert.False(File.Exists(Path.Combine(_rootB, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_rootA, "b.txt")));

        // 别人的租约没被动（还是同一个 LeaseId）。
        var still = await new FileLeaseProvider(LeasePath("t-held"))
            .QueryAsync("t-held", CancellationToken.None);
        Assert.Equal(holderId, still!.LeaseId.Value);
    }

    [Fact]
    public async Task 租约被别的客户端持有_预览仍可用_且不碰租约()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "t-prev", "--name", "预览",
            "--root-a", _rootA, "--root-b", _rootB, "--lease").Code);

        var held = await new FileLeaseProvider(LeasePath("t-prev"))
            .TryAcquireAsync("t-prev", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(held.Acquired);

        var preview = Run("--json", "sync", "--task-id", "t-prev", "--preview");
        Assert.Equal(ExitCodes.Success, preview.Code);

        var lease = JsonNode.Parse(preview.Output)!["result"]!["lease"]!.AsObject();
        Assert.True(lease["enabled"]!.GetValue<bool>());
        Assert.Null(lease["leaseId"]);

        // 预览绝不拿租约、也不释放别人的：
        var still = await new FileLeaseProvider(LeasePath("t-prev"))
            .QueryAsync("t-prev", CancellationToken.None);
        Assert.Equal(held.Lease!.LeaseId.Value, still!.LeaseId.Value);
    }

    [Fact]
    public async Task monitor_租约被别的客户端持有_算跳过轮不计失败_退出0()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "t-mon", "--name", "监控",
            "--root-a", _rootA, "--root-b", _rootB, "--lease").Code);

        var held = await new FileLeaseProvider(LeasePath("t-mon"))
            .TryAcquireAsync("t-mon", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(held.Acquired);

        var monitor = Run(
            "--json", "monitor", "--task-id", "t-mon",
            "--interval", "1h", "--max-rounds", "1");

        // 另一个客户端在同步不是失败：监控报告「跳过一轮」，退出码 0。
        Assert.Equal(ExitCodes.Success, monitor.Code);

        var result = JsonNode.Parse(monitor.Output)!["result"]!.AsObject();
        Assert.Equal(1, result["rounds"]!.GetValue<int>());
        Assert.Equal(1, result["leaseHeldRounds"]!.GetValue<int>());
        Assert.Equal(0, result["failedRounds"]!.GetValue<int>());
        Assert.Equal(0, result["manualRounds"]!.GetValue<int>());
        Assert.True(result["lease"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(1, result["lease"]!["heldRounds"]!.GetValue<int>());

        // 同样一个字节没写。
        Assert.False(File.Exists(Path.Combine(_rootB, "any.txt")));
    }

    // ---------------------------------------------------------------- 能力门槛

    [Fact]
    public void 端点是假能力_缺ReliableLease时启用lease被明确拒绝()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(output, error, json: false, _dataRoot);

        var definition = new TaskDefinition
        {
            TaskId = "t-cap",
            Name = "能力",
            RootA = _rootA,
            RootB = _rootB,
            Lease = true,
        };

        // FakeEndpoint 默认能力档案里没有 ReliableLease（只有 AtomicCreate 等）。
        var task = new SyncTask
        {
            TaskId = "t-cap",
            Name = "能力",
            EndpointA = new FakeEndpoint(),
            EndpointB = new FakeEndpoint(),
        };

        var lease = LeaseOptions.Resolve(context, definition, task, out var why);

        Assert.Null(lease);
        Assert.NotNull(why);
        Assert.Contains("ReliableLease", why, StringComparison.Ordinal);
        Assert.Contains("A 侧", why, StringComparison.Ordinal);
    }

    [Fact]
    public void 两端都有ReliableLease时_Resolve给出任务数据目录下的lease文件()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(output, error, json: false, _dataRoot);

        var definition = new TaskDefinition
        {
            TaskId = "t-cap2",
            Name = "能力2",
            RootA = _rootA,
            RootB = _rootB,
            Lease = true,
        };

        var a = new FakeEndpoint();
        a.Descriptor = a.Descriptor with { Capabilities = a.Descriptor.Capabilities | EndpointCapabilities.ReliableLease };
        var b = new FakeEndpoint();
        b.Descriptor = b.Descriptor with { Capabilities = b.Descriptor.Capabilities | EndpointCapabilities.ReliableLease };

        var task = new SyncTask
        {
            TaskId = "t-cap2",
            Name = "能力2",
            EndpointA = a,
            EndpointB = b,
        };

        var wiring = LeaseOptions.Resolve(context, definition, task, out var why);

        Assert.Null(why);
        Assert.NotNull(wiring);
        Assert.Equal(LeasePath("t-cap2"), ((FileLeaseProvider)wiring!.Provider).LeasePath);

        // 没开开关时返回 null（与单客户端完全一致）。
        var off = LeaseOptions.Resolve(context, definition with { Lease = false }, task, out var whyOff);
        Assert.Null(off);
        Assert.Null(whyOff);
    }

    // ---------------------------------------------------------------- 辅助

    private string LeasePath(string taskId) => Path.Combine(_dataRoot, "tasks", taskId, "lease.json");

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
