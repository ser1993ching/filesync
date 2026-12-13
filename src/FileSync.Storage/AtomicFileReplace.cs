namespace FileSync.Storage;

/// <summary>
/// 内部状态文件的「原子替换」助手：写临时文件 → 覆盖替换，遇到**瞬时文件锁**时有界重试。
///
/// 为什么需要它：内部状态文件（扫描 checkpoint、扫描索引、同步计划、任务清单、
/// 永久失败台账、快照与 manifest）的发布模式都是「同目录写临时文件 → 校验 → 覆盖替换」。
/// 在 Windows 上，**目标文件只要被另一个句柄以不允许 <c>FILE_SHARE_DELETE</c> 的方式打开**
/// （索引器、IDE、备份代理、杀软都可能是那个持有者），覆盖替换就会立刻失败：
/// <c>File.Move(temp, target, overwrite: true)</c> 抛
/// <c>UnauthorizedAccessException</c>（Win32 5，HRESULT 0x80070005）。
///
/// 而这类持有者通常**只持有几十毫秒**。旧实现一撞上就抛，整轮扫描 / 整个命令直接失败
/// （真实复现：Card B 诊断，WORKLOG §35.5.1）。这不是数据问题，是环境的一下抖动，
/// 值得等一下再试。
///
/// **只给内部状态文件用**——端点与用户数据的替换语义**由端点能力决定**，不能在这里重试：
/// SMB 端点上「原子替换」是不可用能力（实测 Win32 87），正确做法是走降级提交协议
/// （旧版本移入回收区 → 新文件移入正式路径 → 复核，见 <c>CommitProtocol</c>）。
/// 在那里重试等于把「这个端点不支持原子替换」这个**能力结论**糊成一个瞬时错误，
/// 也可能让用户以为替换成功了。端点层的语义边界不动（见 <c>WindowsFileSystemEndpoint</c>）。
///
/// 预算**有界**：最多 <see cref="MaxAttempts"/> 次尝试，退避 <see cref="BackoffMilliseconds"/>，
/// 总等待 ≤ <see cref="TotalBudgetMilliseconds"/> ms。**不许无界重试、不许无限退避**：
/// 等不到就是等不到，必须尽快把结论抛给上层。
/// </summary>
public static class AtomicFileReplace
{
    /// <summary>最大尝试次数（含第一次）。</summary>
    public const int MaxAttempts = 6;

    /// <summary>
    /// 重试退避序列（毫秒）。第 1 次失败后等 10 ms，之后 20/40/80/160 ms，
    /// 合计 310 ms（≤ 400 ms 预算）。
    /// </summary>
    public static readonly IReadOnlyList<int> BackoffMilliseconds = [10, 20, 40, 80, 160];

    /// <summary>总等待预算（毫秒）。</summary>
    public static int TotalBudgetMilliseconds
    {
        get
        {
            var total = 0;
            foreach (var delay in BackoffMilliseconds)
            {
                total += delay;
            }

            return total;
        }
    }

    /// <summary>
    /// 这个异常是不是「目标文件被短暂占用」这类**瞬时**故障。
    ///
    /// 只认两类：
    /// <list type="bullet">
    /// <item><see cref="UnauthorizedAccessException"/>：Windows 覆盖替换被占用目标时抛的就是它
    /// （Win32 5 / 0x80070005）；</item>
    /// <item>带同样错误码的 <see cref="IOException"/>：Win32 5（ERROR_ACCESS_DENIED）、
    /// 32（ERROR_SHARING_VIOLATION）、33（ERROR_LOCK_VIOLATION）。</item>
    /// </list>
    /// 其它失败（磁盘满、路径非法、权限配置错误）**不是**瞬时的，重试只会掩盖真因。
    /// </summary>
    public static bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            UnauthorizedAccessException => true,
            IOException io => Win32Error(io) is 5 or 32 or 33,
            _ => false,
        };
    }

    /// <summary>
    /// 原子替换（同步版）。只在瞬时故障上有界重试，耗尽后抛 <see cref="AtomicFileReplaceException"/>。
    ///
    /// 同步版本会阻塞调用线程（≤ <see cref="TotalBudgetMilliseconds"/> ms）。
    /// 异步调用方请用 <see cref="MoveAsync"/>。
    /// </summary>
    /// <param name="sourcePath">临时文件路径（替换成功后它已不在原处）。</param>
    /// <param name="destinationPath">目标文件路径。</param>
    /// <param name="overwrite">目标已存在时是否覆盖。</param>
    /// <param name="ct">取消令牌。</param>
    public static void Move(
        string sourcePath,
        string destinationPath,
        bool overwrite = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);

        var attempts = 0;
        var started = Environment.TickCount64;

        while (true)
        {
            attempts++;

            try
            {
                File.Move(sourcePath, destinationPath, overwrite);
                return;
            }
            catch (Exception ex) when (IsTransient(ex) && attempts < MaxAttempts)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(BackoffMilliseconds[Math.Min(attempts - 1, BackoffMilliseconds.Count - 1)]);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                throw new AtomicFileReplaceException(
                    destinationPath,
                    attempts,
                    Environment.TickCount64 - started,
                    ex);
            }
        }
    }

    /// <summary>
    /// 原子替换（异步版）。语义与 <see cref="Move"/> 相同，但等待不占线程。
    /// </summary>
    public static async Task MoveAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);

        var attempts = 0;
        var started = Environment.TickCount64;

        while (true)
        {
            attempts++;

            try
            {
                File.Move(sourcePath, destinationPath, overwrite);
                return;
            }
            catch (Exception ex) when (IsTransient(ex) && attempts < MaxAttempts)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(BackoffMilliseconds[Math.Min(attempts - 1, BackoffMilliseconds.Count - 1)], ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                throw new AtomicFileReplaceException(
                    destinationPath,
                    attempts,
                    Environment.TickCount64 - started,
                    ex);
            }
        }
    }

    /// <summary>取异常里的 Win32 错误码（低 16 位）；取不到返回 null。</summary>
    internal static int? Win32Error(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var hresult = exception.HResult;

        return hresult == 0 ? null : hresult & 0xFFFF;
    }
}

/// <summary>
/// 原子替换在预算内**没能**完成：目标文件一直被占用，或替换本身真的失败了。
///
/// 有类型的异常是刻意的：上层要能区分「瞬时锁没等到」（可提示「稍后重试」）与
/// 「真失败」（磁盘满、路径非法……），不能都糊成一句 <c>IOException</c>。
/// 继承自 <see cref="IOException"/> 是为了不改变既有调用方的异常处理分支。
/// </summary>
public sealed class AtomicFileReplaceException : IOException
{
    internal AtomicFileReplaceException(
        string destinationPath,
        int attempts,
        long elapsedMilliseconds,
        Exception innerException)
        : base(
            $"原子替换失败：{destinationPath}（尝试 {attempts} 次、等待 {elapsedMilliseconds} ms 仍被占用"
            + $"；原始错误 {innerException.GetType().Name}，Win32 {AtomicFileReplace.Win32Error(innerException)?.ToString() ?? "未知"}）",
            innerException)
    {
        DestinationPath = destinationPath;
        Attempts = attempts;
        ElapsedMilliseconds = elapsedMilliseconds;
        Win32Error = AtomicFileReplace.Win32Error(innerException);
    }

    /// <summary>没能替换的目标路径。</summary>
    public string DestinationPath { get; }

    /// <summary>实际尝试次数。</summary>
    public int Attempts { get; }

    /// <summary>总共等待了多久（毫秒）。</summary>
    public long ElapsedMilliseconds { get; }

    /// <summary>原始 Win32 错误码（取不到为 null）。</summary>
    public int? Win32Error { get; }
}
