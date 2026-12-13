using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 假的网络驱动器解析器：把指定盘符当成映射盘，指向指定 UNC。
///
/// 为什么需要它：「映射盘是不是远端」「映射盘背后的 UNC 是什么」这两个判定
/// 在真实环境里需要先 <c>net use</c> 才能构造，用例就必须依赖 NAS 与管理员权限；
/// 抽出解析器后，判定逻辑本身可以确定性地测。
/// </summary>
public sealed class FakeNetworkDriveResolver : INetworkDriveResolver
{
    private readonly Dictionary<string, string> _mappings;

    public FakeNetworkDriveResolver(params (string Drive, string Unc)[] mappings)
    {
        _mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (drive, unc) in mappings)
        {
            _mappings[drive] = unc;
        }
    }

    public List<string> ResolvedCalls { get; } = [];

    public bool IsNetworkDrive(string path)
    {
        if (!WindowsPathIdentity.TryGetDriveRoot(path, out var driveRoot))
        {
            return false;
        }

        return _mappings.ContainsKey(driveRoot);
    }

    public bool TryResolveUnc(string path, out string uncPath)
    {
        uncPath = string.Empty;

        if (!WindowsPathIdentity.TryGetDriveRoot(path, out var driveRoot))
        {
            return false;
        }

        ResolvedCalls.Add(path);

        if (!_mappings.TryGetValue(driveRoot, out var unc))
        {
            return false;
        }

        var remainder = path[driveRoot.Length..].TrimStart('\\', '/');

        uncPath = remainder.Length == 0 ? unc : unc + "\\" + remainder;

        return true;
    }
}

/// <summary>
/// Windows 路径身份判定：UNC 与网络映射盘必须同口径。
///
/// 这是一条**数据安全**相关的判定：只认 UNC 的旧口径会把映射盘当本地卷，
/// 于是「远端完整但为空」保护失效（WORKLOG §34.2 抓到的数据破坏 bug 会从映射盘回来）。
/// </summary>
public class WindowsPathIdentityTests
{
    private static readonly FakeNetworkDriveResolver Resolver =
        new(("Z:", @"\\nas\share"));

    [Theory]
    [InlineData(@"\\nas\share\dir")]
    [InlineData(@"\\nas\share")]
    public void UNC_一律判定为远端(string path)
    {
        Assert.True(WindowsPathIdentity.IsRemote(path, Resolver));
        Assert.True(WindowsPathIdentity.IsUnc(path));
    }

    [Fact]
    public void 映射盘_判定为远端()
    {
        Assert.True(WindowsPathIdentity.IsRemote("Z:\\dir", Resolver));
        Assert.False(WindowsPathIdentity.IsUnc("Z:\\dir"));
    }

    [Theory]
    [InlineData("C:\\dir")]
    [InlineData("D:\\dir")]
    [InlineData("\\\\?\\C:\\dir")]
    public void 本地路径_判定为非远端(string path)
    {
        Assert.False(WindowsPathIdentity.IsRemote(path, Resolver));
    }

    [Fact]
    public void 没有映射的盘符_判定为非远端()
    {
        // Y: 从来没被映射过 → 配置问题（目录不存在），不是环境问题。
        Assert.False(WindowsPathIdentity.IsRemote("Y:\\dir", Resolver));
    }

    [Fact]
    public void 映射盘_规范化成它背后的UNC()
    {
        Assert.Equal(@"\\nas\share\dir", WindowsPathIdentity.Canonicalize("Z:\\dir", Resolver));
        Assert.Equal(@"\\nas\share", WindowsPathIdentity.Canonicalize("Z:", Resolver));
    }

    [Fact]
    public void UNC_规范化后保持不变()
    {
        Assert.Equal(@"\\nas\share\dir", WindowsPathIdentity.Canonicalize(@"\\nas\share\dir", Resolver));
    }

    [Fact]
    public void 共享根_从UNC与映射盘取出同一个()
    {
        Assert.True(WindowsPathIdentity.TryGetShareRoot(@"\\nas\share\dir", out var fromUnc, Resolver));
        Assert.True(WindowsPathIdentity.TryGetShareRoot("Z:\\dir", out var fromDrive, Resolver));

        Assert.Equal(@"\\nas\share", fromUnc);
        Assert.Equal(fromUnc, fromDrive);
    }

    [Fact]
    public void 盘符根_只认单字母盘符()
    {
        Assert.True(WindowsPathIdentity.TryGetDriveRoot("Z:\\dir", out var root));
        Assert.Equal("Z:", root);

        Assert.False(WindowsPathIdentity.TryGetDriveRoot("AB:\\dir", out _));
        Assert.False(WindowsPathIdentity.TryGetDriveRoot(@"\\nas\share", out _));
        Assert.False(WindowsPathIdentity.TryGetDriveRoot("relative\\dir", out _));
    }
}

/// <summary>
/// 能力探测的端点类型判定：映射盘必须与 UNC 同口径。
/// </summary>
public class EndpointKindClassificationTests : IDisposable
{
    private readonly string _root;

    public EndpointKindClassificationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-kind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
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
    }

    [Fact]
    public void 本地目录_判定为本地卷()
    {
        var report = new EndpointCapabilityProbe(_root).Probe();

        Assert.Equal(EndpointKind.LocalNtfs, report.Kind);
    }

    [Fact]
    public void 映射盘_判定为SMB远端_共享身份与UNC一致()
    {
        // 把临时目录所在的盘冒充成映射盘：判定只看「这个盘是不是网络盘 + 它背后的 UNC」。
        var driveRoot = Path.GetPathRoot(_root)!.TrimEnd('\\');
        var resolver = new FakeNetworkDriveResolver((driveRoot, @"\\nas\share"));

        var report = new EndpointCapabilityProbe(_root, resolver).Probe();

        // 这是本条判定的要害：映射盘若被判成本地卷，「远端完整但为空」保护就不会生效。
        Assert.Equal(EndpointKind.SmbUnc, report.Kind);
        Assert.Equal("SMB", report.FileSystemType);
        Assert.Equal("nas\\share", report.VolumeName);
    }
}
