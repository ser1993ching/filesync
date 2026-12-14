using System.ComponentModel;
using FileSync.Storage;

namespace FileSync.Tests;

/// <summary>
/// <see cref="LeaseFileErrors"/> 的门禁（Card M）。
///
/// 这个类看起来只是「读一下 HResult」，但它是**互斥语义的唯一判据**：
/// 判错成 true → 磁盘满 / 权限不足被吞成「有人持有」，故障静默消失；
/// 判错成 false → 正常的并发竞争被抛成异常，上层当故障处理。
/// 所以这里逐码钉，并且**两条包装路径**（HResult 直带 / Win32Exception 在 InnerException 里）都覆盖。
///
/// 关键的一条是「认不出 → false」：这是数据安全方向的要求，不是保守偏好。
///
/// **踩过的坑**：<c>new IOException("x") { HResult = … }</c> **设不上 HResult** ——
/// xUnit 里看到的是 5664（memcmp 的 ordinal 0x1620），不是你以为的 0x80070050。
/// 所以伪造码一律走「NativeErrorCode 包装」路径（<see cref="FakeWin32Exception"/>），
/// 「HResult 直带」这条路只靠真实现象去证
/// （<see cref="真实的CreateNew撞已存在_判定为已存在"/> / <see cref="包装路径的真实FileMove撞已存在_判定为已存在"/>）。
/// </summary>
public sealed class LeaseFileErrorsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesync-leaseerr-" + Guid.NewGuid().ToString("N")[..12]);

    public LeaseFileErrorsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 1. 已存在

    [Fact]
    public void 包装路径的真实FileMove撞已存在_判定为已存在()
    {
        // **两条路由 × 形状** 的第一次实测（本用例是探针转来的，结论写在这里，免得后人重新怀疑）：
        // <list type="bullet">
        // <item>File.Move(源, 目标已存在, overwrite: false) → <see cref="IOException"/>，
        // HResult 0x80070050、Win32 80、**InnerException 为 null**（不包装 Win32Exception）；</item>
        // <item>「NativeErrorCode 包装」这条路只能靠 <see cref="FakeWin32Exception"/> 造样件 ——
        // 因为 <c>new Exception(...) { HResult = … }</c> 在 .NET 上**设不上** HResult
        // （xUnit 里看到的是 5664 = memcmp 的 ordinal），伪造 HResult 只能靠 P/Invoke。</item>
        // </list>
        var source = Path.Combine(_root, "source.json");
        var taken = Path.Combine(_root, "taken.json");
        File.WriteAllText(source, "{}");
        File.WriteAllText(taken, "{}");

        var ex = Assert.Throws<IOException>(() => File.Move(source, taken, overwrite: false));

        Assert.True(
            LeaseFileErrors.IsAlreadyExists(ex),
            $"File.Move 撞已存在应判成「已存在」，实际 HResult=0x{ex.HResult:X8}（Win32 {LeaseFileErrors.Win32Error(ex)}）。");
    }

    [Theory]
    [InlineData(80)]   // ERROR_FILE_EXISTS（.NET 在 FileMode.CreateNew 上实测报的就是它）
    [InlineData(183)]  // ERROR_ALREADY_EXISTS
    public void 已存在码经Win32Exception包装_判定为true(int win32)
    {
        // 包装路径：IOException 只有一句消息，真码在 InnerException 上的 Win32Exception
        // （P/Invoke 经第三方封装的形状）。
        Assert.True(LeaseFileErrors.IsAlreadyExists(
            new IOException("已存在", new Win32Exception(win32))));

        // 这条包装路径要求 HResult 不冒充 Win32 码，**必须在 Win32Exception 上清掉它**：
        // Win32Exception 会把 NativeErrorCode 写进继承来的 HResult 低 16 位，
        // 再经 0x80004005 形状包装 —— 于是 183 这种 > 127 的码在低 16 位里读出来是
        // 0x40B7（16567），不是 183。这正是「只读 HResult 时碰巧对」的典型：
        // 80（0x50）在低 16 位里恰好还原，183 不会。
        Assert.True(LeaseFileErrors.IsAlreadyExists(
            new IOException("已存在", new FakeWin32Exception(win32))));
    }

    [Fact]
    public void 真实的CreateNew撞已存在_判定为已存在()
    {
        // 不靠构造异常：真的让 FileMode.CreateNew 撞一次。
        // 这条同时证明了「HRESULT 直带」那条路径 —— .NET 自己抛出的 IOException 就是那个形状
        // （实测 0x80070050 / Win32 80），与 REPORT-flake-1700.md §2.3(a) 的探针一致。
        var path = Path.Combine(_root, "existing.json");
        File.WriteAllText(path, "{}");

        var ex = Assert.Throws<IOException>(
            () => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));

        Assert.True(
            LeaseFileErrors.IsAlreadyExists(ex),
            $"CreateNew 撞已存在应被认成「已存在」，实际 HResult=0x{ex.HResult:X8}（Win32 {LeaseFileErrors.Win32Error(ex)}）。");

        // 顺便把「低 16 位就是码」这件事钉在真异常上，而不是钉在伪造品上。
        Assert.Equal(80, LeaseFileErrors.Win32Error(ex));
    }

    [Fact]
    public void 真实的FileMove源不存在_判定为路径不存在()
    {
        var ex = Assert.Throws<FileNotFoundException>(() =>
            File.Move(Path.Combine(_root, "nope.json"), Path.Combine(_root, "nope.claim.json")));

        // FileNotFoundException 本身就是「不存在」，码是 2 / 3；判定函数要能认出这条真异常。
        Assert.True(
            LeaseFileErrors.IsPathNotFound(ex),
            $"FileNotFoundException 应判成路径不存在，实际 HResult=0x{ex.HResult:X8}。");
    }

    // ---------------------------------------------------------------- 2. 不是「已存在」

    [Theory]
    [InlineData(39)]  // ERROR_HANDLE_DISK_FULL：磁盘满 —— 必须上抛，绝不能被当成「有人持有」
    [InlineData(5)]   // ERROR_ACCESS_DENIED：目录不可写
    [InlineData(2)]   // ERROR_FILE_NOT_FOUND
    [InlineData(3)]   // ERROR_PATH_NOT_FOUND
    [InlineData(32)]  // ERROR_SHARING_VIOLATION
    [InlineData(87)]  // ERROR_INVALID_PARAMETER（SMB 上原子替换不可用实测码）
    [InlineData(0)]
    public void 其它Win32码_判定为false(int win32)
    {
        Assert.False(LeaseFileErrors.IsAlreadyExists(new IOException("别的错误", new FakeWin32Exception(win32))));
        Assert.False(LeaseFileErrors.IsAlreadyExists(new UnauthorizedAccessException("别的错误", new FakeWin32Exception(win32))));
    }

    [Fact]
    public void 认不出错误码_判定为false_而不是当成已存在()
    {
        // 数据安全方向：未知一律 false = 「不是已存在」= 异常继续上抛。
        // 反过来（未知当成已存在）会让磁盘满/权限故障静默消失。
        Assert.False(LeaseFileErrors.IsAlreadyExists(new IOException("没有码")));
        Assert.False(LeaseFileErrors.IsAlreadyExists(new IOException("只有一句话", new InvalidOperationException("inner"))));
        Assert.False(LeaseFileErrors.IsAlreadyExists(new UnauthorizedAccessException("权限")));
        Assert.False(LeaseFileErrors.IsAlreadyExists(new InvalidOperationException("不是 IO")));
        Assert.False(LeaseFileErrors.IsAlreadyExists(new Exception()));

        // 连 null 都不许抛（filter 里抛 = 把判断变成另一种故障）。
        Assert.False(LeaseFileErrors.IsAlreadyExists(null!));
    }

    [Fact]
    public void 真实的目录路径冲突_码是183但含义不是竞争()
    {
        // 真实场景：把「目录的父级」写成一个普通文件名，再 CreateDirectory。
        // 实测 Win32 183（ERROR_ALREADY_EXISTS）—— 码是「已存在」，但已存在的是文件、不是目录。
        // 判定函数认 183，所以这里**在判定函数层**它会是 true；
        // 重要的是 FileLeaseProvider 只把 IsAlreadyExists 用在 CreateNew 的那个 catch 上，
        // 这条由 FileLeaseProviderTests.非已存在的IOException必须上抛_不许被吞成有人持有 守住。
        var blocker = Path.Combine(_root, "plain-file");
        File.WriteAllText(blocker, "x");

        var ex = Assert.Throws<IOException>(() => Directory.CreateDirectory(Path.Combine(blocker, "sub")));

        // 钉住实测码，别让「以为它是 183」这种假设漂移而不被发现。
        Assert.Equal(183, LeaseFileErrors.Win32Error(ex));
    }

    // ---------------------------------------------------------------- 3. 路径不存在

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void 路径不存在的Win32码_判定为true(int win32)
    {
        Assert.True(LeaseFileErrors.IsPathNotFound(new IOException("不存在", new FakeWin32Exception(win32))));
        Assert.True(LeaseFileErrors.IsPathNotFound(new UnauthorizedAccessException("不存在", new FakeWin32Exception(win32))));
    }

    [Theory]
    [InlineData(39)]
    [InlineData(5)]
    [InlineData(80)]
    [InlineData(183)]
    [InlineData(0)]
    public void 非路径不存在的Win32码_判定为false(int win32)
    {
        Assert.False(LeaseFileErrors.IsPathNotFound(new IOException("别的错误", new FakeWin32Exception(win32))));
    }

    [Fact]
    public void 认不出错误码_IsPathNotFound也返回false()
    {
        Assert.False(LeaseFileErrors.IsPathNotFound(new IOException("没有码")));
        Assert.False(LeaseFileErrors.IsPathNotFound(null!));
    }

    // ---------------------------------------------------------------- 4. 取码本身

    [Fact]
    public void Win32Error_认不出返回null_认得出走包装()
    {
        Assert.Equal(80, LeaseFileErrors.Win32Error(new IOException("x", new FakeWin32Exception(80))));
        Assert.Equal(183, LeaseFileErrors.Win32Error(new IOException("x", new FakeWin32Exception(183))));
        Assert.Equal(39, LeaseFileErrors.Win32Error(new IOException("x", new FakeWin32Exception(39))));

        Assert.Null(LeaseFileErrors.Win32Error(new IOException("x")));
        Assert.Null(LeaseFileErrors.Win32Error(null));

        // 内层不是 Win32Exception 时也算认不出（不能靠消息文本去猜码）。
        Assert.Null(LeaseFileErrors.Win32Error(new IOException("x", new InvalidOperationException("y"))));
    }

    /// <summary>
    /// 伪造的 <see cref="Win32Exception"/>：只保留 <see cref="Win32Exception.NativeErrorCode"/>，
    /// **把继承来的 HResult 抹成 0**。
    ///
    /// 为什么需要它：<c>new Exception(...) { HResult = … }</c> 设不上 HResult（见类注释）；
    /// 而真实的 <see cref="Win32Exception"/> 会把码写进自己的 HResult 低 16 位、
    /// 再经 0x80004005 形状包装，于是 183 在低 16 位里变成 16567。
    /// 要用「NativeErrorCode 路径」造样件，就必须把 HResult 这条干扰源去掉。
    /// </summary>
    private sealed class FakeWin32Exception : Win32Exception
    {
        public FakeWin32Exception(int nativeErrorCode)
            : base(nativeErrorCode)
        {
            HResult = 0;
        }
    }
}
