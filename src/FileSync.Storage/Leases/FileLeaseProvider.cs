using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileSync.Abstractions.Leases;

namespace FileSync.Storage.Leases;

/// <summary>
/// 任务租约的**文件实现**（v3 NAS 适配层 §8 第一版）。
///
/// 这是跨客户端互斥的第一个可用实现：把租约写成 <c>lease.json</c>，
/// 用文件系统的「不覆盖式创建」取得互斥，用「原子替换」续租与接管。
/// 本卡**不接进同步引擎**（接线是第二刀）：先让契约有一个能被反复验证的实现，
/// 再接进 Engine 才不会「接口和实现一起改、两边都不确定对不对」。
///
/// ### 为什么构造时收的是「租约文件的绝对路径」而不是 stateRoot
///
/// 任务数据目录可能是**分端点**的（<c>--state-root-a</c> / <c>--state-root-b</c>，
/// 见 WORKLOG §34：NAS 侧回收区必须落在同一共享内）。如果这里自己拼
/// <c>&lt;stateRoot&gt;/lease.json</c>，就会与「哪一份 stateRoot」这个决定纠缠在一起 ——
/// 那是 Host/Engine 的职责。这里只认一个路径。
///
/// ### 时钟
///
/// 到期判定一律走注入的 <see cref="TimeProvider"/>（默认 <see cref="TimeProvider.System"/>）。
/// **生产代码里没有一处 <c>Thread.Sleep</c> / <c>Task.Delay</c> 用于「等过期」**：
/// 过期是时间的函数，测试注入时钟就能穷举，睡 5 分钟既慢又不可靠。
///
/// ### 这个实现对文件系统提出了什么要求（**真机验收尚未做，务必读这段**）
///
/// <list type="number">
/// <item><b>CREATE_NEW 必须是原子的</b>。这是整个互斥的唯一基石：
/// 两个客户端同时创建，必须有且只有一个成功（另一个拿到 <c>ERROR_FILE_EXISTS</c>）。
/// NTFS 上是这样；SMB 上**依赖服务端实现**，本项目尚未在真实 NAS 上验证。
/// 如果某服务端把 CREATE_NEW 退化成「先查存在再创建」，两个客户端就可能都成功 ——
/// 那时多客户端模式**必须关闭**（按规范：「不支持可靠锁文件语义 → 强制单客户端并告知」）。</item>
/// <item><b>覆盖替换（rename/move）必须是原子的</b>。续租与接管用它。
/// 已知 SMB 上「原子替换」是**不可用能力**（实测 Win32 87，见 <c>CommitProtocol</c> 与
/// <c>AtomicFileReplace</c> 的注释）。本实现在替换不可用时**不会**退化成「删除再写」——
/// 那会让租约文件出现「不存在」的瞬间，另一个客户端正好此刻 CREATE_NEW 成功，
/// 于是两个持有者。所以替换失败就**明确失败**（返回 false / 抛），绝不降级。</item>
/// <item><b>文件时间戳不参与判定</b>：过期与否只看文件里写明的 <c>ExpiresAtUtc</c>，
/// 不看 mtime —— mtime 精度在 SMB 上会被截断，而且会被复制/快照改写。</item>
/// </list>
///
/// ### 接管为什么需要一把锁（2026-12-14 实测：没有锁就会双持有）
///
/// 「二次确认 + 抢占」在文件系统上做不到一步原子。没有锁时有这样一条交织（已复现）：
/// <list type="number">
/// <item>C 读到「已过期的种子租约」，被调度走；</item>
/// <item>A 完整跑完接管，写下**仍然有效**的新租约；</item>
/// <item>C 醒来执行「抢占改名」——把 <b>A 的有效租约</b>搬走（改名不校验内容）；</item>
/// <item>C 事后校验发现 LeaseId 不符 → 判为「可重试」→ 重试第一步 <c>CREATE_NEW</c>
/// 成功（<c>lease.json</c> 刚被自己搬空）→ C 也拿到了租约。</item>
/// </list>
/// 于是 A 与 C **同时持有**。根因是被打破的假设：「<c>CREATE_NEW</c> 成功 = 独占」只在
/// 「没有人持有」时成立，而上面的第 3 步能凭空把别人的有效租约搬走。
///
/// 因此所有**会变更租约文件**的操作（获取/续租/释放）都在
/// <c>lease.json.lock</c> 的独占文件锁（<see cref="FileShare.None"/>）里做，
/// 把「重读 → 确认过期 → 搬走 → 建新」串成一个临界区。锁文件本身**不删**：
/// 删锁文件与拿锁之间有窗口，留着它只是一次 open。
/// 锁的态度是「有界等待」：拿不到就报「本轮未获得」而不是无限等。
/// 这里只来了「同实现客户端之间」的串行化；绕过锁的旧版本/外部工具仍可能搬走有效租约，
/// 所以接管路径还保了一条底线（见 <c>TryTakeOverAsync</c> 的校验失败分支）。
///
/// 上述第 1、2 条**都还没有真机结论**，它们决定了这个实现在 NAS 上究竟能不能用。
/// 在真机验收之前，它的可信范围是「本机 NTFS」；接进引擎时必须让用户看到这个边界。
/// </summary>
public sealed class FileLeaseProvider : ILeaseProvider
{
    /// <summary>
    /// 租约文件格式版本。读到的版本不认识时**当作读不懂**处理（不接管、不覆盖）。
    /// </summary>
    public const int FormatVersion = 1;

    /// <summary>
    /// 时钟容差默认值（5 分钟）。
    ///
    /// 为什么需要它：两台机器的时钟不会完全一致，且 SMB 上的时间可能被截断到秒/两秒。
    /// 没有容差时，一个**只是看起来过期**的租约会被另一方立刻接管 ——
    /// 而原持有者其实还在工作，这就是双写。宁可多等 5 分钟，也不要抢一个可能还活着的租约。
    /// </summary>
    public static readonly TimeSpan DefaultSkewTolerance = TimeSpan.FromMinutes(5);

    /// <summary>锁文件后缀：<c>lease.json</c> → <c>lease.json.lock</c>。</summary>
    public const string LockFileSuffix = ".lock";

    /// <summary>
    /// 拿租约锁的默认等待预算（2 s）。
    ///
    /// 临界区只包含「读一个小文件 + 一次改名 + 一次创建」，正常情况是亚毫秒级。
    /// 但**机器重载时线程会被饿着**：实测 12 个测试进程并发 + 同盘 IO 抖动下，
    /// 500 ms 预算会把四个竞争者全部等到超时，结果是「全输」—— 而「大多数时候拿不到租约」
    /// 接进引擎就是「大多数时候不同步」（同一类可用性缺陷，只是方向反过来）。
    /// 所以按「宁可多等一会儿」取值：2 s 对一次同步轮次是可接受的代价，
    /// 而拿不到锁本身仍然是**有界**的，不会把同步卡死在这上面。
    /// </summary>
    public static readonly TimeSpan DefaultLockWaitBudget = TimeSpan.FromSeconds(2);

    /// <summary>拿锁失败后的重试间隔（毫秒）。总次数由预算决定，不是固定次数。</summary>
    private const int LockRetryDelayMilliseconds = 2;

    /// <summary>
    /// 进程实例标识：**每次进程启动生成一次**，所有租约共用。
    ///
    /// 为什么不每个租约换一个：进程重启后要能看出「持有者已经换了进程」。
    /// 每个租约一个新 GUID 的话，「同一进程的第 N 个租约」和「重启后的第一个租约」
    /// 在数据上完全无法区分，失活判定就失去依据。
    /// </summary>
    private static readonly string ProcessInstance =
        Guid.NewGuid().ToString("N");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(), new LeaseIdJsonConverter() },
    };

    private readonly string _leasePath;
    private readonly string _lockPath;
    private readonly TimeSpan _skewTolerance;
    private readonly TimeSpan _lockWaitBudget;
    private readonly TimeProvider _time;

    /// <summary>
    /// 构造租约提供方。
    /// </summary>
    /// <param name="leasePath">租约文件的绝对路径（<c>&lt;stateRoot&gt;/lease.json</c>，由调用方决定）。</param>
    /// <param name="time">时钟（测试注入；默认系统时钟）。</param>
    /// <param name="skewTolerance">时钟容差；默认 5 分钟。传 null 用默认值。</param>
    /// <param name="lockWaitBudget">拿租约锁的等待预算；默认 500 ms。传 null 用默认值。</param>
    public FileLeaseProvider(
        string leasePath,
        TimeProvider? time = null,
        TimeSpan? skewTolerance = null,
        TimeSpan? lockWaitBudget = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(leasePath);

        if (!Path.IsPathRooted(leasePath))
        {
            throw new ArgumentException($"租约文件路径必须是绝对路径：{leasePath}", nameof(leasePath));
        }

        var tolerance = skewTolerance ?? DefaultSkewTolerance;

        if (tolerance < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(skewTolerance),
                tolerance,
                "时钟容差不能为负：负容差会让「还没过期的租约」被判成过期，直接破坏互斥。");
        }

        var lockBudget = lockWaitBudget ?? DefaultLockWaitBudget;

        if (lockBudget < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lockWaitBudget),
                lockBudget,
                "拿锁预算不能为负。");
        }

        _leasePath = Path.GetFullPath(leasePath);
        _lockPath = _leasePath + LockFileSuffix;
        _time = time ?? TimeProvider.System;
        _skewTolerance = tolerance;
        _lockWaitBudget = lockBudget;
    }

    /// <summary>本机持有者标识（机器 + 用户）。</summary>
    public static string OwnerId =>
        Environment.MachineName + "\\" + Environment.UserName;

    /// <summary>本进程实例标识（每次进程启动一个）。</summary>
    public static string ProcessInstanceId => ProcessInstance;

    /// <summary>租约文件路径。</summary>
    public string LeasePath => _leasePath;

    /// <summary>租约锁文件路径（<see cref="LockFileSuffix"/>）。</summary>
    public string LockPath => _lockPath;

    /// <summary>生效的拿锁等待预算。</summary>
    public TimeSpan LockWaitBudget => _lockWaitBudget;

    /// <summary>生效的时钟容差。</summary>
    public TimeSpan SkewTolerance => _skewTolerance;

    /// <inheritdoc />
    public async ValueTask<LeaseAcquireResult> TryAcquireAsync(
        string taskId,
        TimeSpan duration,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);

        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration),
                duration,
                "租约时长必须大于 0：一个 0 时长的租约一创建就过期，等于没有互斥。");
        }

        ct.ThrowIfCancellationRequested();

        // 整个「创建 / 读 / 接管」都在租约锁里做（见类注释「接管为什么需要一把锁」）。
        // 拿不到锁就报「本轮未获得」——**不无限等**，也不不拿锁就插手。
        using var leaseLock = TryEnterLeaseLock();

        if (leaseLock is null)
        {
            return new LeaseAcquireResult
            {
                Acquired = false,
                Reason =
                    $"本轮未获得租约：另一个客户端正在变更租约文件（锁 {_lockPath}），"
                    + $"等待 {_lockWaitBudget.TotalMilliseconds:0} ms 未拿到。稍后重试即可。",
            };
        }

        // 有界重试：
        //
        // 「接管」在文件系统上做不到无等待的 CAS（见 TryTakeOverAsync 的注释），
        // 并发接管时**可能所有竞争者都输**：抢到旧文件的那个人可能在校验/写入前
        // 被另一个竞争者把文件又拿走了。这种情况不是错误，而是「这一轮运气不好」，
        // 重新走一遍完整判定就能得出正确结论（赢家写的新租约此时已经可读 → 正常拒绝）。
        //
        // 为什么必须重试而不是直接把 false 报出去：不重试时实测「全输」很常见
        // （探针里 6 次跑出 4 次）。一个「大多数时候都拿不到租约」的实现，
        // 接进引擎后就是「大多数时候都不同步」。
        //
        // 上限 4 次：竞态只在毫秒级窗口内存在，4 次已经足够把概率压到可忽略；
        // 再失败说明现场不是瞬时竞争（文件被长期占着、SMB 不可用），
        // 那时应该把结论报给上层而不是在底层空转。
        const int MaxAttempts = 4;

        LeaseAcquireResult? last = null;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var now = _time.GetUtcNow();

            // 第一步：不覆盖式创建。这是唯一有原子性承诺的路径（见类注释第 1 条）。
            var fresh = CreateLease(taskId, now, duration);

            if (TryCreateExclusive(fresh))
            {
                return new LeaseAcquireResult { Acquired = true, Lease = fresh };
            }

            // 文件已存在 —— 读出来看看是谁的。读不懂就**停在这里**（见 ReadOutcome 注释）。
            var read = Read();

            if (read.Outcome != LeaseReadOutcome.Ok || read.Lease is null)
            {
                return Rejected(
                    read.Reason
                    ?? $"租约文件存在但读不懂（{_leasePath}）：可能存在另一个客户端正在写入。"
                    + "为安全起见本轮不接管，稍后重试。");
            }

            var existing = read.Lease;

            // 未过期（含容差内的临界）→ 拒绝，并告诉用户是谁占着。
            // 这是**确定性结论**，一票否决：不再重试。
            if (!IsExpired(existing, now))
            {
                return new LeaseAcquireResult
                {
                    Acquired = false,
                    ExistingLease = existing,
                    Reason =
                        $"任务已被占用：持有者 {existing.OwnerId}（进程 {existing.ProcessInstanceId}），"
                        + $"租约 {existing.LeaseId.Value}，"
                        + $"到期 {existing.ExpiresAtUtc:yyyy-MM-dd HH:mm:ss}Z"
                        + $"（当前 {now:yyyy-MM-dd HH:mm:ss}Z，容差 {(int)_skewTolerance.TotalMinutes} 分钟）。",
                };
            }

            // 已过期 → 二次确认后接管。
            var takeover = await TryTakeOverAsync(taskId, existing, now, duration, ct).ConfigureAwait(false);

            if (takeover.Acquired)
            {
                return takeover.Result;
            }

            // 只有「并发竞争」类的失败值得重试；其余（已被续租等）直接上报。
            if (!takeover.Retryable)
            {
                return takeover.Result;
            }

            last = takeover.Result;
        }

        return last!;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryRenewAsync(LeaseId leaseId, TimeSpan duration, CancellationToken ct)
    {
        if (leaseId.IsEmpty)
        {
            throw new ArgumentException("LeaseId 不能为空。", nameof(leaseId));
        }

        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration),
                duration,
                "租约时长必须大于 0。");
        }

        ct.ThrowIfCancellationRequested();

        // 续租也要在锁里：它与接管的「二次确认 → 搬走 → 建新」会互相干扰。
        // 拿不到锁就返回 false（**安全方向**：调用方据此停止破坏性操作、下个心跳再试），
        // 而**不能**不拿锁就改文件，也不能假装续租成功。
        using var leaseLock = TryEnterLeaseLock();

        if (leaseLock is null)
        {
            return ValueTask.FromResult(false);
        }

        var read = Read();

        // 读不懂就不能续：续租要「保留原内容、只改到期时间」，读不懂就无从保留。
        if (read.Outcome != LeaseReadOutcome.Ok || read.Lease is null)
        {
            return ValueTask.FromResult(false);
        }

        var current = read.Lease;

        // LeaseId 不匹配 → 这不是我的租约（可能已被接管）。**绝不改动文件**。
        if (!Matches(current.LeaseId, leaseId))
        {
            return ValueTask.FromResult(false);
        }

        var now = _time.GetUtcNow();

        // 已经过期 → 续不回来。让调用方重新走 Acquire（接管要二次确认，续租不走那条路）。
        if (IsExpired(current, now))
        {
            return ValueTask.FromResult(false);
        }

        // 只改 ExpiresAtUtc：TaskId / LeaseId / OwnerId / ProcessInstanceId / AcquiredAtUtc 原样保留。
        // 重写一遍这些字段（而不是「读出对象改一个字段再序列化」）会让格式漂移无可避免，
        // 因此这里走「同一份对象 with 表达式」。
        var renewed = current with { ExpiresAtUtc = now + duration };

        var written = TryReplace(renewed);

        return ValueTask.FromResult(written);
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(LeaseId leaseId, CancellationToken ct)
    {
        if (leaseId.IsEmpty)
        {
            throw new ArgumentException("LeaseId 不能为空。", nameof(leaseId));
        }

        ct.ThrowIfCancellationRequested();

        // 释放也在锁里：「读 → 复核 → 删」与接管的「重读 → 搬走 → 建新」必须互斥，
        // 否则可能删掉别人刚接管写入的新租约（那是「新持有者失去互斥」）。
        // 拿不到锁就不删（租约到期后自然失效，比错删安全）。
        using var leaseLock = TryEnterLeaseLock();

        if (leaseLock is null)
        {
            return ValueTask.CompletedTask;
        }

        var read = Read();

        // 读不懂 / 不存在 → 没有可释放的东西。
        // 读不懂时**不删**：删掉一个读不懂的文件可能删的是别人正在写的租约。
        if (read.Outcome != LeaseReadOutcome.Ok || read.Lease is null)
        {
            return ValueTask.CompletedTask;
        }

        if (!Matches(read.Lease.LeaseId, leaseId))
        {
            // 不是我的租约 → 不删。规范原话：「释放租约时仅允许删除 LeaseId 匹配的文件」。
            return ValueTask.CompletedTask;
        }

        // 删除前**复核一次**：读到这里与真正删除之间有一个窄窗口，
        // 期间别的客户端可能正好接管（它看到过期 → 二次确认 → 替换）。
        //
        // 为什么这个窗口可以接受：
        // <list type="bullet">
        // <item>接管本身要「二次确认」，它读到的 LeaseId 必须还是旧的那个才动手；
        // 我删除时若它已经写入新租约，我复核会读到**不匹配**于是不删；</item>
        // <item>最坏情况是「我删掉了一个刚刚被接管的租约文件」——后果是**新持有者失去互斥**，
        // 而不是「两方都认为自己持有」。前者会在下一次 Renew 失败时被发现（Renew 返回 false），
        // 持有者据此停止破坏性操作；后者才是我真正要防的。</item>
        // <item>要彻底关闭这个窗口需要「按内容比对删除」的原子原语，文件系统没有。
        // 想做到只能在租约协议上层加两阶段确认 —— 那是第二刀与真机验收之后的事。</item>
        // </list>
        var recheck = Read();

        if (recheck.Outcome != LeaseReadOutcome.Ok
            || recheck.Lease is null
            || !Matches(recheck.Lease.LeaseId, leaseId))
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            File.Delete(_leasePath);
        }
        catch (FileNotFoundException)
        {
            // 已经是「不存在」—— 目标状态达成。
        }
        catch (DirectoryNotFoundException)
        {
            // 同上。
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<TaskLease?> QueryAsync(string taskId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        ct.ThrowIfCancellationRequested();

        var read = Read();

        return read.Outcome switch
        {
            LeaseReadOutcome.Ok => ValueTask.FromResult(read.Lease),

            // 不存在 = 没有租约。这是合法的「无人持有」，不是错误。
            LeaseReadOutcome.NotFound => ValueTask.FromResult<TaskLease?>(null),

            // 读不懂 → 明确抛出。Query 是诊断入口，静默返回 null 会让
            // 「租约文件损坏」这件事被当成「没人持有」，进而被误判成可以安全接管。
            _ => throw new InvalidDataException(
                read.Reason ?? $"租约文件无法解析：{_leasePath}"),
        };
    }

    /// <summary>
    /// 二次确认后接管过期租约。
    ///
    /// 流程（每一步为什么不能省）：
    /// <list type="number">
    /// <item>重读一次，确认 <c>LeaseId</c> 仍是刚才那个过期租约 ——
    /// 如果变了，说明别人已经接管/释放，我立刻放弃；</item>
    /// <item><b>抢占</b>：把 <c>lease.json</c> 原子重命名到一个唯一名字（<c>.claim.&lt;guid&gt;</c>）；</item>
    /// <item>验证抢到的就是刚才看到的那份租约（不能抢到别的东西），然后 CreateNew 写新租约。</item>
    /// </list>
    ///
    /// ### 为什么必须「重命名抢占」，而不能直接覆盖
    ///
    /// 最初这版写的是「二次确认 + <c>File.Move(tmp, lease.json, overwrite: true)</c>」，
    /// 注释里声称「最多一个赢」。**实际测出来是四个全赢** ——
    /// 覆盖替换是无条件的：四个并发者依次把文件改成自己的，每个人都读回自己的 LeaseId，
    /// 于是都认为自己持有。互斥直接崩掉。
    ///
    /// 修正的关键：同一时刻**同一个源文件只能被成功重命名一次**（文件系统对 rename 的原子性）。
    /// 所以把「接管」拆成「先抢走旧文件，再建新文件」：
    /// <list type="bullet">
    /// <item>只有一个竞争者能成功把 <c>lease.json</c> 重命名成自己的 claim 名，其余都拿到
    /// <see cref="FileNotFoundException"/>；</item>
    /// <item>抢到的人先校验 claim 文件里的 LeaseId 是否就是它二次确认时看到的那个
    /// （防「抢到的是别人刚放下的新租约」），再 <c>CreateNew</c> 写新租约；</item>
    /// <item>抢不到的人直接放弃（返回带原因的 false）。</item>
    /// </list>
    ///
    /// 剩下一个很窄的窗口：抢到的人已经把旧文件移走、还没写新的，此时另一个客户端的
    /// <c>CreateNew</c> 可能成功。那个客户端拿到的是全新租约（它并不知道有人正持有）——
    /// 但抢到的人接下来 <c>CreateNew</c> 会**失败**（文件已存在），于是它报未获得。
    /// 所以仍然**最多一个赢**，代价是「可能都输」。
    ///
    /// 因此用例 7 断言的是「≤ 1」而不是「== 1」。
    /// </summary>
    private async ValueTask<TakeoverOutcome> TryTakeOverAsync(
        string taskId,
        TaskLease observed,
        DateTimeOffset now,
        TimeSpan duration,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var recheck = Read();

        // 二次确认失败：文件消失或换人了 → 放弃接管（不是错误，是别人先动了）。
        // 可重试：重走一轮判定就能得到确定性结论（新持有者写的租约此时已可读）。
        if (recheck.Outcome != LeaseReadOutcome.Ok || recheck.Lease is null)
        {
            return TakeoverOutcome.Lost(
                Rejected($"接管前的二次确认失败：租约文件已不可读（可能被释放或正在被写入），本轮不接管。"),
                retryable: true);
        }

        if (!Matches(recheck.Lease.LeaseId, observed.LeaseId))
        {
            return TakeoverOutcome.Lost(
                new LeaseAcquireResult
                {
                    Acquired = false,
                    ExistingLease = recheck.Lease,
                    Reason =
                        $"接管前的二次确认发现租约已被他人更换（原 {observed.LeaseId}，现 {recheck.Lease.LeaseId}）："
                        + "本轮不接管，避免两方同时认为自己持有。",
                },
                retryable: true);
        }

        // 二次确认时该租约必须仍然「过期」。若它在这期间被原持有者续租了，
        // 就**不能再接管** —— 这是很多人会漏的一步：只确认 LeaseId 没变是不够的。
        // 不可重试：这是确定性结论（持有者活着）。
        if (!IsExpired(recheck.Lease, now))
        {
            return TakeoverOutcome.Lost(
                new LeaseAcquireResult
                {
                    Acquired = false,
                    ExistingLease = recheck.Lease,
                    Reason =
                        $"接管前的二次确认发现租约已被续租（到期 {recheck.Lease.ExpiresAtUtc:yyyy-MM-dd HH:mm:ss}Z）："
                        + "原持有者仍活着，本轮不接管。",
                },
                retryable: false);
        }

        // ---- 抢占：把旧租约文件原子地「拿走」。----
        var claimPath = _leasePath + ".claim." + Guid.NewGuid().ToString("N") + ".json";

        try
        {
            // overwrite: false 且目标是一个全新的 GUID 名 —— 这次 move 的实质是
            // 「把 lease.json 从原位置移走」，而同一个源文件只能被成功移走一次。
            File.Move(_leasePath, claimPath, overwrite: false);
        }
        catch (FileNotFoundException)
        {
            return TakeoverOutcome.Lost(
                Rejected("接管抢占失败：租约文件已不在了（可能被释放或被其他客户端先抢走），本轮不接管。"),
                retryable: true);
        }
        catch (DirectoryNotFoundException)
        {
            return TakeoverOutcome.Lost(
                Rejected("接管抢占失败：租约文件所在目录已不存在，本轮不接管。"),
                retryable: true);
        }
        catch (IOException ex) when (LeaseFileErrors.IsPathNotFound(ex))
        {
            // 竞态里 File.Move 的源文件被移走，有时不是 FileNotFoundException 而是带
            // ERROR_FILE_NOT_FOUND(2) / ERROR_PATH_NOT_FOUND(3) 的 IOException。
            // 与上面的 FileNotFoundException 同语义：别人先动了，本轮不接管。
            // 判据同样是**错误码**而不是事后 stat（Card M）。
            return TakeoverOutcome.Lost(
                Rejected("接管抢占失败：租约文件已不在了（可能被释放或被其他客户端先抢走），本轮不接管。"),
                retryable: true);
        }
        catch (IOException)
        {
            // 文件被另一个句柄占着（Windows 上同一源文件的并发 rename 会抛共享冲突）/ SMB 上 rename 不可用。
            // 都不能退化成「删除再写」。
            // 可重试：并发 rename 冲突是毫秒级的，重走一轮判定即可（大概率拿到赢家写的租约 → 正常拒绝）。
            return TakeoverOutcome.Lost(
                Rejected(
                    $"接管抢占失败：无法原子重命名租约文件（{_leasePath}）。"
                    + "不允许退化成「删除再写」：那会让租约出现不存在的瞬间，"
                    + "另一个客户端可能正好在此刻创建成功，于是出现两个持有者。"),
                retryable: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Windows 上并发 rename 同一个源文件时这里会抛 UnauthorizedAccessException
            // （ACCESS_DENIED，不是共享冲突的 IOException，而且它不是 IOException 的子类）。
            // 实测出来的：只抓 IOException 时并发用例会随机红。
            // 与上面的 IOException 同语义：不降级、可重试。
            return TakeoverOutcome.Lost(
                Rejected(
                    $"接管抢占失败：重命名租约文件被拒绝（{_leasePath}）。"
                    + "常见原因是并发抢占。不允许退化成「删除再写」（会打开两个持有者的窗口）。"),
                retryable: true);
        }

        try
        {
            // 校验抢到的确实是「二次确认时看到的那份」。
            // 为什么还要验：抢占成功只保证「我拿到了某个 lease.json」，
            // 不保证它是过期的那个（极端情况下可能是在我们两次读之间被换上的新租约）。
            var claimed = Read(claimPath);

            if (claimed.Outcome != LeaseReadOutcome.Ok
                || claimed.Lease is null
                || !Matches(claimed.Lease.LeaseId, observed.LeaseId))
            {
                // 抢到的东西**不是**二次确认时看到的那份 —— 只可能是绕过锁的写入者
                // （旧版本客户端 / 外部工具）在这两步之间换上了新租约。
                //
                // 两个必须：
                //   1. **尽力放回去**：我们搬走的那份可能是一个**仍然有效**的租约，
                //      不放回去，它的持有者就是「以为自己持有、而文件已经没了」，
                //      下一个客户端的 CREATE_NEW 就会成功 —— 又是双持有。
                //      只在目标位置仍然空着时放回（overwrite: false），不覆盖任何东西。
                //   2. **不许重试**：重试的第一步就是盲 CREATE_NEW，而此刻 lease.json
                //      刚被自己搬空 —— 那正是 2026-12-14 复现出「两个成功」的最后一步。
                RestoreClaimedFile(claimPath);

                return TakeoverOutcome.Lost(
                    Rejected(
                        "接管抢占校验失败：抢到的租约文件内容与二次确认时看到的不一致"
                        + "（可能有绕过锁的客户端在写入）。已尽力把抢到的文件放回原位，本轮不接管、不重试。"),
                    retryable: false);
            }

            var fresh = CreateLease(taskId, now, duration);

            // 用 CreateNew 而不是覆盖：如果在我们抢占之后有别的客户端已经建了新租约，
            // 这里必须**失败**（否则又变成并发覆盖）。
            //
            // 「失败」= TryCreateExclusive 返回 false（错误码 80/183），**不是抛异常**：
            // IOException 冒出去会让上层把一次正常的并发竞争当成磁盘/权限故障。
            if (!TryCreateExclusive(fresh))
            {
                return TakeoverOutcome.Lost(
                    Rejected("接管写入失败：抢占后租约文件已存在（另一个客户端抢先接管了），本轮不接管。"),
                    retryable: true);
            }

            return TakeoverOutcome.Won(new LeaseAcquireResult { Acquired = true, Lease = fresh });
        }
        finally
        {
            // 抢到的旧租约文件用完就删。删不掉不影响互斥（文件名带 GUID，
            // 不会被误当成 lease.json），留给后续的孤儿临时文件清理。
            TryDeleteTemporary(claimPath);
        }
    }

    /// <summary>
    /// 进入「租约变更」临界区：独占打开 <c>lease.json.lock</c>（<see cref="FileShare.None"/>）。
    ///
    /// 返回 <c>null</c> = 在预算内没拿到（另一个客户端正在临界区里）。
    /// 其它 IO 故障（磁盘满 39、目录只读 5、父级是普通文件 183、路径非法 123……）
    /// **一律原样上抛**：把「磁盘满」当成「别人占着，等会儿再试」会让故障静默，
    /// 所以只对 <see cref="LeaseFileErrors.IsSharingViolation"/>（32/33）重试。
    ///
    /// 为什么用文件锁而不是「锁文件存在即被占用」：后者需要「创建即占用 + 用完删除」，
    /// 而删除与创建之间有窗口，崩溃还会留下一个永久死锁的锁文件。
    /// 共享模式的锁由文件系统/重定向器持有，句柄关闭（包括进程被杀）就自动释放。
    ///
    /// 为什么可以 <c>Thread.Sleep</c>：这里等的是**毫秒级的锁**，不是等租约过期 ——
    /// 后者一律走注入时钟（类注释「时钟」一节）。
    /// </summary>
    private FileStream? TryEnterLeaseLock()
    {
        EnsureDirectory();

        var started = Stopwatch.GetTimestamp();

        while (true)
        {
            try
            {
                return new FileStream(
                    _lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (Exception ex) when (LeaseFileErrors.IsSharingViolation(ex))
            {
                // 锁在别人手里 —— 只有这种原因值得等。
            }

            if (Stopwatch.GetElapsedTime(started) >= _lockWaitBudget)
            {
                return null;
            }

            Thread.Sleep(LockRetryDelayMilliseconds);
        }
    }

    /// <summary>
    /// 把「抢错的文件」尽力放回 <c>lease.json</c>（只在目标位置仍然空着时）。
    ///
    /// 失败不抛也不重试：这是**尽力而为的补救**。真正的保证来自租约锁（同实现客户端之间
    /// 的串行化）；放不回去时，那份租约的持有者会在下一次续租时发现文件不在
    /// （<c>TryRenewAsync</c> 返回 false），从而停止破坏性操作。
    /// </summary>
    private void RestoreClaimedFile(string claimPath)
    {
        try
        {
            if (File.Exists(claimPath) && !File.Exists(_leasePath))
            {
                File.Move(claimPath, _leasePath, overwrite: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 放不回去就留着 claim 文件（带 GUID，不会被误当成 lease.json）。
        }
    }

    /// <summary>判断租约是否已过期（**带时钟容差**）。</summary>
    /// <remarks>
    /// 语义：`ExpiresAtUtc + SkewTolerance &lt; now` 才算过期。
    /// 也就是「刚过到期时间、但还在容差内」仍然**视为被持有** ——
    /// 这是为时钟漂移留的余量，宁可少抢一次，也不抢一个可能还活着的持有者。
    /// </remarks>
    private bool IsExpired(TaskLease lease, DateTimeOffset now) =>
        lease.ExpiresAtUtc + _skewTolerance < now;

    private TaskLease CreateLease(string taskId, DateTimeOffset now, TimeSpan duration) => new()
    {
        TaskId = taskId,
        LeaseId = new LeaseId(Guid.NewGuid().ToString("N")),
        OwnerId = OwnerId,
        ProcessInstanceId = ProcessInstanceId,
        AcquiredAtUtc = now,
        ExpiresAtUtc = now + duration,
        FormatVersion = FormatVersion,
    };

    private static bool Matches(LeaseId left, LeaseId right) =>
        string.Equals(left.Value, right.Value, StringComparison.Ordinal);

    private static LeaseAcquireResult Rejected(string reason) => new()
    {
        Acquired = false,
        Reason = reason,
    };

    /// <summary>
    /// 接管尝试的结果：契约结果 + 「这次失败是不是纯并发竞争」。
    ///
    /// 为什么不把这个标志加进 <see cref="LeaseAcquireResult"/>：那是契约类型
    /// （<c>FileSync.Abstractions</c>），它描述的是**调用方需要知道什么**；
    /// 「要不要重试」是实现内部的决策，扩契约得先报 t34。
    /// </summary>
    private readonly record struct TakeoverOutcome(LeaseAcquireResult Result, bool Retryable)
    {
        public bool Acquired => Result.Acquired;

        public static TakeoverOutcome Won(LeaseAcquireResult result) => new(result, false);

        public static TakeoverOutcome Lost(LeaseAcquireResult result, bool retryable) => new(result, retryable);
    }

    /// <summary>
    /// 不覆盖式创建（<c>FileMode.CreateNew</c>）。
    ///
    /// 返回 false = 文件已存在（**这是正常竞争路径**，不是错误）。
    /// 其它 IO 异常照常抛出：磁盘满、目录不可写这些不能被当成「有人持有」。
    ///
    /// ### 判定依据是错误码，不是事后 stat（Card M）
    ///
    /// 原来是 <c>catch (IOException) when (File.Exists(_leasePath))</c>。那是**事后 stat**：
    /// 从异常发生到 filter 求值之间，文件可能已经被别人移走 —— 接管路径上正是如此
    /// （抢占者先把 <c>lease.json</c> move 走再建新的，另一个竞争者又把它拿走了），
    /// 于是 <c>File.Exists</c> 读到 false、filter 不成立、<c>IOException</c> 漏给上层。
    /// 实测漏判率 3.62%，使并发接管用例 7/15 轮变红（见 <c>work-night-exec/REPORT-flake-1700.md</c>）。
    ///
    /// 「创建失败是因为已存在」这个事实在异常码里（80 / 183），与之后文件还在不在无关。
    /// <see cref="LeaseFileErrors.IsAlreadyExists"/> 认不出时返回 false → 异常继续上抛，
    /// 所以磁盘满 / 权限不足**仍然不会被吞成「有人持有」**。
    /// </summary>
    private bool TryCreateExclusive(TaskLease lease)
    {
        EnsureDirectory();

        try
        {
            using var stream = new FileStream(
                _leasePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);

            WriteJson(stream, lease);
            return true;
        }
        catch (IOException ex) when (LeaseFileErrors.IsAlreadyExists(ex))
        {
            // 80 = ERROR_FILE_EXISTS（.NET 在 CreateNew 上实测报的就是它）/ 183 = ERROR_ALREADY_EXISTS。
            // 这两个码是「有人持有」的**正面证据**，不依赖事后 stat —— 文件此后被移走也不影响结论。
            return false;
        }
    }

    /// <summary>
    /// 原子替换租约文件。返回 false = 替换没能完成（不要降级，见类注释第 2 条）。
    /// </summary>
    private bool TryReplace(TaskLease lease)
    {
        EnsureDirectory();

        // 临时文件名带 GUID：同一目录下可能有多个客户端各自的临时文件，
        // 用固定名（lease.json.tmp）会互相踩。
        var temporary = _leasePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            {
                WriteJson(stream, lease);
            }

            try
            {
                // 同卷内的覆盖替换是原子的。in-place 覆盖（打开 lease.json 写 0 长度再写）**不是**：
                // 中间态会被并发读者看到半个 JSON，从而被判成「读不懂」而放弃接管。
                AtomicFileReplace.Move(temporary, _leasePath, overwrite: true);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            TryDeleteTemporary(temporary);
        }
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件删不掉不影响正确性：它们都带 GUID，不会被误当成租约文件。
            // 清理留给后续的孤儿临时文件清理（TemporaryFileCleaner）。
        }
    }

    private static void WriteJson(FileStream stream, TaskLease lease)
    {
        JsonSerializer.Serialize(stream, lease, JsonOptions);

        // 写到磁盘而不是只到 OS 缓存：租约是互斥的唯一依据，
        // 「写了一半就断电」在重开机后会变成一个读不懂的文件（安全），
        // 但「写进缓存还报成功」然后进程崩了，会让持有者以为自己拿到了租约。
        stream.Flush(flushToDisk: true);
    }

    private void EnsureDirectory()
    {
        var directory = Path.GetDirectoryName(_leasePath);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// 读租约文件。
    ///
    /// **绝不因为读不懂就返回「没有租约」**：读不懂可能是别人正在写（写入不是原子的
    /// 那一段），也可能是格式演进。返回「不存在」会让调用方直接接管 —— 那就是双写。
    /// 因此这里把「不存在」与「读不懂」分成两个不同的结论，且都带可读原因。
    ///
    /// 不传参数时读正式的 <c>lease.json</c>；接管抢占后用它校验抢到的 claim 文件（<paramref name="path"/>）。
    /// </summary>
    private LeaseReadResult Read(string? path = null)
    {
        var target = path ?? _leasePath;
        string text;

        try
        {
            text = File.ReadAllText(target);
        }
        catch (FileNotFoundException)
        {
            return LeaseReadResult.NotFound();
        }
        catch (DirectoryNotFoundException)
        {
            return LeaseReadResult.NotFound();
        }
        catch (IOException ex)
        {
            return LeaseReadResult.Corrupt($"租约文件读取失败：{target}（{ex.Message}）");
        }
        catch (UnauthorizedAccessException ex)
        {
            return LeaseReadResult.Corrupt($"租约文件无权读取：{target}（{ex.Message}）");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return LeaseReadResult.Corrupt($"租约文件为空：{target}");
        }

        TaskLease? lease;

        try
        {
            lease = JsonSerializer.Deserialize<TaskLease>(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            return LeaseReadResult.Corrupt($"租约文件不是合法 JSON：{target}（{ex.Message}）");
        }

        if (lease is null)
        {
            return LeaseReadResult.Corrupt($"租约文件内容为空对象：{target}");
        }

        // 逐字段验一遍：JSON 合法但缺字段（手改、被别的工具截断）同样是「读不懂」。
        if (lease.LeaseId.IsEmpty)
        {
            return LeaseReadResult.Corrupt($"租约文件缺少 leaseId：{target}");
        }

        if (string.IsNullOrEmpty(lease.TaskId))
        {
            return LeaseReadResult.Corrupt($"租约文件缺少 taskId：{target}");
        }

        if (string.IsNullOrEmpty(lease.OwnerId))
        {
            return LeaseReadResult.Corrupt($"租约文件缺少 ownerId：{target}");
        }

        if (lease.ExpiresAtUtc == default)
        {
            return LeaseReadResult.Corrupt($"租约文件缺少 expiresAtUtc：{target}");
        }

        // 格式版本不认识 → 同样按读不懂处理。**不猜测**未来字段的含义。
        if (lease.FormatVersion != FormatVersion)
        {
            return LeaseReadResult.Corrupt(
                $"租约文件格式版本不认识：{target}（文件 {lease.FormatVersion}，本程序支持 {FormatVersion}）");
        }

        return LeaseReadResult.Ok(lease);
    }

    /// <summary>读租约文件的三种结论。</summary>
    private enum LeaseReadOutcome
    {
        /// <summary>读到了，且合法。</summary>
        Ok,

        /// <summary>文件不存在（= 无人持有）。</summary>
        NotFound,

        /// <summary>文件存在但读不懂（**不得**当成无人持有）。</summary>
        Corrupt,
    }

    private readonly record struct LeaseReadResult(LeaseReadOutcome Outcome, TaskLease? Lease, string? Reason)
    {
        public static LeaseReadResult Ok(TaskLease lease) => new(LeaseReadOutcome.Ok, lease, null);

        public static LeaseReadResult NotFound() => new(LeaseReadOutcome.NotFound, null, null);

        public static LeaseReadResult Corrupt(string reason) => new(LeaseReadOutcome.Corrupt, null, reason);
    }
}

/// <summary>
/// <see cref="LeaseId"/> 的 JSON 表示：**一个裸字符串**，不是 <c>{"value":"…"}</c>。
///
/// 为什么不改 <see cref="LeaseId"/> 本身去加 <c>[JsonConverter]</c>：
/// 它在 <c>FileSync.Abstractions</c>（契约层），加序列化特性会让「契约」依赖一种具体的
/// 落盘格式 —— 而落盘格式是本实现的选择，将来换成数据库/注册表实现时那个特性就变成噪声。
/// 契约不动，转换器只注册在<strong>本实现自己的</strong> <see cref="JsonSerializerOptions"/> 里。
///
/// 为什么值得折腾：<c>lease.json</c> 是排障时要人眼看的第一手证据
/// （「谁占着、哪个租约」），嵌套成对象只是噪声。
/// </summary>
internal sealed class LeaseIdJsonConverter : JsonConverter<LeaseId>
{
    public override LeaseId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // 只接受字符串。数字/null 一律当成格式错误（抛 JsonException），
        // 而不是「宽容地」转成空 LeaseId —— 空 LeaseId 会让所有匹配判定静默失效。
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException(
                $"leaseId 必须是字符串，实际是 {reader.TokenType}。");
        }

        return new LeaseId(reader.GetString() ?? string.Empty);
    }

    public override void Write(Utf8JsonWriter writer, LeaseId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }
}
