using FileSync.Platform.Windows.Credentials;

namespace FileSync.Tests;

/// <summary>
/// 凭据存储（T2.2 的「凭据」部分）：走 Windows 凭据管理器，**不落明文**。
///
/// 这些用例真的会写当前用户的凭据管理器（用 `FileSync:test-<guid>` 这种一次性目标名，
/// 用完即删）。不能改成假实现：这一层要证明的正是「OS 里真的存得下、读得回、删得掉」。
///
/// 环境差异用**显式断言**处理：服务账户/部分 CI 没有交互式登录会话，
/// 此时 `Save` 会返回 <see cref="CredentialStoreStatus.EnvironmentUnsupported"/> 或
/// <see cref="CredentialStoreStatus.AccessDenied"/>。我们断言「确实是这两个码之一」然后跳过后续步骤
/// —— 不是静默通过：拿到别的错误码（例如参数错、路径错）用例照样红。
/// </summary>
[Trait("Category", "IntegrationTests")]
[Collection("CredentialStore")]
public sealed class WindowsCredentialStoreTests : IDisposable
{
    private readonly WindowsCredentialStore _store = new();

    private readonly List<string> _targets = [];

    public void Dispose()
    {
        foreach (var target in _targets)
        {
            _store.Delete(target);
        }
    }

    [Fact]
    public void 保存后能读回_用户名与密钥一字不差()
    {
        var target = NewTarget();
        const string secret = "P@ssw0rd-中文-密码-①②③";

        var saved = _store.Save(target, "nas-user", secret);

        if (!Supported(saved))
        {
            return;
        }

        var read = _store.TryRead(target);

        Assert.Equal(CredentialStoreStatus.Ok, read.Status);
        Assert.Equal("nas-user", read.Credential!.UserName);
        Assert.Equal(secret, read.Credential.Secret);
    }

    [Fact]
    public void 删除后读不到_且删除是幂等的()
    {
        var target = NewTarget();

        if (!Supported(_store.Save(target, "u", "s")))
        {
            return;
        }

        Assert.True(_store.Delete(target).Success);

        var afterDelete = _store.TryRead(target);
        Assert.Equal(CredentialStoreStatus.NotFound, afterDelete.Status);
        Assert.Null(afterDelete.Credential);

        // 再删一次：不存在也算成功（幂等），不能因为「已经没了」让调用方报错。
        Assert.True(_store.Delete(target).Success);
    }

    [Fact]
    public void 不存在的目标_返回NotFound而不是抛异常()
    {
        var read = _store.TryRead("FileSync:test-does-not-exist-" + Guid.NewGuid().ToString("N"));

        Assert.Equal(CredentialStoreStatus.NotFound, read.Status);
        Assert.Null(read.Credential);
        Assert.Contains("不存在", read.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public void 同名目标重复保存_后写覆盖前写()
    {
        var target = NewTarget();

        if (!Supported(_store.Save(target, "first-user", "first-secret")))
        {
            return;
        }

        Assert.True(_store.Save(target, "second-user", "second-secret").Success);

        var read = _store.TryRead(target);
        Assert.Equal("second-user", read.Credential!.UserName);
        Assert.Equal("second-secret", read.Credential.Secret);
    }

    [Theory]
    [InlineData("", "u", "s")]
    [InlineData("FileSync:test-x", "", "s")]
    [InlineData("FileSync:test-x", "u", "")]
    public void 空目标或空用户名或空密钥_被拒绝(string target, string userName, string secret)
    {
        var result = _store.Save(target, userName, secret);

        Assert.Equal(CredentialStoreStatus.InvalidArgument, result.Status);
        Assert.False(result.Success);
    }

    [Fact]
    public void 超长密钥_明确拒绝而不是悄悄截断()
    {
        // 上限 2560 字节；UTF-16 下 1300 个字符就是 2600 字节。
        var secret = new string('x', 1300);

        var result = _store.Save(NewTarget(), "u", secret);

        Assert.Equal(CredentialStoreStatus.InvalidArgument, result.Status);
        Assert.Contains("上限", result.Message!, StringComparison.Ordinal);

        // 消息里绝不能出现密钥本身。
        Assert.DoesNotContain("xxxx", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 结果对象与凭据对象的字符串形式都不泄露密钥()
    {
        var credential = new StoredCredential { UserName = "u", Secret = "top-secret" };
        var result = new CredentialStoreResult
        {
            Status = CredentialStoreStatus.Failed,
            Win32Error = 1312,
            Message = "写入凭据失败（Win32 错误 1312）。",
        };

        Assert.DoesNotContain("top-secret", credential.ToString(), StringComparison.Ordinal);
        Assert.Contains("***", credential.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret", result.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\\192.168.1.101\filesync", @"FileSync:\\192.168.1.101\filesync")]
    [InlineData(@"\\NAS\Share\", @"FileSync:\\nas\share")]
    [InlineData(@"\\nas\SHARE\项目\A", @"FileSync:\\nas\share")]
    [InlineData(@"\\nas\share/sub/dir", @"FileSync:\\nas\share")]
    [InlineData(@"Z:\", @"FileSync:Z:")]
    public void 端点路径归一成共享级目标名(string endpoint, string expected)
    {
        Assert.Equal(expected, WindowsCredentialStore.TargetForEndpoint(endpoint));
    }

    [Fact]
    public void 不同共享必须得到不同的目标名()
    {
        var a = WindowsCredentialStore.TargetForEndpoint(@"\\nas\share-a");
        var b = WindowsCredentialStore.TargetForEndpoint(@"\\nas\share-b");
        var c = WindowsCredentialStore.TargetForEndpoint(@"\\other\share-a");

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
    }

    // ---------------------------------------------------------------- 辅助

    private string NewTarget()
    {
        var target = WindowsCredentialStore.TargetPrefix + "test-" + Guid.NewGuid().ToString("N");
        _targets.Add(target);
        return target;
    }

    /// <summary>环境是否支持凭据管理器（不支持时用例断言掉原因后提前返回）。</summary>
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
}
