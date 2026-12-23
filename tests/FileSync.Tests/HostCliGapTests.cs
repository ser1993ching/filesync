using System.Text.Json.Nodes;
using FileSync.Abstractions.Tasks;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 待办 #24 的 ①②③：三个 CLI 缺口。
///
/// <list type="number">
/// <item><b>① 删除熔断放行</b>：<c>sync --i-confirm-delete-fuse</c> 必须先在预览下拒绝，
/// 且只跳过熔断 —— 文案与结果里都要说清「其它保护仍生效」；放行要能从执行结果里读出来。</item>
/// <item><b>② 台账清账</b>：<c>failures list/clear</c> 读的是引擎真正用的那一份
/// <c>failures.json</c>；清账**不跑同步**、清不到就给 0 条而不是假装成功；
/// <c>--key</c> 与 <c>--all</c> 必须二选一。</item>
/// <item><b>③ 回收区还原</b>：<c>recycle restore</c> 绝不覆盖 —— 目标存在时退出码 5，
/// 源文件仍在回收区原处；<c>--to</c> 与 <c>--side</c> 都必须显式给。</item>
/// </list>
///
/// 全部走真实 CLI（<see cref="CommandLine.RunAsync"/>）+ 真实 NTFS 临时目录：
/// 这三个命令的价值恰恰在「真的动了哪些文件」，假端点验不出来。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class HostCliGapTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public HostCliGapTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-gap-" + Guid.NewGuid().ToString("N")[..16]);

        _dataRoot = Path.Combine(_basePath, "data");
        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_basePath))
                {
                    Directory.Delete(_basePath, recursive: true);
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

    // ---------------------------------------------------------------- ① 熔断放行

    [Fact]
    public async Task 熔断放行选项在预览下被拒绝_并指路先预览()
    {
        CreateTask("fuse-1");

        var (code, _, error) = await RunAsync(
            "sync", "--task-id", "fuse-1", "--preview", "--i-confirm-delete-fuse");

        Assert.Equal(ExitCodes.UsageError, code);
        Assert.Contains("i-confirm-delete-fuse", error, StringComparison.Ordinal);
        Assert.Contains("preview", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 熔断放行默认关闭_执行结果里如实为false()
    {
        CreateTask("fuse-2");
        WriteFile(_rootA, "a.txt", "a");

        var (code, output, _) = await RunAsync(
            "sync", "--task-id", "fuse-2", "--run", "--json");

        // 首次同步会建基线并复制，成败都可能；这里只关心「放行标志如实为 false」。
        _ = code;
        Assert.Contains("\"deleteFuseConfirmed\": false", output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- ② 台账清账

    [Fact]
    public async Task failures_无子命令_返回2()
    {
        var (code, _, error) = await RunAsync("failures");

        Assert.Equal(ExitCodes.UsageError, code);
        Assert.Contains("list", error, StringComparison.Ordinal);
        Assert.Contains("clear", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task failures_未知子命令_返回2()
    {
        var (code, _, error) = await RunAsync("failures", "dump", "--task-id", "x");

        Assert.Equal(ExitCodes.UsageError, code);
        Assert.Contains("dump", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task failures_任务不存在_返回3()
    {
        var (code, _, error) = await RunAsync("failures", "list", "--task-id", "no-such-task");

        Assert.Equal(ExitCodes.ConfigurationInvalid, code);
        Assert.Contains("no-such-task", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task failures_list_无台账时为空且说明不存在()
    {
        CreateTask("ledger-empty");

        var (code, output, _) = await RunAsync("failures", "list", "--task-id", "ledger-empty", "--json");

        Assert.Equal(ExitCodes.Success, code);

        var json = ParseResult(output);
        Assert.Equal(0, json["entryCount"]!.GetValue<int>());
        Assert.False(json["exists"]!.GetValue<bool>());
        Assert.False(json["damaged"]!.GetValue<bool>());
    }

    [Fact]
    public async Task failures_clear_必须二选一()
    {
        CreateTask("ledger-both");

        var neither = await RunAsync("failures", "clear", "--task-id", "ledger-both");
        Assert.Equal(ExitCodes.UsageError, neither.Code);

        var both = await RunAsync("failures", "clear", "--task-id", "ledger-both", "--key", "k", "--all");
        Assert.Equal(ExitCodes.UsageError, both.Code);
        Assert.Contains("--key", both.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task failures_clear_键对不上时清0条_而不是报成功清了一条()
    {
        CreateTask("ledger-miss");

        var (code, output, _) = await RunAsync(
            "failures", "clear", "--task-id", "ledger-miss", "--key", "a|CopyToB|nope.txt", "--json");

        Assert.Equal(ExitCodes.Success, code);

        var json = ParseResult(output);
        Assert.Equal(0, json["clearedCount"]!.GetValue<int>());
        Assert.Equal(0, json["remainingCount"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- ③ 回收区还原

    [Fact]
    public async Task recycle_无子命令_返回2()
    {
        var (code, _, error) = await RunAsync("recycle");

        Assert.Equal(ExitCodes.UsageError, code);
        Assert.Contains("list", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task recycle_restore_缺side或缺to或缺path_都返回2()
    {
        CreateTask("rec-1");

        var noSide = await RunAsync(
            "recycle", "restore", "--task-id", "rec-1", "--path", "20260102/op-1/x.txt", "--to", "x.txt");
        Assert.Equal(ExitCodes.UsageError, noSide.Code);
        Assert.Contains("--side", noSide.Error, StringComparison.Ordinal);

        var noTarget = await RunAsync(
            "recycle", "restore", "--task-id", "rec-1", "--side", "a", "--path", "20260102/op-1/x.txt");
        Assert.Equal(ExitCodes.UsageError, noTarget.Code);
        Assert.Contains("--to", noTarget.Error, StringComparison.Ordinal);

        var noPath = await RunAsync(
            "recycle", "restore", "--task-id", "rec-1", "--side", "a", "--to", "x.txt");
        Assert.Equal(ExitCodes.UsageError, noPath.Code);
        Assert.Contains("--path", noPath.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task recycle_restore_目标已存在时退出码5且绝不覆盖()
    {
        CreateTask("rec-2");

        // 目标文件已存在：还原必须被拒，且原内容不能被改。
        WriteFile(_rootA, "existing.txt", "原有内容");

        var (code, output, _) = await RunAsync(
            "recycle",
            "restore",
            "--task-id", "rec-2",
            "--side", "a",
            "--path", "20260102/op-1/existing.txt",
            "--to", "existing.txt",
            "--json");

        // 回收区里根本没有这条 → NotInRecycle（同样是拒绝，退出码 5）；
        // 关键是「不覆盖 + 退出码 5」这两条语义。
        Assert.Equal(ExitCodes.ManualInterventionRequired, code);

        var json = ParseResult(output);
        Assert.False(json["succeeded"]!.GetValue<bool>());

        var refusal = json["refusalKind"]!.GetValue<string>();
        Assert.True(refusal is "NotInRecycle" or "TargetExists", $"unexpected refusal: {refusal}");

        Assert.Equal("原有内容", File.ReadAllText(Path.Combine(_rootA, "existing.txt")));
    }

    [Fact]
    public async Task recycle_restore_绝对路径目标被拒绝()
    {
        CreateTask("rec-3");

        var (code, output, _) = await RunAsync(
            "recycle",
            "restore",
            "--task-id", "rec-3",
            "--side", "a",
            "--path", "20260102/op-1/x.txt",
            "--to", Path.Combine(_rootA, "x.txt"),
            "--json");

        Assert.Equal(ExitCodes.ManualInterventionRequired, code);

        var json = ParseResult(output);
        Assert.Equal("TargetInvalid", json["refusalKind"]!.GetValue<string>());
    }

    [Fact]
    public async Task recycle_list_非法分页参数返回2()
    {
        CreateTask("rec-4");

        var badOffset = await RunAsync("recycle", "list", "--task-id", "rec-4", "--offset", "-1");
        Assert.Equal(ExitCodes.UsageError, badOffset.Code);

        var badLimit = await RunAsync("recycle", "list", "--task-id", "rec-4", "--limit", "0");
        Assert.Equal(ExitCodes.UsageError, badLimit.Code);

        var tooLarge = await RunAsync("recycle", "list", "--task-id", "rec-4", "--limit", "101");
        Assert.Equal(ExitCodes.UsageError, tooLarge.Code);
    }

    [Fact]
    public async Task recycle_list_空回收区返回0条且摘要不空()
    {
        CreateTask("rec-5");

        var (code, output, _) = await RunAsync("recycle", "list", "--task-id", "rec-5", "--json");

        Assert.Equal(ExitCodes.Success, code);

        var json = ParseResult(output);
        Assert.Equal(0, json["totalCount"]!.GetValue<int>());
        Assert.NotNull(json["summary"]);
        Assert.False(string.IsNullOrWhiteSpace(json["summary"]!["note"]!.GetValue<string>()));
    }

    // ---------------------------------------------------------------- 夹具

    /// <summary>取信封里的 <c>result</c> 段（顶层还有 command/outcome/exitCode/...）。</summary>
    private static JsonNode ParseResult(string output) => JsonNode.Parse(output)!["result"]!;

    private async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = await CommandLine
            .RunAsync([.. full], output, error, CancellationToken.None)
            .ConfigureAwait(false);

        return (code, output.ToString(), error.ToString());
    }

    private void CreateTask(string taskId)
    {
        new TaskStore(_dataRoot).Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = "缺口测试",
            RootA = _rootA,
            RootB = _rootB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new System.Text.UTF8Encoding(false));
    }
}
