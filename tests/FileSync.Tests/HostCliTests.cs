using System.Text.Json;
using System.Text.Json.Nodes;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// Host CLI 的门禁（T1.13）。
///
/// 盯三件事：
/// <list type="number">
/// <item>**退出码是对外契约**：每个失败类别一个码，调用方靠它决定「改配置 / 重试 / 人工处理」；</item>
/// <item><c>--json</c> 的稳定字段必须逐字节可复现（易变内容一律进 diagnostics）；</item>
/// <item>危险输入必须被挡住：数据目录与同步 root 重叠（F15）、不生效的排除规则、重复任务 id。</item>
/// </list>
/// </summary>
public sealed class HostCliTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _rootA;

    private readonly string _rootB;

    /// <summary>被 ACL 拒绝过的目录（用例失败时也要在 Dispose 里恢复，否则临时目录删不掉）。</summary>
    private readonly List<string> _denied = [];

    public HostCliTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-cli-{Guid.NewGuid():N}"[..24]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        foreach (var denied in _denied.ToList())
        {
            AllowRead(denied);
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
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
            // ACL 未能恢复时同上。
        }
    }

    // ---------------------------------------------------------------- 退出码

    [Fact]
    public void 未知命令_返回2()
    {
        var result = Run("frobnicate");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Equal(2, result.Code);
    }

    [Fact]
    public void 未知选项_返回2()
    {
        var result = Run("task", "list", "--wat");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 缺少必填选项_返回2()
    {
        var result = Run("task", "add", "--name", "x");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 排除规则_写法合法_存得进去_T4_5起规则真的生效()
    {
        var result = Run(
            "task", "add",
            "--name", "带排除",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--exclude", "node_modules/",
            "--exclude", "*.tmp");

        Assert.Equal(ExitCodes.Success, result.Code);

        // 规则要真的落进任务清单（不再是「存了但不生效」）。
        var list = Run("--json", "task", "list");

        Assert.Contains("node_modules/", list.Output, StringComparison.Ordinal);
        Assert.Contains("*.tmp", list.Output, StringComparison.Ordinal);
    }

    /// <summary>
    /// ★ 漏写末尾 <c>/</c> 的目录名规则，写入那一刻就要警告。
    ///
    /// <c>node_modules</c> 语法合法、也能存，但只匹配根层同名项 —— 用户以为排掉了
    /// 整个依赖目录，实际全量同步。等用户到 status 里发现时可能已跑过几轮全量。
    /// 而 <c>*.log</c> 这类单段通配现在自动跨层，不该再报警告。
    /// </summary>
    [Fact]
    public void 排除规则_漏写末尾斜杠_写入时给出警告与正确写法()
    {
        var result = Run(
            "task", "add",
            "--name", "漏写斜杠",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--exclude", "node_modules",
            "--exclude", "*.log");

        Assert.Equal(ExitCodes.Success, result.Code);

        var text = string.Join('\n', result.Output);

        // 目录名漏写 '/'：必须警告并给出正确写法。
        Assert.Contains("⚠", text, StringComparison.Ordinal);
        Assert.Contains("node_modules/", text, StringComparison.Ordinal);

        // 单段通配自动跨层，说明里说的是「任意层级」而非警告。
        Assert.Contains("任意层级", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 排除规则_写法非法_返回2_且不建任务()
    {
        var result = Run(
            "task", "add",
            "--name", "带排除",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--exclude", "../escape");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("排除规则", result.Error, StringComparison.Ordinal);

        // 写错的规则不能落盘（用户会以为排掉了）。
        var list = Run("--json", "task", "list");
        Assert.DoesNotContain("escape", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 废弃的_no_recycle_返回2_并指向逐侧策略()
    {
        var result = Run(
            "task", "add",
            "--name", "旧配置",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--no-recycle");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--recycle-a", result.Error, StringComparison.Ordinal);

        // 绝不允许「配置了但不生效」延续：不能建出任务。
        var list = Run("--json", "task", "list");
        Assert.DoesNotContain("旧配置", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 永久删除未显式承认_返回3_且不建任务()
    {
        var result = Run(
            "task", "add",
            "--name", "危险配置",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--recycle-b", "permanent");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("--i-accept-unrecoverable-deletes", result.Error, StringComparison.Ordinal);

        var list = Run("--json", "task", "list");
        Assert.DoesNotContain("危险配置", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 永久删除显式承认后_可建任务_且状态里逐侧可见()
    {
        var add = Run(
            "--json",
            "task", "add",
            "--name", "NAS永久删",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--task-id", "perm-cli",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");

        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("--json", "status", "--task-id", "perm-cli");
        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("\"permanent\"", status.Output.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("acknowledgeUnrecoverableDeletes", status.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void recycle取值非法_返回2()
    {
        var result = Run(
            "task", "add",
            "--name", "坏取值",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--recycle-a", "maybe");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("recycle", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 远端root_默认回收区落在共享内_可以建任务()
    {
        // 2026-12-19 起：端点级状态目录默认落在 **<root>\.filesync-trash**（共享内）——
        // 天然同卷，回收走原子改名，不再出现「远端 + 未配置数据目录 → 跨卷被拒」。
        var result = Run(
            "task", "add",
            "--name", "NAS默认",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share\data");

        Assert.Equal(ExitCodes.Success, result.Code);
    }

    [Fact]
    public void 远端root_配置同共享数据目录_可以建任务且状态里可见()
    {
        var add = Run(
            "--json",
            "task", "add",
            "--name", "NAS同卷",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share\data",
            "--task-id", "nas-same-volume",
            "--state-root-b", @"\\nas\share\.filesync-state");

        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("--json", "status", "--task-id", "nas-same-volume");
        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("stateRoots", status.Output, StringComparison.Ordinal);
        Assert.Contains(".filesync-state", status.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status_json_给出回收区的生效落点_默认落在_root_内的保留目录()
    {
        // 待办 #29 第 3 条：stateRoots 只显示**配置值**（null = 用默认落点），
        // 用户看到 null 会以为「没落点」。必须另给一个「生效落点」字段。
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "effective-root", "--name", "生效落点",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var status = Run("--json", "status", "--task-id", "effective-root");
        Assert.Equal(ExitCodes.Success, status.Code);

        var result = JsonNode.Parse(status.Output)!["result"]!;

        // 既有字段不动（--json 兼容）：配置值仍然是 null。
        Assert.Null(result["stateRoots"]!["a"]);

        var effective = result["effectiveStateRoots"]!;
        var effectiveA = effective["a"]!.GetValue<string>();
        var effectiveB = effective["b"]!.GetValue<string>();

        // 默认落点 = <root>\.filesync-trash（§105 的产品决定）。
        Assert.Equal(
            Path.Combine(Path.GetFullPath(_rootA), ".filesync-trash"),
            effectiveA);
        Assert.Equal(
            Path.Combine(Path.GetFullPath(_rootB), ".filesync-trash"),
            effectiveB);
    }

    [Fact]
    public void status_json_生效落点_显式配置时就是配置值()
    {
        // 显式配置必须落在同步 root 之外（F15-b：root 内只许落在保留目录里）。
        var configured = Path.Combine(_root, "explicit-state");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "explicit-root", "--name", "显式落点",
            "--root-a", _rootA, "--root-b", _rootB,
            "--state-root-a", configured).Code);

        var status = Run("--json", "status", "--task-id", "explicit-root");
        Assert.Equal(ExitCodes.Success, status.Code);

        var result = JsonNode.Parse(status.Output)!["result"]!;

        Assert.Equal(configured, result["stateRoots"]!["a"]!.GetValue<string>());
        Assert.Equal(
            Path.GetFullPath(configured),
            result["effectiveStateRoots"]!["a"]!.GetValue<string>());
    }

    [Fact]
    public void 远端root_永久删除_不要求同卷()
    {
        // permanent 不产生回收对象，跨卷没有额外风险。
        var result = Run(
            "--json",
            "task", "add",
            "--name", "NAS永久删",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share\data",
            "--task-id", "nas-perm-volume",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");

        Assert.Equal(ExitCodes.Success, result.Code);
    }

    [Fact]
    public void 该侧数据目录与同步root重叠_返回3()
    {
        var result = Run(
            "task", "add",
            "--name", "重叠",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--state-root-b", Path.Combine(_rootB, "state"));

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("F15", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void journal压缩_丢过程记录但保住恢复证据_且后续轮次照常()
    {
        // 200 个文件足够产生几千条记录；压缩后必须显著变小，且下一轮同步行为不变。
        for (var i = 0; i < 200; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"f{i}.txt"), new string('x', 200));
        }

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "jc", "--name", "压缩",
            "--root-a", _rootA, "--root-b", _rootB).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "jc", "--run").Code);

        var before = Run("--json", "status", "--task-id", "jc");
        Assert.Equal(ExitCodes.Success, before.Code);
        var bytesBefore = JsonNode.Parse(before.Output)!["result"]!["journalBytes"]!.GetValue<long>();
        Assert.True(bytesBefore > 0, "跑过一轮之后 journal 必须存在");

        var compact = Run("--json", "journal", "--task-id", "jc", "--compact");
        Assert.Equal(ExitCodes.Success, compact.Code);
        var result = JsonNode.Parse(compact.Output)!["result"]!;
        Assert.True(result["performed"]!.GetValue<bool>(), "有已完成操作就必须压缩");
        Assert.True(
            result["recordsAfter"]!.GetValue<int>() < result["recordsBefore"]!.GetValue<int>(),
            "压缩后记录数必须下降");
        Assert.True(
            result["bytesAfter"]!.GetValue<long>() < bytesBefore,
            "压缩后字节数必须下降");

        var after = Run("--json", "status", "--task-id", "jc");
        var bytesAfter = JsonNode.Parse(after.Output)!["result"]!["journalBytes"]!.GetValue<long>();
        Assert.True(bytesAfter < bytesBefore);

        // 压缩不许影响同步语义：下一轮仍然零差异（幂等），说明基线与恢复证据都还在。
        var again = Run("--json", "sync", "--task-id", "jc", "--run");
        Assert.Equal(ExitCodes.Success, again.Code);
        Assert.Contains("\"copyCount\": 0", again.Output, StringComparison.Ordinal);
        Assert.Contains("\"deleteCount\": 0", again.Output, StringComparison.Ordinal);

        // 再压一次：没有可丢的记录 → 明确报告「无需压缩」，而不是假装做了事。
        var second = Run("--json", "journal", "--task-id", "jc", "--compact");
        Assert.Equal(ExitCodes.Success, second.Code);
        Assert.False(JsonNode.Parse(second.Output)!["result"]!["performed"]!.GetValue<bool>());
    }

    [Fact]
    public void journal命令_缺少_compact_返回2()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "jc2", "--name", "压缩",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = Run("journal", "--task-id", "jc2");
        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--compact", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void journal命令_从未跑过的任务_返回3且不建文件()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "jc3", "--name", "压缩",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = Run("journal", "--task-id", "jc3", "--compact");
        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("没有可压缩", result.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- journal 压缩第二刀（Card J）

    [Fact]
    public void journal压缩_低于阈值_跳过且不动文件()
    {
        // 真实跑一轮产生 journal（几百条记录），再用一个远高于它的阈值让压缩跳过。
        for (var i = 0; i < 100; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"t{i}.txt"), new string('y', 100));
        }

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "th1", "--name", "阈值",
            "--root-a", _rootA, "--root-b", _rootB).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "th1", "--run").Code);

        var journalPath = Path.Combine(_dataRoot, "tasks", "th1", "journal", "state.log");
        Assert.True(File.Exists(journalPath), "跑过一轮之后 journal 必须存在");
        var bytesBefore = new FileInfo(journalPath).Length;
        Assert.True(bytesBefore > 0);

        var skipped = Run("--json", "journal", "--task-id", "th1", "--compact", "--if-larger-than", "1GB");
        Assert.Equal(ExitCodes.Success, skipped.Code);

        var result = JsonNode.Parse(skipped.Output)!["result"]!;
        Assert.False(result["performed"]!.GetValue<bool>(), "低于阈值不许压缩");
        Assert.True(result["skipped"]!.GetValue<bool>());
        Assert.Equal(1024L * 1024 * 1024, result["thresholdBytes"]!.GetValue<long>());
        Assert.Equal(bytesBefore, result["journalBytes"]!.GetValue<long>());

        // 跳过的语义是「什么都不动」：字节数一个不变。
        Assert.Equal(bytesBefore, new FileInfo(journalPath).Length);

        // 文本输出必须说清「为什么没做」。
        var text = Run("journal", "--task-id", "th1", "--compact", "--if-larger-than", "1GB");
        Assert.Equal(ExitCodes.Success, text.Code);
        Assert.Contains("跳过", text.Output, StringComparison.Ordinal);
        Assert.Contains("阈值", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void journal压缩_达到阈值_照常压缩()
    {
        for (var i = 0; i < 100; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"t{i}.txt"), new string('y', 100));
        }

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "th2", "--name", "阈值触发",
            "--root-a", _rootA, "--root-b", _rootB).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "th2", "--run").Code);

        var journalPath = Path.Combine(_dataRoot, "tasks", "th2", "journal", "state.log");
        var bytesBefore = new FileInfo(journalPath).Length;
        Assert.True(bytesBefore > 1024, $"journal 应该大于 1KB（实际 {bytesBefore}）");

        // 阈值 1KB，远低于当前大小 → 必须真压缩（不是「有阈值就当跳过」）。
        var compact = Run("--json", "journal", "--task-id", "th2", "--compact", "--if-larger-than", "1KB");
        Assert.Equal(ExitCodes.Success, compact.Code);

        var result = JsonNode.Parse(compact.Output)!["result"]!;
        Assert.True(result["performed"]!.GetValue<bool>(), "达到阈值就必须压缩");
        Assert.False(result["skipped"]!.GetValue<bool>());
        Assert.Equal(1024L, result["thresholdBytes"]!.GetValue<long>());
        Assert.True(
            result["bytesAfter"]!.GetValue<long>() < bytesBefore,
            "压缩后字节数必须下降");
        Assert.True(new FileInfo(journalPath).Length < bytesBefore);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1MB")]
    [InlineData("1.5MB")]
    [InlineData("64TB")]
    [InlineData("64MBps")]
    public void journal命令_if_larger_than非法值_返回2(string threshold)
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "th3", "--name", "非法阈值",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = Run("journal", "--task-id", "th3", "--compact", "--if-larger-than", threshold);
        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--if-larger-than", result.Error, StringComparison.Ordinal);

        // 非法阈值绝不能静默当成「没给」：不许留下任何 journal 痕迹。
        Assert.False(File.Exists(Path.Combine(_dataRoot, "tasks", "th3", "journal", "state.log")));
    }

    [Fact]
    public void journal命令_if_larger_than接受纯字节数()
    {
        for (var i = 0; i < 50; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"b{i}.txt"), new string('q', 80));
        }

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "th4", "--name", "纯字节",
            "--root-a", _rootA, "--root-b", _rootB).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "th4", "--run").Code);

        // 不带单位 = 字节数（合法输入，不是非法值）。阈值 1 字节 → 必压。
        var compact = Run("--json", "journal", "--task-id", "th4", "--compact", "--if-larger-than", "1");
        Assert.Equal(ExitCodes.Success, compact.Code);

        var result = JsonNode.Parse(compact.Output)!["result"]!;
        Assert.Equal(1L, result["thresholdBytes"]!.GetValue<long>());
        Assert.True(result["performed"]!.GetValue<bool>());
    }

    [Fact]
    public void journal命令_side_a_压的是端点root那一份()
    {
        // A 侧单独配置端点数据目录：journal 必须落在**它**下面，而不是任务数据目录。
        var sideRootA = Path.Combine(_root, "state-a");
        Directory.CreateDirectory(sideRootA);

        for (var i = 0; i < 100; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"s{i}.txt"), new string('z', 100));
        }

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "sd1", "--name", "分端点",
            "--root-a", _rootA, "--root-b", _rootB,
            "--state-root-a", sideRootA).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "sd1", "--run").Code);

        // 默认那份也在（引擎的 journal 仍在任务数据目录）：用来证明 --side 没有压错文件。
        var defaultPath = Path.Combine(_dataRoot, "tasks", "sd1", "journal", "state.log");
        var defaultBytesBefore = new FileInfo(defaultPath).Length;

        // 按引擎的路径规则造出 A 侧端点 journal（引擎目前只在端点 root 下建回收/隔离区，
        // 不写 journal；这条用例检查的是「CLI 指向哪里」，所以在这里按同一规则放一份）。
        var sideJournalPath = Path.Combine(sideRootA, "journal", "state.log");
        Directory.CreateDirectory(Path.GetDirectoryName(sideJournalPath)!);
        File.Copy(defaultPath, sideJournalPath, overwrite: true);
        Assert.True(new FileInfo(sideJournalPath).Length > 0);

        var compact = Run("--json", "journal", "--task-id", "sd1", "--compact", "--side", "a");
        Assert.Equal(ExitCodes.Success, compact.Code);

        var result = JsonNode.Parse(compact.Output)!["result"]!;
        Assert.Equal("a", result["side"]!.GetValue<string>());
        Assert.True(
            string.Equals(
                Path.GetFullPath(sideJournalPath),
                Path.GetFullPath(result["journalPath"]!.GetValue<string>()),
                StringComparison.OrdinalIgnoreCase),
            "--side a 必须指向 <state-root-a>/journal/state.log");
        Assert.True(result["performed"]!.GetValue<bool>(), "A 侧那份有已完成操作，应当被压缩");

        // 默认那份一个字节都不许动：这正是「指定了哪一份就压哪一份」。
        Assert.Equal(defaultBytesBefore, new FileInfo(defaultPath).Length);
        Assert.True(new FileInfo(sideJournalPath).Length < defaultBytesBefore);
    }

    [Fact]
    public void journal命令_side未配置_返回3且不静默退回默认那份()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "sd2", "--name", "无端点目录",
            "--root-a", _rootA, "--root-b", _rootB).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "sd2", "--run").Code);

        var defaultPath = Path.Combine(_dataRoot, "tasks", "sd2", "journal", "state.log");
        var bytesBefore = new FileInfo(defaultPath).Length;

        var result = Run("--json", "journal", "--task-id", "sd2", "--compact", "--side", "b");
        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);

        // --json 模式下 message 在信封里（stdout），stderr 是空的。
        var message = JsonNode.Parse(result.Output)!["error"]!["message"]!.GetValue<string>();
        Assert.Contains("--state-root-b", message, StringComparison.Ordinal);
        Assert.Contains("不会退回去压默认那份", message, StringComparison.Ordinal);

        // 关键：不许顺势把默认那份压了。
        Assert.Equal(bytesBefore, new FileInfo(defaultPath).Length);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("c")]
    [InlineData("ab")]
    public void journal命令_side非法值_返回2(string side)
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "sd3", "--name", "非法侧",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = Run("journal", "--task-id", "sd3", "--compact", "--side", side);
        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--side", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void status_journals三份字节_默认那份大于0且既有journalBytes仍在()
    {
        var sideRootB = Path.Combine(_root, "state-b");
        Directory.CreateDirectory(sideRootB);

        File.WriteAllText(Path.Combine(_rootA, "n.txt"), "x");

        // 只配 B 侧数据目录（A 侧不配 → journals.a 必须是 null 而不是 0）。
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "st1", "--name", "三份字节",
            "--root-a", _rootA, "--root-b", _rootB,
            "--state-root-b", sideRootB).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "st1", "--run").Code);

        var status = Run("--json", "status", "--task-id", "st1");
        Assert.Equal(ExitCodes.Success, status.Code);

        var result = JsonNode.Parse(status.Output)!["result"]!;

        // 既有稳定字段必须还在（破坏它等于破坏契约）。
        var legacy = result["journalBytes"]!.GetValue<long>();
        Assert.True(legacy > 0, "跑过一轮之后默认那份 journal 必须大于 0");

        var journals = result["journals"]!.AsObject();
        Assert.True(journals.ContainsKey("default"), "journals 必须有三份：default / a / b");
        Assert.True(journals.ContainsKey("a"));
        Assert.True(journals.ContainsKey("b"));

        Assert.Equal(legacy, journals["default"]!.GetValue<long>());
        Assert.True(journals["a"] is null, "A 侧没配数据目录 → null（不是 0）");
        Assert.True(journals["b"] is null, "B 侧配了但引擎尚未写过该侧 journal → null（不是 0）");

        // 文本必须把两种 null 分开说：「未配置」与「尚无」处置完全不同。
        var text = Run("status", "--task-id", "st1");
        Assert.Equal(ExitCodes.Success, text.Code);
        Assert.Contains("journal(A)：未配置该侧数据目录（--state-root-a）", text.Output, StringComparison.Ordinal);
        Assert.Contains("journal(B)：该侧尚无 journal", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status_journals_端点侧压缩后能看到该侧字节()
    {
        var sideRootA = Path.Combine(_root, "state-a2");
        Directory.CreateDirectory(sideRootA);

        for (var i = 0; i < 50; i++)
        {
            File.WriteAllText(Path.Combine(_rootA, $"j{i}.txt"), new string('k', 80));
        }

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "st2", "--name", "分端点字节",
            "--root-a", _rootA, "--root-b", _rootB,
            "--state-root-a", sideRootA).Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "st2", "--run").Code);

        // 把默认那份复制成 A 侧 journal（引擎目前只在端点 root 下建回收/隔离区）。
        var defaultPath = Path.Combine(_dataRoot, "tasks", "st2", "journal", "state.log");
        var sideJournalPath = Path.Combine(sideRootA, "journal", "state.log");
        Directory.CreateDirectory(Path.GetDirectoryName(sideJournalPath)!);
        File.Copy(defaultPath, sideJournalPath, overwrite: true);

        var beforeBytes = new FileInfo(sideJournalPath).Length;
        Assert.True(beforeBytes > 0);

        var before = JsonNode.Parse(Run("--json", "status", "--task-id", "st2").Output)!["result"]!;
        Assert.Equal(beforeBytes, before["journals"]!["a"]!.GetValue<long>());

        // 压 A 侧那一份 → status 的 journals.a 必须跟着变小，default 不动。
        var defaultBefore = before["journals"]!["default"]!.GetValue<long>();
        Assert.Equal(ExitCodes.Success, Run(
            "journal", "--task-id", "st2", "--compact", "--side", "a").Code);

        var after = JsonNode.Parse(Run("--json", "status", "--task-id", "st2").Output)!["result"]!;
        Assert.True(after["journals"]!["a"]!.GetValue<long>() < beforeBytes, "A 侧那份必须变小");
        Assert.Equal(defaultBefore, after["journals"]!["default"]!.GetValue<long>());
        Assert.True(after["journals"]!["b"] is null, "B 侧没配数据目录 → null");
    }

    [Fact]
    public void 周期对账到期_sync输出里必须说明为什么这轮是全量()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "audit-cli", "--name", "审计",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        // 首轮 = 从未审计过 → 到期 → 强制全量。
        var run = Run("--json", "sync", "--task-id", "audit-cli", "--run", "--audit-interval", "24h");
        Assert.Equal(ExitCodes.Success, run.Code);
        Assert.Contains("\"audit\"", run.Output, StringComparison.Ordinal);
        Assert.Contains("\"due\": true", run.Output, StringComparison.Ordinal);
        Assert.Contains("\"forced\": true", run.Output, StringComparison.Ordinal);

        // 文本输出必须点名，否则用户只看到「这轮慢」。
        var text = Run("sync", "--task-id", "audit-cli", "--run", "--audit-interval", "24h");
        Assert.Equal(ExitCodes.Success, text.Code);
        Assert.DoesNotContain("周期对账强制全量", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 未启用周期对账_audit字段全为false()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "no-audit", "--name", "不审计",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var run = Run("--json", "sync", "--task-id", "no-audit", "--run");
        Assert.Equal(ExitCodes.Success, run.Code);
        Assert.Contains("\"due\": false", run.Output, StringComparison.Ordinal);
        Assert.Contains("\"forced\": false", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status能看到上次审计时间与已跑轮数()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "audit-status", "--name", "审计状态",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", "24h").Code);
        Assert.Equal(ExitCodes.Success, Run(
            "sync", "--task-id", "audit-status", "--run", "--audit-interval", "24h").Code);

        var status = Run("--json", "status", "--task-id", "audit-status");
        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("\"lastAuditUtc\"", status.Output, StringComparison.Ordinal);
        Assert.Contains("\"runsSinceLastAudit\": 0", status.Output, StringComparison.Ordinal);

        var text = Run("status", "--task-id", "audit-status");
        Assert.Contains("上次审计", text.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--audit-interval", "garbage")]
    [InlineData("--audit-interval", "0h")]
    [InlineData("--audit-interval", "24x")]
    public void 周期对账参数非法_返回2(string option, string value)
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "bad-audit", "--name", "坏参数",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = Run("sync", "--task-id", "bad-audit", "--run", option, value);
        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--audit-interval", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 只给轮数不给间隔_返回2_不许静默忽略()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "half-audit", "--name", "半个参数",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = Run("sync", "--task-id", "half-audit", "--run", "--audit-max-runs", "5");
        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--audit-interval", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务不存在_返回3()
    {
        var result = Run("status", "--task-id", "根本没有这个任务");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Equal(3, result.Code);
    }

    [Fact]
    public void 同步root不存在_返回3()
    {
        var result = Run(
            "task", "add",
            "--name", "缺目录",
            "--root-a", Path.Combine(_root, "不存在"),
            "--root-b", _rootB);

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
    }

    [Fact]
    public void 两侧root重叠_返回3()
    {
        var result = Run(
            "task", "add",
            "--name", "自己同步自己",
            "--root-a", _rootA,
            "--root-b", Path.Combine(_rootA, "子目录"));

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
    }

    [Fact]
    public void 数据目录落在同步root内_返回3_拒绝运行()
    {
        // F15：数据目录在同步 root 内 → 扫描器会把自己的状态当用户文件同步出去，必须拒绝。
        var nestedData = Path.Combine(_rootA, "数据目录");

        var result = Run(
            "--data-root", nestedData,
            "task", "add",
            "--name", "危险配置",
            "--root-a", _rootA,
            "--root-b", _rootB);

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("F15", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务id重复_返回3()
    {
        var add = Run(
            "task", "add",
            "--task-id", "dup",
            "--name", "第一个",
            "--root-a", _rootA,
            "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        var again = Run(
            "task", "add",
            "--task-id", "dup",
            "--name", "第二个",
            "--root-a", _rootA,
            "--root-b", _rootB);

        Assert.Equal(ExitCodes.ConfigurationInvalid, again.Code);
    }

    [Fact]
    public void 删除不存在的任务_返回3()
    {
        var result = Run("task", "remove", "--task-id", "查无此任务");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
    }

    [Fact]
    public void 端点不可用_返回6()
    {
        // 数据目录指向一个普通文件 → 数据目录不可用（环境问题，退出码 6）。
        var blocked = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(blocked, "我是文件，不是目录");

        var result = RunWithDataRoot(blocked, "task", "add", "--name", "x", "--root-a", _rootA, "--root-b", _rootB);

        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);
        Assert.Equal(6, result.Code);
    }

    [Fact]
    public async Task 退出码映射_每个结果组合都有断言()
    {
        // 这一层是纯函数：退出码判定是对外契约，必须逐个组合钉死。
        // （真实跑出「扫描不完整」需要造出现场，代价大且脆弱；策略层断言更稳。）
        Assert.Equal(ExitCodes.Success, SyncExitPolicy.Decide(true, false, 0));
        Assert.Equal(ExitCodes.SyncFailed, SyncExitPolicy.Decide(true, false, 1));
        Assert.Equal(ExitCodes.ManualInterventionRequired, SyncExitPolicy.Decide(true, true, 0));
        Assert.Equal(ExitCodes.ManualInterventionRequired, SyncExitPolicy.Decide(true, true, 3));
        Assert.Equal(ExitCodes.SyncFailed, SyncExitPolicy.Decide(false, false, 0));
        Assert.Equal(ExitCodes.ManualInterventionRequired, SyncExitPolicy.Decide(false, true, 0));
    }

    [Fact]
    public async Task 恢复未收敛_返回5()
    {
        await File.WriteAllTextAsync(Path.Combine(_rootA, "hello.txt"), "你好");

        var add = Run(
            "task", "add",
            "--task-id", "broken",
            "--name", "损坏的 journal",
            "--root-a", _rootA,
            "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "broken", "--run").Code);

        // 把 journal 中间的一段字节改坏 → 判定为「中间损坏」（不是尾部半写）→ 必须停机。
        var journalPath = Path.Combine(_dataRoot, "tasks", "broken", "journal", "state.log");
        Assert.True(File.Exists(journalPath), "journal 应当存在");

        var bytes = File.ReadAllBytes(journalPath);
        Assert.True(bytes.Length > 64, $"journal 太小，无法构造中间损坏（{bytes.Length} 字节）");

        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(journalPath, bytes);

        var result = Run("--json", "recover", "--task-id", "broken");

        Assert.Equal(ExitCodes.ManualInterventionRequired, result.Code);
        Assert.Equal(5, result.Code);
    }

    [Fact]
    public void help_列出全部退出码()
    {
        var result = Run("help");

        Assert.Equal(ExitCodes.Success, result.Code);

        foreach (var code in new[]
                 {
                     ExitCodes.Success,
                     ExitCodes.UsageError,
                     ExitCodes.ConfigurationInvalid,
                     ExitCodes.SyncFailed,
                     ExitCodes.ManualInterventionRequired,
                     ExitCodes.EndpointUnavailable,
                 })
        {
            Assert.Contains($"  {code}  ", result.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void doctor_显示当前目标框架_不是net8()
    {
        var result = Run("doctor");

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("net11.0", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("net8.0", result.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 任务往返

    [Fact]
    public void 任务增删查_往返()
    {
        var add = Run(
            "task", "add",
            "--task-id", "t1",
            "--name", "我的任务",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--direction", "one-way-to-b",
            "--conflict", "keep-both");

        Assert.Equal(ExitCodes.Success, add.Code);

        var list = Run("--json", "task", "list");
        Assert.Equal(ExitCodes.Success, list.Code);
        Assert.Contains("\"taskId\": \"t1\"", list.Output, StringComparison.Ordinal);
        Assert.Contains("OneWayToB", list.Output, StringComparison.Ordinal);

        var remove = Run("task", "remove", "--task-id", "t1");
        Assert.Equal(ExitCodes.Success, remove.Code);

        var after = Run("--json", "task", "list");
        Assert.DoesNotContain("\"taskId\": \"t1\"", after.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- JSON 契约

    [Fact]
    public void json_稳定字段两次输出逐字节一致()
    {
        Run(
            "task", "add",
            "--task-id", "stable",
            "--name", "稳定任务",
            "--root-a", _rootA,
            "--root-b", _rootB);

        var first = Run("--json", "task", "list");
        var second = Run("--json", "task", "list");

        Assert.Equal(ExitCodes.Success, first.Code);
        Assert.Equal(ExitCodes.Success, second.Code);

        // 整个输出本来就该一致（list 没有易变内容）。
        Assert.Equal(first.Output, second.Output);

        // 去掉 diagnostics 后仍然一致（为将来往 diagnostics 里塞易变字段留余地）。
        Assert.Equal(StableJson(first.Output), StableJson(second.Output));

        // status 同理：它的易变内容（检查时刻、数据目录路径）都在 diagnostics 里。
        var statusFirst = Run("--json", "status", "--task-id", "stable");
        var statusSecond = Run("--json", "status", "--task-id", "stable");
        Assert.Equal(ExitCodes.Success, statusFirst.Code);
        Assert.Equal(StableJson(statusFirst.Output), StableJson(statusSecond.Output));
    }

    [Fact]
    public void json_含schemaVersion与稳定字段分层()
    {
        var result = Run("--json", "task", "list");

        var root = JsonNode.Parse(result.Output)!.AsObject();

        Assert.Equal(JsonEnvelope.SchemaVersion, root["schemaVersion"]!.GetValue<int>());
        Assert.Equal("task.list", root["command"]!.GetValue<string>());
        Assert.Equal("ok", root["outcome"]!.GetValue<string>());
        Assert.Equal(0, root["exitCode"]!.GetValue<int>());
        Assert.NotNull(root["result"]);
        Assert.NotNull(root["diagnostics"]);
    }

    [Fact]
    public void json_错误信封带退出码与错误码()
    {
        var result = Run("--json", "status", "--task-id", "查无此任务");

        var root = JsonNode.Parse(result.Output)!.AsObject();

        Assert.Equal("error", root["outcome"]!.GetValue<string>());
        Assert.Equal(ExitCodes.ConfigurationInvalid, root["exitCode"]!.GetValue<int>());
        Assert.Equal("configuration_invalid", root["error"]!["code"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- 端到端

    [Fact]
    public async Task 端到端_预览_执行_再执行零差异()
    {
        await File.WriteAllTextAsync(Path.Combine(_rootA, "hello.txt"), "你好，FileSync");

        var add = Run(
            "task", "add",
            "--task-id", "e2e",
            "--name", "端到端",
            "--root-a", _rootA,
            "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        // 1. 预览：看到要复制 1 个文件，但不写任何东西。
        var preview = Run("--json", "sync", "--task-id", "e2e", "--preview");
        Assert.Equal(ExitCodes.Success, preview.Code);
        Assert.Contains("\"copyCount\": 1", preview.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_rootB, "hello.txt")), "预览不得写任何文件");

        // 2. 执行：文件被复制过去。
        var run = Run("--json", "sync", "--task-id", "e2e", "--run");
        Assert.Equal(ExitCodes.Success, run.Code);
        Assert.True(File.Exists(Path.Combine(_rootB, "hello.txt")));

        // 3. 再执行一次：零差异（幂等）。
        var again = Run("--json", "sync", "--task-id", "e2e", "--run");
        Assert.Equal(ExitCodes.Success, again.Code);
        Assert.Contains("\"copyCount\": 0", again.Output, StringComparison.Ordinal);

        // 4. status：基线已建立。
        var status = Run("--json", "status", "--task-id", "e2e");
        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("\"baseExists\": true", status.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 扫描不完整_返回4_且零破坏性动作_基线未推进()
    {
        // 这是「真实跑出退出码 4」的现场：A 侧一个子目录被 ACL 拒绝读 →
        // 扫描器按契约降级为 IsComplete = false → 本轮不允许任何破坏性动作。
        await File.WriteAllTextAsync(Path.Combine(_rootA, "top.txt"), "正常文件");

        var blocked = Path.Combine(_rootA, "blocked");
        Directory.CreateDirectory(blocked);
        await File.WriteAllTextAsync(Path.Combine(blocked, "inner.txt"), "看不见的文件");

        var add = Run(
            "task", "add",
            "--task-id", "partial",
            "--name", "部分可读",
            "--root-a", _rootA,
            "--root-b", _rootB);
        Assert.Equal(ExitCodes.Success, add.Code);

        // 第一轮全可读：先把基线建立起来（基线在，后续任何推进都是可断言的事实）。
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "partial", "--run").Code);

        DenyRead(blocked);

        try
        {
            var run = Run("--json", "sync", "--task-id", "partial", "--run");

            // 4 而不是 6：这不是端点挂了，而是「扫描不完整，本轮不算收敛」。
            Assert.Equal(ExitCodes.SyncFailed, run.Code);
            Assert.Equal(4, run.Code);

            var root = JsonNode.Parse(run.Output)!.AsObject();
            Assert.False(root["result"]!["destructiveAllowed"]!.GetValue<bool>(), "扫描不完整不得允许破坏性动作");
            Assert.False(root["result"]!["baseAdvanced"]!.GetValue<bool>(), "扫描不完整不得推进基线");
            Assert.Equal(0, root["result"]!["plan"]!["deleteCount"]!.GetValue<int>());

            // B 侧文件一个都没被删（不完整扫描绝不产生删除结论）。
            Assert.True(File.Exists(Path.Combine(_rootB, "top.txt")));
        }
        finally
        {
            AllowRead(blocked);
        }
    }

    [Fact]
    public void doctor_带probe输出能力表_结论是允许降级拒绝三档()
    {
        var result = Run("doctor", "--probe", _rootA);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("能力 → 行为表", result.Output, StringComparison.Ordinal);
        Assert.Contains("RecycleEmptyDirectory", result.Output, StringComparison.Ordinal);
        Assert.Contains("Allowed", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void doctor_probe的json输出每种行为一行()
    {
        var result = Run("--json", "doctor", "--probe", _rootA);

        Assert.Equal(ExitCodes.Success, result.Code);

        var rows = JsonNode.Parse(result.Output)!["result"]!["capabilities"]!.AsArray();
        Assert.True(rows.Count >= 11, $"能力表行数过少：{rows.Count}");

        foreach (var row in rows)
        {
            Assert.False(string.IsNullOrEmpty(row!["behavior"]!.GetValue<string>()));
            Assert.Contains(
                row["verdict"]!.GetValue<string>(),
                new[] { "Allowed", "Degraded", "Refused" },
                StringComparer.Ordinal);
        }
    }

    [Fact]
    public void doctor_未知选项_返回2()
    {
        Assert.Equal(ExitCodes.UsageError, Run("doctor", "--wat").Code);
    }

    [Fact]
    public async Task sync的json带可用性快照与重试次数()
    {
        // T2.3：断线重试是否发生、端点是否健康，属于**判定依据**（决定这一轮能不能删），
        // 所以放在 result 而不是 diagnostics。
        await File.WriteAllTextAsync(Path.Combine(_rootA, "x.txt"), "x");

        Run("task", "add", "--task-id", "avail", "--name", "可用性", "--root-a", _rootA, "--root-b", _rootB);

        var run = Run("--json", "sync", "--task-id", "avail", "--run");

        Assert.Equal(ExitCodes.Success, run.Code);

        var result = JsonNode.Parse(run.Output)!["result"]!;

        Assert.Equal("Healthy", result["availability"]!["a"]!["state"]!.GetValue<string>());
        Assert.True(result["availability"]!["a"]!["destructiveAllowed"]!.GetValue<bool>());
        Assert.Equal(0, result["retryAttempts"]!.GetValue<int>());
    }

    [Fact]
    public void 预览与执行必须二选一()
    {
        Run(
            "task", "add",
            "--task-id", "mode",
            "--name", "模式",
            "--root-a", _rootA,
            "--root-b", _rootB);

        Assert.Equal(ExitCodes.UsageError, Run("sync", "--task-id", "mode").Code);
        Assert.Equal(ExitCodes.UsageError, Run("sync", "--task-id", "mode", "--preview", "--run").Code);
    }

    // ---------------------------------------------------------------- 周期对账配置持久化（Card H）

    [Fact]
    public void 审计配置能写进任务定义并回显()
    {
        var add = Run(
            "--json", "task", "add", "--task-id", "cfg", "--name", "配审计",
            "--root-a", _rootA, "--root-b", _rootB,
            "--audit-interval", "90m", "--audit-max-runs", "7");

        Assert.Equal(ExitCodes.Success, add.Code);

        var result = JsonNode.Parse(add.Output)!["result"]!;
        Assert.Equal("90m", result["auditInterval"]!.GetValue<string>());
        Assert.Equal(7, result["auditMaxRuns"]!.GetValue<int>());

        // 落到了任务清单里（不是只写在内存里）。
        var tasksJson = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("\"auditIntervalText\": \"90m\"", tasksJson, StringComparison.Ordinal);
        Assert.Contains("\"auditMaxRuns\": 7", tasksJson, StringComparison.Ordinal);

        // list / status 也回显。
        var list = JsonNode.Parse(Run("--json", "task", "list").Output)!["result"]!["tasks"]!.AsArray();
        Assert.Equal("90m", list[0]!["auditInterval"]!.GetValue<string>());

        var status = JsonNode.Parse(Run("--json", "status", "--task-id", "cfg").Output)!["result"]!;
        Assert.Equal("90m", status["auditInterval"]!.GetValue<string>());
        Assert.Equal(7, status["auditMaxRuns"]!.GetValue<int>());
    }

    [Fact]
    public void 未给审计选项时任务定义里不启用_字段为null()
    {
        var add = Run(
            "--json", "task", "add", "--task-id", "no-audit-cfg", "--name", "不开审计",
            "--root-a", _rootA, "--root-b", _rootB);

        Assert.Equal(ExitCodes.Success, add.Code);

        var result = JsonNode.Parse(add.Output)!["result"]!;
        Assert.Null(result["auditInterval"]);
        Assert.Null(result["auditMaxRuns"]);

        // 文本也要明说「未启用」：用户得知道审计现在没在跑。
        var text = Run("task", "add", "--task-id", "no-audit-cfg-2", "--name", "不开审计",
            "--root-a", _rootA, "--root-b", _rootB);
        Assert.Contains("周期对账：未启用", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status回显自动同步的生效值_老任务算开()
    {
        var add = Run(
            "--json", "task", "add", "--task-id", "as-status", "--name", "自动同步",
            "--root-a", _rootA, "--root-b", _rootB);

        Assert.Equal(ExitCodes.Success, add.Code);

        var status = Run("status", "--task-id", "as-status");

        Assert.Equal(ExitCodes.Success, status.Code);

        // 默认开：文本必须说清楚，否则用户以为「升级后不会自动同步」。
        Assert.Contains("自动同步：开", status.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status回显自动同步关闭_并给出开启方法()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "as-off", "--name", "关掉",
            "--root-a", _rootA, "--root-b", _rootB, "--no-auto-sync").Code);

        var status = Run("status", "--task-id", "as-off");

        Assert.Equal(ExitCodes.Success, status.Code);
        Assert.Contains("自动同步：关", status.Output, StringComparison.Ordinal);
        Assert.Contains("--auto-sync", status.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务定义里的审计配置在sync时生效_不需要命令行再给()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "task-audit", "--name", "定义里配",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", "24h").Code);

        // 命令行一个审计选项都没给，依然因为任务定义而启用 → 首轮 = 从未审计 → 强制全量。
        var run = Run("--json", "sync", "--task-id", "task-audit", "--run");
        Assert.Equal(ExitCodes.Success, run.Code);

        var audit = JsonNode.Parse(run.Output)!["result"]!["audit"]!;
        Assert.True(audit["due"]!.GetValue<bool>());
        Assert.True(audit["forced"]!.GetValue<bool>());
        Assert.Equal("task", audit["source"]!.GetValue<string>());
        Assert.False(audit["overridden"]!.GetValue<bool>());

        // JSON 里能看出默认轮数被补上（24），而任务定义本身没写死 24。
        var status = JsonNode.Parse(Run("--json", "status", "--task-id", "task-audit").Output)!["result"]!;
        Assert.Equal(24, status["auditMaxRuns"]!.GetValue<int>());
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(_dataRoot, "tasks.json")))
            !["tasks"]![0]!["auditMaxRuns"]);
    }

    [Fact]
    public void 命令行覆盖任务定义_不报错但文本要说明()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "override", "--name", "覆盖",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", "24h").Code);

        // 命令行给不同的间隔：不报错，但 source=cli、overridden=true。
        var run = Run("--json", "sync", "--task-id", "override", "--run", "--audit-interval", "1h");
        Assert.Equal(ExitCodes.Success, run.Code);

        var audit = JsonNode.Parse(run.Output)!["result"]!["audit"]!;
        Assert.Equal("cli", audit["source"]!.GetValue<string>());
        Assert.True(audit["overridden"]!.GetValue<bool>());

        // 任务定义**不能被命令行改掉**：改了就变成「跑一次命令改了配置」。
        var status = JsonNode.Parse(Run("--json", "status", "--task-id", "override").Output)!["result"]!;
        Assert.Equal("24h", status["auditInterval"]!.GetValue<string>());

        var text = Run("sync", "--task-id", "override", "--run", "--audit-interval", "1h");
        Assert.Equal(ExitCodes.Success, text.Code);
        Assert.Contains("命令行参数覆盖任务定义", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 只给轮数不给间隔_在task_add阶段就拒绝()
    {
        var result = Run(
            "task", "add", "--task-id", "half-cfg", "--name", "半个配置",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-max-runs", "5");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--audit-interval", result.Error, StringComparison.Ordinal);

        // 无论如何不能把它存下来（存了不生效 = 骗人）。
        Assert.DoesNotContain("half-cfg", Run("--json", "task", "list").Output);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("0h")]
    [InlineData("24x")]
    public void 任务定义里的审计间隔非法_返回2(string value)
    {
        var result = Run(
            "task", "add", "--task-id", "bad-cfg", "--name", "坏配置",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", value);

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--audit-interval", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 任务定义里轮数小于1_返回2()
    {
        var result = Run(
            "task", "add", "--task-id", "bad-runs", "--name", "坏轮数",
            "--root-a", _rootA, "--root-b", _rootB,
            "--audit-interval", "24h", "--audit-max-runs", "0");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--audit-max-runs", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 手改的残缺审计配置被配置校验挡住_返回3()
    {
        // CLI 不会写出这种形状，但 tasks.json 是人能改的 —— 「配了轮数没有间隔」
        // 等于宣告一个永远不触发的审计，必须拒绝运行而不是静默忽略。
        Assert.Equal(ExitCodes.Success, Run(
            "--json", "task", "add", "--task-id", "hand-edited", "--name", "手改",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var storePath = Path.Combine(_dataRoot, "tasks.json");
        var document = JsonNode.Parse(File.ReadAllText(storePath))!;
        document["tasks"]![0]!["auditMaxRuns"] = 5;
        File.WriteAllText(storePath, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var status = Run("status", "--task-id", "hand-edited");
        Assert.Equal(ExitCodes.ConfigurationInvalid, status.Code);
        Assert.Contains("audit-interval", status.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- status 的「下次审计」（Card H）

    [Fact]
    public void status给出预计下次审计时间_不是到期时()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "next-due", "--name", "下次到期",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", "24h").Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "next-due", "--run").Code);

        var audit = JsonNode.Parse(Run("--json", "status", "--task-id", "next-due").Output)!
            ["result"]!["audit"]!;

        Assert.False(audit["due"]!.GetValue<bool>());
        Assert.Equal("NotYetDue", audit["reason"]!.GetValue<string>());

        // 下次到期 = 上次审计 + 24h（向至少 23.9 小时之后，容得下一次执行耗时）。
        var nextDue = DateTimeOffset.Parse(
            audit["nextDueUtc"]!.GetValue<string>(),
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(
            nextDue - DateTimeOffset.UtcNow > TimeSpan.FromHours(23.9),
            $"下次到期应该是约 24 小时后，实际 {(nextDue - DateTimeOffset.UtcNow)}");

        var text = Run("status", "--task-id", "next-due");
        Assert.Contains("周期对账：每 24h 一次 / 最多 24 轮一次", text.Output, StringComparison.Ordinal);
        Assert.Contains("预计下次", text.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("已到期", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status在轮数超限时显示已到期()
    {
        // 用轮数上限造出真实到期（不需要注入时钟）：--audit-max-runs 1 时，
        // 首轮审计后跑满 1 轮，第三轮的判定就是「已跑满轮数上限」→ 到期。
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "due-now", "--name", "已到期",
            "--root-a", _rootA, "--root-b", _rootB,
            "--audit-interval", "24h", "--audit-max-runs", "1").Code);

        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "due-now", "--run").Code);
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "due-now", "--run").Code);

        var audit = JsonNode.Parse(Run("--json", "status", "--task-id", "due-now").Output)!
            ["result"]!["audit"]!;

        Assert.True(audit["due"]!.GetValue<bool>());
        Assert.Equal("MaxRunsExceeded", audit["reason"]!.GetValue<string>());

        // 到期时 nextDueUtc 不是 null 而是「立即」（引擎在三种硬触发下都给 now）——
        // Host 不另外定一套语义，直接跟引擎走。
        Assert.NotNull(audit["nextDueUtc"]);
        var nextDue = DateTimeOffset.Parse(
            audit["nextDueUtc"]!.GetValue<string>(),
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(DateTimeOffset.UtcNow - nextDue < TimeSpan.FromMinutes(1), "到期时 nextDueUtc 应该是「现在」");

        var text = Run("status", "--task-id", "due-now");
        Assert.Contains("已到期", text.Output, StringComparison.Ordinal);
        Assert.Contains("已跑满轮数上限", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status未启用周期对账时_audit对象为null()
    {
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "audit-off", "--name", "不开",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var result = JsonNode.Parse(Run("--json", "status", "--task-id", "audit-off").Output)!["result"]!;

        Assert.Null(result["audit"]);
        Assert.Null(result["auditInterval"]);

        var text = Run("status", "--task-id", "audit-off");
        Assert.Contains("周期对账：未启用", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void status配置了周期但从未跑过_status要给出due_true与原因()
    {
        // 没 journal 不等于「没启用」：用户配了 24h，第一次运行一定会全量，
        // status 必须现在就说出来（否则下一次同步突然变慢又没有解释）。
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "never-run", "--name", "没跑过",
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", "24h").Code);

        var audit = JsonNode.Parse(Run("--json", "status", "--task-id", "never-run").Output)!
            ["result"]!["audit"]!;

        Assert.True(audit["due"]!.GetValue<bool>());
        Assert.Equal("NeverAudited", audit["reason"]!.GetValue<string>());
        Assert.Null(audit["lastAuditUtc"]);
        Assert.Equal(0, audit["runsSinceLastAudit"]!.GetValue<int>());

        var text = Run("status", "--task-id", "never-run");
        Assert.Contains("尚未审计过", text.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>
    /// 用 <c>icacls</c> 拒绝当前用户枚举这个目录（真实 ACL，不提权、不需要管理员）。
    ///
    /// 拒绝后**立即验证前条件**：如果仍然能枚举，说明这个环境下造不出「读不到」的现场
    /// （比如带备份语义的特权账户），用例必须直接红 —— 不允许在造不出场景时静默通过。
    /// </summary>
    private void DenyRead(string path)
    {
        var result = RunIcacls(path, "/deny", $"{Environment.UserName}:(RD)");
        Assert.True(result == 0, $"icacls /deny 失败（退出码 {result}），无法造出 ACL 拒绝场景。");

        _denied.Add(path);

        Assert.ThrowsAny<UnauthorizedAccessException>(() => Directory.EnumerateFileSystemEntries(path).ToList());
    }

    private void AllowRead(string path)
    {
        if (RunIcacls(path, "/remove:d", Environment.UserName) != 0)
        {
            return;
        }

        _denied.Remove(path);
    }

    private static int RunIcacls(string path, params string[] arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("icacls")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add(path);

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode;
    }

    private (int Code, string Output, string Error) Run(params string[] args) =>
        RunWithDataRoot(_dataRoot, args);

    private (int Code, string Output, string Error) RunWithDataRoot(string dataRoot, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }

    /// <summary>去掉 diagnostics（易变内容）后的 JSON，用于稳定字段的逐字节比较。</summary>
    private static string StableJson(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        root.Remove("diagnostics");

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
