using System.Text.Json.Nodes;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 真实 NAS 验收矩阵（阶段 2 T2.7）。
///
/// 四类验收，每类都跑在**真实 NAS** 上（飞牛 fnOS，SMB 3.0.2）：
/// <list type="number">
/// <item><b>NAS → 本地</b>：在 NAS 上直接建文件 → 同步落到本地，内容逐字节一致；</item>
/// <item><b>本地 → NAS</b>：在本地建文件 → 同步落到 NAS，内容逐字节一致；</item>
/// <item><b>断线恢复</b>：远端目录消失（共享路径被移走）→ **本地文件一个不许少** → 恢复后收敛；</item>
/// <item><b>端点不可达</b>：远端共享不存在 → 明确诊断 + 退出码 6 + 零删除。</item>
/// </list>
///
/// 另有一条**需要 NAS 管理员配合**的「权限撤销」验收
/// （环境变量 <c>FILESYNC_PROBE_SMB_DENIED_ROOT</c> 指向已被撤销写权限的远端目录；
/// 未设置时跳过，理由写在属性里）。这台 NAS 上客户端改 ACL 不生效、
/// 撤销凭据又不可逆，所以默认跑不了 —— 详见
/// <c>docs/experiments/15-nas-field-真实NAS验收矩阵.md</c>。
///
/// 需要真实 SMB 端点：环境变量 <c>FILESYNC_PROBE_SMB_ROOT</c>。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class NasAcceptanceMatrixTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _localRoot;

    private readonly string _nasRoot;

    private readonly string _nasStateRoot;

    private readonly List<string> _createdOnNas = [];

    public NasAcceptanceMatrixTests()
    {
        var shareRoot = SmbTestEndpoint.Root
            ?? throw new InvalidOperationException("SMB 端点未配置。");

        _root = Path.Combine(Path.GetTempPath(), $"filesync-acc-{Guid.NewGuid():N}"[..28]);
        _dataRoot = Path.Combine(_root, "data");
        _localRoot = Path.Combine(_root, "local");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_localRoot);

        _nasRoot = Path.Combine(shareRoot, $"filesync-acc-{Guid.NewGuid():N}"[..36]);
        Directory.CreateDirectory(_nasRoot);
        _createdOnNas.Add(_nasRoot);

        // NAS 侧状态目录必须落在同一个共享里（回收区不得跨卷复制 + 删除）。
        _nasStateRoot = Path.Combine(shareRoot, $"filesync-acc-state-{Guid.NewGuid():N}"[..40]);
        Directory.CreateDirectory(_nasStateRoot);
        _createdOnNas.Add(_nasStateRoot);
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

    // ---------------------------------------------------------------- ① NAS → 本地

    [SmbFact]
    public void NAS_到本地_远端新建的文件落到本地_内容逐字节一致()
    {
        // 远端文件**绕过本工具**直接写在 NAS 上（模拟「用户在 NAS 界面上改了文件」）。
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);

        File.WriteAllBytes(Path.Combine(_nasRoot, "from-nas.bin"), payload);
        Directory.CreateDirectory(Path.Combine(_nasRoot, "sub"));
        File.WriteAllText(Path.Combine(_nasRoot, "sub", "nested.txt"), "嵌套内容", new System.Text.UTF8Encoding(false));

        var result = Run("--json", "sync", "--task-id", AddTask("nas2local"), "--run");

        Assert.Equal(ExitCodes.Success, result.Code);

        // 内容逐字节一致（不是「文件存在」就算过）。
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(_localRoot, "from-nas.bin")));
        Assert.Equal("嵌套内容", File.ReadAllText(Path.Combine(_localRoot, "sub", "nested.txt")));

        // 计划里确实有复制项，且没有删除项。
        var plan = JsonNode.Parse(result.Output)!["result"]!["plan"]!;
        Assert.True(plan["copyCount"]!.GetValue<int>() >= 2, "远端文件应当被复制到本地。");
        Assert.Equal(0, plan["deleteCount"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- ② 本地 → NAS

    [SmbFact]
    public void 本地到NAS_本地新建的文件落到远端_内容逐字节一致()
    {
        var payload = new byte[32 * 1024];
        Random.Shared.NextBytes(payload);

        File.WriteAllBytes(Path.Combine(_localRoot, "to-nas.bin"), payload);
        Directory.CreateDirectory(Path.Combine(_localRoot, "sub"));
        File.WriteAllText(Path.Combine(_localRoot, "sub", "nested.txt"), "本地内容", new System.Text.UTF8Encoding(false));

        var result = Run("--json", "sync", "--task-id", AddTask("local2nas"), "--run");

        Assert.Equal(ExitCodes.Success, result.Code);

        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(_nasRoot, "to-nas.bin")));
        Assert.Equal("本地内容", File.ReadAllText(Path.Combine(_nasRoot, "sub", "nested.txt")));

        var plan = JsonNode.Parse(result.Output)!["result"]!["plan"]!;
        Assert.True(plan["copyCount"]!.GetValue<int>() >= 2, "本地文件应当被复制到远端。");
        Assert.Equal(0, plan["deleteCount"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- ③ 断线恢复

    [SmbFact]
    public void 远端目录消失_本地文件一个不许少_恢复后收敛()
    {
        var taskId = AddTask("outage");

        // 先建立基线：本地与远端各有一份。
        File.WriteAllText(Path.Combine(_localRoot, "keep.txt"), "基线内容");
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", taskId, "--run").Code);
        Assert.True(File.Exists(Path.Combine(_nasRoot, "keep.txt")));

        // **断线**：把远端同步目录改名（共享路径被移走）。
        // 这是不动 NAS 全局配置、也不需要管理员就能制造的「远端不可用」。
        var hidden = _nasRoot + "-hidden";
        Directory.Move(_nasRoot, hidden);
        _createdOnNas.Remove(_nasRoot);
        _createdOnNas.Add(hidden);

        var during = Run("sync", "--task-id", taskId, "--run");

        // 关键不变量：**远端看不见东西，不许变成「用户删了所有文件」**。
        Assert.NotEqual(ExitCodes.Success, during.Code);
        Assert.True(
            File.Exists(Path.Combine(_localRoot, "keep.txt")),
            "远端不可用期间本地文件被删了 —— 数据破坏。");

        // 恢复：把目录改回来。
        Directory.Move(hidden, _nasRoot);
        _createdOnNas.Remove(hidden);
        _createdOnNas.Add(_nasRoot);

        var after = Run("sync", "--task-id", taskId, "--run");

        Assert.Equal(ExitCodes.Success, after.Code);
        Assert.True(File.Exists(Path.Combine(_localRoot, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(_nasRoot, "keep.txt")));
    }

    // ---------------------------------------------------------------- ④ 端点不可达

    [SmbFact]
    public void 远端共享不存在_端点不可达_退出码6_零删除()
    {
        var taskId = AddTask("nosuch", rootB: $@"\\192.168.1.101\filesync-no-such-share-{Guid.NewGuid():N}"[..60], permanentRecycle: true);

        File.WriteAllText(Path.Combine(_localRoot, "keep.txt"), "基线内容");

        var result = Run("sync", "--task-id", taskId, "--run");

        // 远端不可达 = 环境问题（退出码 6），不是配置问题（3）。
        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);

        // 零删除：本地文件必须还在。
        Assert.True(File.Exists(Path.Combine(_localRoot, "keep.txt")), "端点不可达期间本地文件被删了 —— 数据破坏。");
    }

    // ---------------------------------------------------------------- ⑤ 权限撤销

    /// <summary>
    /// 「权限撤销」验收：远端目录被改成**只读**后，同步必须
    /// **报明确诊断**（端点不可用退出码 6）、**零删除（两端文件都保住）**，
    /// 且不得把「写不进去」当成「远端是空的」。
    ///
    /// 前置（由操作者先做好）：<c>DENIED_ROOT</c> 指向的目录里先放好基线文件
    /// <c>keep.txt</c>，然后在 fnOS 上把该目录改成只读（撤销写权限）。
    /// </summary>
    [DeniedRootFact]
    public void 权限被撤销_报明确诊断_两端文件都保住()
    {
        var deniedRoot = DeniedRootFact.Root!;

        // 前置基线：撤权之前远端已有 keep.txt（没准备好就说清楚，别假装通过）。
        var remoteKeep = Path.Combine(deniedRoot, "keep.txt");
        Assert.True(
            File.Exists(remoteKeep),
            $"前置不满足：{remoteKeep} 不存在（需先以可写权限放好基线文件，再把目录改成只读）。");

        // 本地基线一致 + 一个必须写到远端的新文件（制造写操作，才能撞上权限）。
        File.WriteAllText(Path.Combine(_localRoot, "keep.txt"), File.ReadAllText(remoteKeep));
        File.WriteAllText(Path.Combine(_localRoot, "new.txt"), "需要写到远端的新内容");

        var taskId = AddTask("denied", rootB: deniedRoot);

        var result = Run("sync", "--task-id", taskId, "--run");

        // 端点不可写 = 端点/环境不可用（6）；绝不能是「成功」（权限不足不能被当成「远端是空的」）。
        Assert.Equal(ExitCodes.EndpointUnavailable, result.Code);

        // 诊断必须点明权限/不可写，而不是「文件不存在」。
        Assert.Contains("权限", result.Error, StringComparison.Ordinal);

        // 零删除：两端文件都保住。
        Assert.True(File.Exists(Path.Combine(_localRoot, "keep.txt")), "权限被撤销时本地 keep.txt 被删了 —— 数据破坏。");
        Assert.True(File.Exists(Path.Combine(_localRoot, "new.txt")), "权限被撤销时本地 new.txt 被删了 —— 数据破坏。");
        Assert.True(File.Exists(remoteKeep), "权限被撤销时远端 keep.txt 被删了 —— 数据破坏。");
        Assert.False(File.Exists(Path.Combine(deniedRoot, "new.txt")), "只读目录里不应出现新文件。");
    }

    [SmbFact]
    public void 远端目录消失_这一轮被记为端点不可达_本地文件一个不少()
    {
        // 真机标定（docs/experiments/16-smb-outage-calibration-断联标定.md）：
        // 这台 NAS 上「远端目录被移走」报 Win32 3（ERROR_PATH_NOT_FOUND）。
        // 它必须被归成**端点不可用**，不能归成「路径局部」——
        // 否则引擎不会写补偿标记（下一轮就可能把「读不到的远端」当成「空的远端」）。
        var taskId = AddTask("vanished");

        File.WriteAllText(Path.Combine(_localRoot, "keep.txt"), "基线内容");
        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", taskId, "--run").Code);

        // 断线：把远端同步目录改名（共享路径被移走）。
        var hidden = _nasRoot + "-hidden";
        Directory.Move(_nasRoot, hidden);
        _createdOnNas.Remove(_nasRoot);
        _createdOnNas.Add(hidden);

        var during = Run("--json", "sync", "--task-id", taskId, "--run");

        // 退出码 6 = 端点或环境不可用（不是 3 配置错、也不是 4 同步失败）。
        Assert.Equal(ExitCodes.EndpointUnavailable, during.Code);

        // 诊断必须带原始 Win32 错误码（现场排障的第一手证据）。
        // 注意：--json 模式下诊断在 **输出** 里（stderr 只给人类可读行）。
        var payload = during.Output;
        Assert.Contains("Win32 错误 3", payload, StringComparison.Ordinal);
        Assert.Contains("endpoint_unavailable", payload, StringComparison.Ordinal);

        // 零删除。
        Assert.True(File.Exists(Path.Combine(_localRoot, "keep.txt")), "端点不可用期间本地文件被删了 —— 数据破坏。");

        Directory.Move(hidden, _nasRoot);
        _createdOnNas.Remove(hidden);
        _createdOnNas.Add(_nasRoot);
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>建任务并返回 task id。</summary>
    private string AddTask(string suffix, string? rootB = null, bool permanentRecycle = false)
    {
        var taskId = $"acc-{suffix}-{Guid.NewGuid():N}"[..24];

        var args = new List<string>
        {
            "task", "add",
            "--name", "验收任务",
            "--root-a", _localRoot,
            "--root-b", rootB ?? _nasRoot,
            "--task-id", taskId,
        };

        if (permanentRecycle)
        {
            // 远端 root 与状态目录不在同一个卷时会被「跨卷」校验挡下（退出码 3）。
            // 这里要验的是「端点不可达」，所以显式声明该侧不产生回收对象。
            args.Add("--recycle-b");
            args.Add("permanent");
            args.Add("--i-accept-unrecoverable-deletes");
        }
        else
        {
            // NAS 侧状态目录必须落在同一个共享里（回收区不得跨卷复制 + 删除）。
            args.Add("--state-root-b");
            args.Add(_nasStateRoot);
        }

        var result = Run([.. args]);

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
}

/// <summary>
/// 「权限撤销」验收的夹具：环境变量 <c>FILESYNC_PROBE_SMB_DENIED_ROOT</c>
/// 指向一个**写权限已被撤销**的远端目录。
///
/// 为什么要有这个开关：那台 NAS 上客户端改 ACL **不生效**
/// （<c>icacls /deny</c>、<c>/grant:r</c> 都是「报告成功、实际没变」），
/// 而撤销 Windows 凭据管理器里的条目不可逆 —— 所以这一步必须由
/// NAS 管理员在 fnOS 界面上做。管理员做完之后，把目录路径放进这个环境变量即可。
/// </summary>
public static class DeniedRootFact
{
    public const string RootVariable = "FILESYNC_PROBE_SMB_DENIED_ROOT";

    public static string? Root
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(RootVariable);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }
}

/// <summary>只在配置了「已撤销权限的远端目录」时运行的用例。</summary>
public sealed class DeniedRootFactAttribute : FactAttribute
{
    public DeniedRootFactAttribute()
    {
        if (DeniedRootFact.Root is null)
        {
            Skip = $"未设置 {DeniedRootFact.RootVariable}（需 NAS 管理员先撤销该目录的写权限），跳过「权限撤销」验收。";
        }
    }
}
