using System.ComponentModel;

namespace FileSync.Storage;

/// <summary>
/// 租约文件操作里「这个异常说明什么」的判定层：<b>读错误码，不读事后现场</b>。
///
/// ### 为什么需要它（Card M，实测缺陷）
///
/// <c>FileLeaseProvider.TryCreateExclusive</c> 原来用
/// <c>catch (IOException) when (File.Exists(_leasePath))</c> 判断「是不是撞到已存在」。
/// 这是**事后 stat**：从「异常发生」到「stat 求值」之间，租约文件可能已经被别人移走，
/// 于是 <c>File.Exists</c> 读到 false、filter 不成立、<c>IOException</c> 漏给上层。
///
/// 实测（<c>work-night-exec/REPORT-flake-1700.md</c>）：
/// 接管路径上的漏判率 3.62%，使 <c>并发接管过期租约_恰好一个成功</c> 在全量并行下
/// 7/15 轮变红（47%）。后果不是「测试不好看」，而是**把一次正常的并发竞争
/// 报成了故障**：上层看到 <c>IOException</c>，会当成磁盘/权限问题，
/// 而正确的结论应该是「另一个客户端抢先接管了，本轮可重试」。
///
/// 而 CreateNew 撞已存在时，这个事实**就在异常的 Win32 码里**：
/// .NET 在 <c>FileMode.CreateNew</c> 上实测抛的是
/// <c>HResult &amp; 0xFFFF == 80</c>（<c>ERROR_FILE_EXISTS</c>）。
/// 183（<c>ERROR_ALREADY_EXISTS</c>）在别的 API 上会出现，所以两个都认。
///
/// ### 判定方向必须是「认不出 → false」
///
/// 这不是保守，这是数据安全方向：把「磁盘满 / 权限不足」当成「有人持有」，
/// 会让调用方**静默地什么都不做**（以为别人在跑），故障被吞掉；
/// 反过来把「已存在」当成故障，最坏只是多报一次错、上层重试。
/// 所以未知一律返回 false = 「不是已存在」= 异常继续上抛。
///
/// ### 两条包装路径都要认
///
/// 实测见过两种形状：
/// <list type="bullet">
/// <item><see cref="IOException"/> 自己的 <see cref="Exception.HResult"/> 带码（.NET 的文件 API）；</item>
/// <item>一个通用 <see cref="IOException"/> 把 <see cref="Win32Exception"/> 藏在
/// <see cref="Exception.InnerException"/> 里（经 P/Invoke 包装的第三方路径）。</item>
/// 注意**没有**「通用 IOException 靠自己的 HResult 带码」这回事：它的 HResult 是
/// <c>0x80131620</c>（COR_E_IO），低 16 位是 5664，只看低位会读出假码（详见 Win32Error）。
/// </list>
/// 只看其中一条会在另一种包装上漏判，而漏判的代价正是本类要消灭的那个缺陷。
/// </summary>
public static class LeaseFileErrors
{
    /// <summary>Win32 <c>ERROR_FILE_EXISTS</c>：目标文件已经存在。</summary>
    public const int ErrorFileExists = 80;

    /// <summary>Win32 <c>ERROR_ALREADY_EXISTS</c>：目标对象已经存在。</summary>
    public const int ErrorAlreadyExists = 183;

    /// <summary>Win32 <c>ERROR_FILE_NOT_FOUND</c>：目标文件不存在。</summary>
    public const int ErrorFileNotFound = 2;

    /// <summary>Win32 <c>ERROR_PATH_NOT_FOUND</c>：路径（目录）不存在。</summary>
    public const int ErrorPathNotFound = 3;

    /// <summary>Win32 <c>ERROR_SHARING_VIOLATION</c>：文件被另一个句柄以不兼容的共享模式打开。</summary>
    public const int ErrorSharingViolation = 32;

    /// <summary>Win32 <c>ERROR_LOCK_VIOLATION</c>：文件区域被锁住（部分 SMB 服务端用它表达共享冲突）。</summary>
    public const int ErrorLockViolation = 33;

    /// <summary>
    /// 这个异常是不是「目标已经存在」（<c>ERROR_FILE_EXISTS</c> 80 / <c>ERROR_ALREADY_EXISTS</c> 183）。
    ///
    /// 返回 true = 「不覆盖式创建失败」这件事**是正常的竞争结论**，不是故障。
    /// 返回 false = 认不出 / 确实是别的错误（磁盘满、权限、共享冲突……）→ 调用方**必须继续上抛**。
    /// </summary>
    public static bool IsAlreadyExists(Exception exception) =>
        Win32Error(exception) is ErrorFileExists or ErrorAlreadyExists;

    /// <summary>
    /// 这个异常是不是「路径/文件不存在」（<c>ERROR_FILE_NOT_FOUND</c> 2 / <c>ERROR_PATH_NOT_FOUND</c> 3）。
    ///
    /// 用于把「抢占时文件已经不在」与「别的 IO 故障」分开：前者是竞争结论，后者要上抛。
    /// </summary>
    public static bool IsPathNotFound(Exception exception) =>
        Win32Error(exception) is ErrorFileNotFound or ErrorPathNotFound;

    /// <summary>
    /// 这个异常是不是「文件正被另一个句柄占着」（<c>ERROR_SHARING_VIOLATION</c> 32 /
    /// <c>ERROR_LOCK_VIOLATION</c> 33）。
    ///
    /// 用途与 <see cref="IsAlreadyExists"/> 同一条原则：**只在自己认识这个码的时候**才把异常
    /// 降级成「等一会儿再试」。认不出（磁盘满 39、目录只读 5、路径非法 123……）一律返回 false，
    /// 让异常照原样上抛 —— 把「磁盘满」当成「别人占着，稍后重试」会让故障静默。
    /// </summary>
    public static bool IsSharingViolation(Exception exception) =>
        Win32Error(exception) is ErrorSharingViolation or ErrorLockViolation;

    /// <summary>
    /// 取异常里的 Win32 错误码；认不出返回 <c>null</c>。
    ///
    /// ### 判据顺序（**这个顺序本身就是正确性**，实测踩过两次）
    ///
    /// <list type="number">
    /// <item><see cref="Win32Exception"/>（自身或 <see cref="Exception.InnerException"/>）→ 直接用
    /// <see cref="Win32Exception.NativeErrorCode"/>。它才是那类异常**声明的**码。</item>
    /// <item>否则看 <see cref="Exception.HResult"/> 的低 16 位，**但只接受 FACILITY_WIN32 形状**
    /// （<c>0x8007xxxx</c>）。.NET 文件 API 抛的 IOException 正是这个形状（实测 <c>0x80070050</c> = Win32 80）。</item>
    /// <item>都不是 → <c>null</c>（认不出）。</item>
    /// </list>
    ///
    /// 为什么**不能**无条件取低 16 位：IOException / InvalidDataException 这类运行时的内建好 HRESULT
    /// 是 <c>0x80131620</c>（COR_E_IO），低 16 位是 **5664** —— 一个毫无意义的「码」。
    /// 无条件取低位会把它当成本地码返回，等于在「认不出」的地方**伪造**一个码。
    /// 第一个版本就漏了这条（探针打出来：普通 new IOException() 的 HResult 不是 0，而是 COR_E_IO），
    /// 于是「认不出 → false」这条路表面上成立、实际上从没被走到。
    ///
    /// 同理，顺序也不能反：Win32Exception 的继承 HRESULT 上写的是它**自己的**低 16 位，
    /// 若先按 HResult 取低位，183 会读成 16567、80 会读成 80（碰巧对）。
    /// 先认 Win32Exception 再谈 HResult，两条路就都不会串味。
    /// </summary>
    public static int? Win32Error(Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        // 1) 声明的码优先：Win32Exception 自己，或包在 InnerException 里的那个。
        if (exception is Win32Exception self)
        {
            return self.NativeErrorCode;
        }

        if (exception.InnerException is Win32Exception inner)
        {
            return inner.NativeErrorCode;
        }

        // 2) HResult 直带，但只认 FACILITY_WIN32（0x8007xxxx）：
        //    0x80070050（80）/ 0x800700B7（183）/ 0x80070027（39）都落在这一族；
        //    0x80131620（COR_E_IO，低 16 位 5664）**不是**，必须当成认不出。
        var hresult = exception.HResult;

        if ((hresult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            var low = hresult & 0xFFFF;

            if (low != 0)
            {
                return low;
            }
        }

        return null;
    }
}
