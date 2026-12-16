using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Host;
using FileSync.Platform.Windows.Credentials;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// T2.2 凭据（第二刀）：<c>credential set|list|remove</c> 的 CLI 接线、
/// <c>task add --credential</c> 只存目标名、以及「凭据找不到 / 凭据不对」的诊断。
///
/// 盯四件事：
/// <list type="number">
/// <item>**密钥只从标准输入读**，命令行参数里不许出现密码（会进进程列表与 shell 历史）；</item>
/// <item>**任何输出（含 JSON 与错误消息）都不含密钥**；</item>
/// <item><c>--credential</c> 在任务定义里只落**目标名**（<c>FileSync:\\server\share</c>），不落密钥；</item>
/// <item>凭据缺失/凭据不对都是**环境问题** → 走退出码 6（等环境恢复后重试），不是 3。</item>
/// </list>
///
/// 写凭据管理器的用例真的会写当前用户的凭据管理器（一次性目标名，用完即删）。
/// 环境差异用显式断言处理：没有交互式登录会话时 <c>Save</c> 返回
/// <see cref="CredentialStoreStatus.EnvironmentUnsupported"/> 或 <see cref="CredentialStoreStatus.AccessDenied"/>，
/// 断言掉原因后跳过后续步骤 —— 拿到别的错误码照样红。
/// </summary>
[Trait("Category", "IntegrationTests")]
[Collection("CredentialStore")]
public sealed class CredentialCliTests : IDisposable
{
    private readonly string _root;

    private readonly string _dataRoot;

    private readonly string _rootA;

    private readonly string _rootB;

    private readonly WindowsCredentialStore _store = new();

    private readonly List<string> _targets = [];

    public CredentialCliTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-cred-{Guid.NewGuid():N}"[..22]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        foreach (var target in _targets)
        {
            _store.Delete(target);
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
            // 同上。
        }
    }

    // ---------------------------------------------------------------- 用法与安全输入

    [Fact]
    public void credential_无子命令_返回2()
    {
        var result = Run("credential");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("credential", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_未知子命令_返回2_并列出可用子命令()
    {
        var result = Run("credential", "dump");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("set", result.Error, StringComparison.Ordinal);
        Assert.Contains("list", result.Error, StringComparison.Ordinal);
        Assert.Contains("remove", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_set_缺端点或用户名_返回2()
    {
        var noEndpoint = Run("credential", "set", "--user", "u", "--password-stdin");
        Assert.Equal(ExitCodes.UsageError, noEndpoint.Code);

        var noUser = Run("credential", "set", "--endpoint", @"\\nas\share", "--password-stdin");
        Assert.Equal(ExitCodes.UsageError, noUser.Code);
        Assert.Contains("--user", noUser.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_set_缺_password_stdin_返回2_并说明密钥只允许从标准输入读()
    {
        var result = Run("credential", "set", "--endpoint", @"\\nas\share", "--user", "u");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("password-stdin", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_set_不接受命令行里的密码_未知选项返回2且不回显密码()
    {
        // 把密码塞进命令行参数：既不能成功，也不该把密码回显出来。
        var result = Run(
            "credential", "set",
            "--endpoint", @"\\nas\share",
            "--user", "u",
            "--password", "inline-secret");

        Assert.Equal(ExitCodes.UsageError, result.Code);

        // 密钥绝不能被回显（哪怕它是用户自己传错的）。
        Assert.DoesNotContain("inline-secret", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("inline-secret", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_set_标准输入为空_返回2()
    {
        var result = RunWithInput(string.Empty, "credential", "set", "--endpoint", @"\\nas\share", "--user", "u", "--password-stdin");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("标准输入", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_remove_不存在的凭据_返回3()
    {
        var missing = WindowsCredentialStore.TargetPrefix + "cli-missing-" + Guid.NewGuid().ToString("N");

        var result = Run("credential", "remove", "--target", missing);

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
        Assert.Contains("不存在", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void credential_list_JSON_只列本工具的凭据_不含密钥()
    {
        var latest = Supported(_store.Save(NewTarget(), "cli-user", "cli-secret-should-not-leak"));

        if (!latest)
        {
            return;
        }

        var result = Run("--json", "credential", "list");

        Assert.Equal(ExitCodes.Success, result.Code);

        var root = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal("ok", root["outcome"]!.GetValue<string>());

        var credentials = root["result"]!["credentials"]!.AsArray();
        Assert.NotEmpty(credentials);

        foreach (var row in credentials)
        {
            var target = row!["target"]!.GetValue<string>();
            Assert.StartsWith(WindowsCredentialStore.TargetPrefix, target, StringComparison.Ordinal);
            Assert.DoesNotContain("cli-secret-should-not-leak", row.ToJsonString(), StringComparison.Ordinal);
        }

        // 顶层原始 JSON 里也不许出现密钥。
        Assert.DoesNotContain("cli-secret-should-not-leak", result.Output, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 真凭据管理器往返

    [Fact]
    public void credential_set_list_remove_往返_且输出不含密钥()
    {
        // 一次性共享名 → 一次性目标名。
        var share = @"\\filesync-cli-test-" + Guid.NewGuid().ToString("N")[..8] + @"\share";
        var expectedTarget = WindowsCredentialStore.TargetForEndpoint(share);
        _targets.Add(expectedTarget);

        const string secret = "cli-密码-①②③-should-not-leak";

        var set = RunWithInput(secret + "\n", "credential", "set", "--endpoint", share, "--user", "nas-user", "--password-stdin");

        if (set.Code != ExitCodes.Success)
        {
            // 环境不支持（无交互式登录会话）：断言退出码后提前返回。
            Assert.Equal(ExitCodes.ConfigurationInvalid, set.Code);
            return;
        }

        Assert.Equal(ExitCodes.Success, set.Code);
        Assert.Contains(expectedTarget, set.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, set.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, set.Error, StringComparison.Ordinal);

        // 真的写进了凭据管理器（不是写文件）。
        var read = _store.TryRead(expectedTarget);
        Assert.Equal(CredentialStoreStatus.Ok, read.Status);
        Assert.Equal("nas-user", read.Credential!.UserName);
        Assert.Equal(secret, read.Credential.Secret);

        var list = Run("credential", "list");
        Assert.Equal(ExitCodes.Success, list.Code);
        Assert.Contains(expectedTarget, list.Output, StringComparison.Ordinal);
        Assert.Contains("nas-user", list.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, list.Output, StringComparison.Ordinal);

        var remove = Run("credential", "remove", "--endpoint", share);
        Assert.Equal(ExitCodes.Success, remove.Code);
        Assert.DoesNotContain(secret, remove.Output, StringComparison.Ordinal);

        Assert.Equal(CredentialStoreStatus.NotFound, _store.TryRead(expectedTarget).Status);
    }

    // ---------------------------------------------------------------- task add --credential

    [Fact]
    public void task_add_带凭据_任务定义只存目标名_不落密钥()
    {
        var add = Run(
            "task", "add",
            "--name", "凭据任务",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share",
            "--credential-b", @"\\nas\share",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");

        Assert.Equal(ExitCodes.Success, add.Code);

        // 任务定义里落的是目标名，不是共享路径本身、更不是密钥。
        var list = Run("--json", "task", "list");
        var task = JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
        Assert.Equal(@"FileSync:\\nas\share", task["credentialB"]!.GetValue<string>());
        Assert.True(task["credentialA"] is null);

        // tasks.json 原始文件里不能有任何密码字样（目标名例外，它本身只是路径）。
        var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
        Assert.Contains("FileSync:", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("password", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void task_add_带完整目标名_原样保存()
    {
        var add = Run(
            "task", "add",
            "--name", "完整目标名",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share",
            "--credential-b", @"FileSync:\\nas\share",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");

        Assert.Equal(ExitCodes.Success, add.Code);

        var list = Run("--json", "task", "list");
        var task = JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
        Assert.Equal(@"FileSync:\\nas\share", task["credentialB"]!.GetValue<string>());
    }

    [Fact]
    public void task_add_不带凭据_JSON里为null_且不探测不建凭据()
    {
        var add = Run("task", "add", "--name", "无凭据", "--root-a", _rootA, "--root-b", _rootB);

        Assert.Equal(ExitCodes.Success, add.Code);

        var list = Run("--json", "task", "list");
        var task = JsonNode.Parse(list.Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
        Assert.True(task["credentialA"] is null);
        Assert.True(task["credentialB"] is null);
    }

    [Fact]
    public void task_add_带凭据不探测_没配凭据也能建任务()
    {
        // task add 不探测端点、不建凭据：凭据是运行时的事。
        var add = Run(
            "task", "add",
            "--name", "未配凭据也能加",
            "--root-a", _rootA,
            "--root-b", @"\\nas-nonexistent\share",
            "--credential-b", @"\\nas-nonexistent\share",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");

        Assert.Equal(ExitCodes.Success, add.Code);
    }

    // ---------------------------------------------------------------- 凭据按侧指定

    [Fact]
    public void task_add_简写_落到唯一那个远端侧()
    {
        // 一远一近时，--credential 简写落到远端侧（A 本地 → 落到 B）。
        var add = Run(
            "task", "add",
            "--name", "简写",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share",
            "--credential", @"\\nas\share",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes");

        Assert.Equal(ExitCodes.Success, add.Code);

        var task = JsonNode.Parse(Run("--json", "task", "list").Output)!["result"]!["tasks"]!.AsArray()[0]!.AsObject();
        Assert.Equal(@"FileSync:\\nas\share", task["credentialB"]!.GetValue<string>());
        Assert.True(task["credentialA"] is null);
    }

    [Fact]
    public void task_add_两端都远端_简写报错_必须分侧写()
    {
        var add = Run(
            "task", "add",
            "--name", "两端都远",
            "--root-a", @"\\nas-a\share",
            "--root-b", @"\\nas-b\share",
            "--credential", @"\\nas-a\share");

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains("--credential-a", add.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void task_add_两端都本地_简写报错_没有远端可用凭据()
    {
        var add = Run(
            "task", "add",
            "--name", "两端都本地",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--credential", @"\\nas\share");

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains("本地", add.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void task_add_凭据给了本地侧_报错_而不是建出一个必然失败的任务()
    {
        var add = Run(
            "task", "add",
            "--name", "凭据给本地侧",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share",
            "--credential-a", @"\\nas\share");

        Assert.Equal(ExitCodes.UsageError, add.Code);
        Assert.Contains("--credential-a", add.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void task_add_简写与分侧同时用_报错()
    {
        var add = Run(
            "task", "add",
            "--name", "重复指定",
            "--root-a", _rootA,
            "--root-b", @"\\nas\share",
            "--credential", @"\\nas\share",
            "--credential-b", @"\\nas\share");

        Assert.Equal(ExitCodes.UsageError, add.Code);
    }

    // ---------------------------------------------------------------- 运行时：凭据缺失 / 不对

    [Fact]
    public void 凭据不存在_端点构造报端点不可用_并指出怎么补()
    {
        var bogus = WindowsCredentialStore.TargetPrefix + "cli-missing-" + Guid.NewGuid().ToString("N");

        var ex = Assert.Throws<EndpointException>(() =>
            WindowsFileSystemEndpoint.CreateProbed(@"\\nas-no-such-cred\share", credentialTarget: bogus));

        Assert.Contains("没有找到凭据", ex.Message, StringComparison.Ordinal);
        Assert.Contains("credential set", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 本地根目录带凭据_明确拒绝_不说成配置错()
    {
        var bogus = WindowsCredentialStore.TargetPrefix + "cli-missing-" + Guid.NewGuid().ToString("N");

        var ex = Assert.Throws<EndpointException>(() =>
            WindowsFileSystemEndpoint.CreateProbed(_rootA, credentialTarget: bogus));

        Assert.Contains("远端", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void sync_带不存在的凭据_退出码6_不是配置错()
    {
        // 两头用 UNC 根；删除改 permanent 就先不碰数据目录的跨卷校验（回收区不是本用例要测的东西）。
        // 这样端点的凭据检查才会先命中「凭据不存在」。
        var share = @"\\nas-no-such-cred\share";
        var add = Run(
            "task", "add",
            "--name", "缺凭据",
            "--root-a", share + @"\a",
            "--root-b", share + @"\b",
            "--recycle-a", "permanent",
            "--recycle-b", "permanent",
            "--i-accept-unrecoverable-deletes",
            "--credential-a", share);

        Assert.Equal(ExitCodes.Success, add.Code);

        var taskId = JsonNode.Parse(Run("--json", "task", "list").Output)!["result"]!["tasks"]!.AsArray()[0]!["taskId"]!.GetValue<string>();

        var sync = Run("--json", "sync", "--task-id", taskId, "--run");

        // 凭据缺失是环境问题（等环境恢复后重试），不是「去改配置」。
        Assert.Equal(ExitCodes.EndpointUnavailable, sync.Code);
        Assert.Contains("没有找到凭据", sync.Output + sync.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1326, true, false)]
    [InlineData(86, true, false)]
    [InlineData(1219, false, true)]
    [InlineData(53, false, false)]
    [InlineData(0, false, false)]
    public void 连接失败分类_凭据不对与会话冲突分开(int win32, bool rejected, bool conflict)
    {
        var result = new SmbConnectResult
        {
            Connected = false,
            Win32Error = win32,
            Message = "x",
        };

        Assert.Equal(rejected, result.IsCredentialRejected);
        Assert.Equal(conflict, result.IsSessionConflict);
    }

    [Theory]
    [InlineData(1326, "凭据无效或已过期")]
    [InlineData(86, "凭据无效或已过期")]
    [InlineData(1219, "已经有一个会话")]
    [InlineData(85, "已被占用")]
    [InlineData(53, "不可达")]
    [InlineData(64, "网络名已不可用")]
    public void 连接失败诊断_每一个错误码都说人话且给出下一步(int win32, string expected)
    {
        var message = SmbCredentialConnector.DescribeFailure(win32, @"\\nas\share", "nas-user");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Contains(win32.ToString(System.Globalization.CultureInfo.InvariantCulture), message, StringComparison.Ordinal);
        Assert.Contains(@"\\nas\share", message, StringComparison.Ordinal);
    }

    [SmbFact]
    public void 真机_凭据密码不对_给可行动诊断_且不泄露密钥()
    {
        var shareRoot = SmbTestEndpoint.Root!;
        var target = NewTarget();
        const string secret = "definitely-wrong-password-12345";

        if (!Supported(_store.Save(target, "filesync-wrong-user", secret)))
        {
            return;
        }

        var ex = Assert.Throws<EndpointException>(() =>
            WindowsFileSystemEndpoint.CreateProbed(shareRoot, credentialTarget: target));

        // 真机上现在看到的有两种：
        //   1326 / 86 → 「凭据无效或已过期」（凭据真的不对）；
        //   1219 → 「已经有一个会话」（同一台 NAS 已有别的会话，本机不允许两个用户名）。
        // 两种都必须给出可行动的话，且绝不能把密钥回显出来。
        var diagnosed = ex.Message.Contains("凭据无效或已过期", StringComparison.Ordinal)
            || ex.Message.Contains("已经有一个会话", StringComparison.Ordinal);

        Assert.True(diagnosed, $"期望诊断点明「凭据无效/过期」或「已有会话」，实际：{ex.Message}");
        Assert.Contains("Win32 错误", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);

        // 第二种情况下，诊断必须告诉人怎么办（断开既有会话 / 换既有凭据）。
        if (ex.Message.Contains("已经有一个会话", StringComparison.Ordinal))
        {
            Assert.Contains("断开既有会话", ex.Message, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- 辅助

    [Fact]
    public void 本机SMB服务端_密码不对_报1326或86_凭据无效或已过期()
    {
        // 本机自带的 SMB 服务端（管理共享 C$）就是一个**真的 SMB 服务端**：
        // 用错密码去连，服务器会真的走一遍 NTLM 认证并拒绝 —— 拿到的是真 Win32 错误码，不是我们编的。
        // （fnOS NAS 不在本网段时，这条仍然是可跑的真机验证。）
        const string root = @"\\localhost\C$";
        const string user = "filesync-probe-user";
        const string secret = "definitely-wrong-password-9x7";

        var credential = new StoredCredential { UserName = user, Secret = secret };
        var result = SmbCredentialConnector.Connect(root, credential);

        if (result.Connected)
        {
            // 本机允许来宾/免密登录（EnableInsecureGuestLogons），认证根本不会被拒 —— 这条断言不成立。
            return;
        }

        if (result.Win32Error is SmbCredentialConnector.ErrorBadNetPath or SmbCredentialConnector.ErrorNetNameDeleted)
        {
            // 本机 SMB 服务端没开（或共享不可达）：环境不具备条件，不当成产品缺陷。
            return;
        }

        // 同一台服务端（localhost C$）不同轮次观察到 1326（ERROR_LOGON_FAILURE）也观察到 86
        // （ERROR_INVALID_PASSWORD）——两者都是真实的「凭据不对」类拒绝，诊断文案相同，
        // 所以这里只钉「确实是凭据类拒绝（1326 或 86）」+「文案点明凭据无效或已过期」，
        // 不能钉死单一数字（那是偶发红）。
        Assert.True(
            result.Win32Error is SmbCredentialConnector.ErrorLogonFailure or SmbCredentialConnector.ErrorInvalidPassword,
            $"期望凭据类拒绝（1326 或 86），实际 Win32 {result.Win32Error}：{result.Message}");
        Assert.Contains("凭据无效或已过期", result.Message, StringComparison.Ordinal);
        Assert.Contains("Win32 错误", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result.ToString(), StringComparison.Ordinal);
    }

    [SmbFact]
    public void 真机_用凭据建会话并同步成功_任务定义里没有密钥()
    {
        // 端到端：写凭据 → 任务引用凭据 → 运行时读出来建 SMB 会话 → 同步真的把文件送过去。
        // 凭据用仓库自带 SMB 实验环境的账号（tools/smb-lab/README.md）；对不上这台机器就跳过。
        var shareRoot = SmbTestEndpoint.Root!;
        var target = WindowsCredentialStore.TargetForEndpoint(shareRoot);
        const string user = "probeuser";
        const string secret = "probe-pass-123";

        _targets.Add(target);

        if (!Supported(_store.Save(target, user, secret)))
        {
            return;
        }

        var remoteDir = "filesync-cred-" + Guid.NewGuid().ToString("N");
        var remoteRoot = Path.Combine(shareRoot, remoteDir);
        var localRoot = Path.Combine(_root, "e2e-local");
        Directory.CreateDirectory(localRoot);
        File.WriteAllText(Path.Combine(localRoot, "e2e.txt"), "端到端");

        try
        {
            var add = Run(
                "task", "add",
                "--name", "凭据端到端",
                "--root-a", localRoot,
                "--root-b", remoteRoot,
                "--credential-b", shareRoot,
                "--recycle-a", "permanent",
                "--recycle-b", "permanent",
                "--i-accept-unrecoverable-deletes");

            Assert.Equal(ExitCodes.Success, add.Code);

            // 任务定义里只有目标名，没有密钥。
            var raw = File.ReadAllText(Path.Combine(_dataRoot, "tasks.json"));
            Assert.Contains("FileSync:", raw, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);

            var taskId = JsonNode.Parse(Run("--json", "task", "list").Output)!["result"]!["tasks"]!.AsArray()[0]!["taskId"]!.GetValue<string>();
            var sync = Run("--json", "sync", "--task-id", taskId, "--run");

            if (sync.Code == ExitCodes.EndpointUnavailable)
            {
                // 这台服务器的凭据不是上面那套（1326/86），或者已有别的会话（1219）——
                // 环境不具备条件，诊断已经由另一条用例钉住。
                Assert.DoesNotContain(secret, sync.Output + sync.Error, StringComparison.Ordinal);
                return;
            }

            Assert.Equal(ExitCodes.Success, sync.Code);

            // 文件真的到了远端（逐字节）。
            var copied = Path.Combine(remoteRoot, "e2e.txt");
            Assert.True(File.Exists(copied), $"远端应收到 e2e.txt，实际没有：{remoteRoot}");
            Assert.Equal("端到端", File.ReadAllText(copied));
        }
        finally
        {
            try
            {
                if (Directory.Exists(remoteRoot))
                {
                    Directory.Delete(remoteRoot, recursive: true);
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
    }

    private string NewTarget()
    {
        var target = WindowsCredentialStore.TargetPrefix + "cli-test-" + Guid.NewGuid().ToString("N");
        _targets.Add(target);
        return target;
    }

    /// <summary>环境是否支持凭据管理器（不支持时断言掉原因后返回 false）。</summary>
    private static bool Supported(CredentialStoreResult saved)
    {
        if (saved.Success)
        {
            return true;
        }

        Assert.Contains(
            saved.Status,
            new[] { CredentialStoreStatus.EnvironmentUnsupported, CredentialStoreStatus.AccessDenied });

        return false;
    }

    /// <summary>CLI 退出码视角的环境支持判定：成功返回 true；否则断言是环境不支持那两类之一。</summary>
    private (int Code, string Output, string Error) Run(params string[] args) =>
        RunWithInput(string.Empty, args);

    private (int Code, string Output, string Error) RunWithInput(string input, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error, new StringReader(input));

        return (code, output.ToString(), error.ToString());
    }
}
