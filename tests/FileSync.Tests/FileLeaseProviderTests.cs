using System.Text.Json;
using FileSync.Abstractions.Leases;
using FileSync.Storage;
using FileSync.Storage.Leases;

namespace FileSync.Tests;

/// <summary>
/// 任务租约的文件实现（T2.4 第一刀 / Card I）的门禁。
///
/// 盯的是**互斥语义**本身，而不是「文件写出来了没有」：
/// <list type="number">
/// <item>**绝不覆盖**：不覆盖式创建是唯一有原子性承诺的路径，被占用就必须拒绝；</item>
/// <item>**过期判定带容差**：刚过期但还在容差内仍视为被持有（时钟漂移下宁可少抢一次）；</item>
/// <item>**读不懂不动它**：租约文件损坏时既不接管也不改写 —— 原文件字节必须一模一样；</item>
/// <item>**只删自己的**：Release 只在 LeaseId 匹配时删文件；</item>
/// <item>**接管最多一个赢**：并发接管时不能让两个客户端都认为自己持有。</item>
/// </list>
///
/// 时钟一律注入（<see cref="MutableTimeProvider"/>），**没有一处 Thread.Sleep 等过期**：
/// 过期是时间的函数，睡 5 分钟既慢又不可靠。
///
/// 注意：这些用例只证明「在本地 NTFS 上语义正确」。真实 NAS 上 CREATE_NEW 与覆盖替换
/// 是否原子**尚未验证**（见 WORKLOG §42.5 与 <c>FileLeaseProvider</c> 类注释），
/// 因此本类通过 **不等于** 多客户端验收通过。
/// </summary>
public sealed class FileLeaseProviderTests : IDisposable
{
    private const string TaskId = "task-a";

    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(10);

    private readonly string _root;

    private readonly string _leasePath;

    public FileLeaseProviderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-lease-{Guid.NewGuid():N}"[..28]);
        _leasePath = Path.Combine(_root, "lease.json");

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
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    // ---------------------------------------------------------------- 1. 首次获取 / 被拒绝

    [Fact]
    public async Task 首次获取成功_第二次被拒绝且能看出第一个持有者()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var first = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.True(first.Acquired);
        Assert.NotNull(first.Lease);
        Assert.Null(first.ExistingLease);
        Assert.Equal(TaskId, first.Lease.TaskId);
        Assert.Equal(FileLeaseProvider.OwnerId, first.Lease.OwnerId);
        Assert.Equal(FileLeaseProvider.ProcessInstanceId, first.Lease.ProcessInstanceId);
        Assert.Equal(clock.GetUtcNow() + Duration, first.Lease.ExpiresAtUtc);
        Assert.Equal(FileLeaseProvider.FormatVersion, first.Lease.FormatVersion);

        // 落点是调用方给的路径，不是自己拼的。
        Assert.True(File.Exists(_leasePath));
        Assert.Equal(_leasePath, provider.LeasePath);

        var second = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.False(second.Acquired);
        Assert.Null(second.Lease);
        Assert.NotNull(second.ExistingLease);
        Assert.Equal(first.Lease.LeaseId, second.ExistingLease.LeaseId);

        // 原因必须说清「谁占着、什么时候到期」，不能只说一句「已被占用」。
        Assert.NotNull(second.Reason);
        Assert.Contains(first.Lease.LeaseId.Value, second.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 被拒绝时不改写已有的租约文件字节()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var first = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(first.Acquired);

        var before = File.ReadAllBytes(_leasePath);

        var second = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.False(second.Acquired);

        Assert.Equal(before, File.ReadAllBytes(_leasePath));
    }

    // ---------------------------------------------------------------- 2. 续租

    [Fact]
    public async Task 续租成功延长到期时间_其余字段不变()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var acquired = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(acquired.Acquired);

        // 先推进一段时间，让「延长」可观测（否则新旧到期时间可能一样）。
        clock.Advance(TimeSpan.FromMinutes(3));

        var renewed = await provider.TryRenewAsync(
            acquired.Lease!.LeaseId,
            Duration,
            CancellationToken.None);

        Assert.True(renewed);

        var current = await provider.QueryAsync(TaskId, CancellationToken.None);

        Assert.NotNull(current);
        Assert.Equal(acquired.Lease.LeaseId, current.LeaseId);
        Assert.Equal(acquired.Lease.TaskId, current.TaskId);
        Assert.Equal(acquired.Lease.OwnerId, current.OwnerId);
        Assert.Equal(acquired.Lease.ProcessInstanceId, current.ProcessInstanceId);

        // AcquiredAtUtc 不因续租改变（续租不是「重新获取」）。
        Assert.Equal(acquired.Lease.AcquiredAtUtc, current.AcquiredAtUtc);

        // 到期时间被推后了。
        Assert.True(current.ExpiresAtUtc > acquired.Lease.ExpiresAtUtc);
        Assert.Equal(clock.GetUtcNow() + Duration, current.ExpiresAtUtc);
    }

    [Fact]
    public async Task 错误的LeaseId续租返回false且文件内容不变()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var acquired = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(acquired.Acquired);

        clock.Advance(TimeSpan.FromMinutes(3));

        var before = File.ReadAllBytes(_leasePath);

        var renewed = await provider.TryRenewAsync(
            new LeaseId("这不是我的租约"),
            Duration,
            CancellationToken.None);

        Assert.False(renewed);

        // 这是重点：续租失败**不能留下任何痕迹**。
        Assert.Equal(before, File.ReadAllBytes(_leasePath));
    }

    [Fact]
    public async Task 已过期的租约无法续租()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var acquired = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(acquired.Acquired);

        // 推进到明确过期（含容差）。
        clock.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

        var renewed = await provider.TryRenewAsync(
            acquired.Lease!.LeaseId,
            Duration,
            CancellationToken.None);

        Assert.False(renewed);
    }

    // ---------------------------------------------------------------- 3. 过期后接管

    [Fact]
    public async Task 过期后可以接管_新租约LeaseId与原来不同()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var first = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(first.Acquired);

        // 时钟推进到「过期 + 超过容差」。
        clock.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

        var takeover = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.True(takeover.Acquired);
        Assert.NotNull(takeover.Lease);
        Assert.NotEqual(first.Lease!.LeaseId, takeover.Lease.LeaseId);

        // 文件里就是新租约。
        var current = await provider.QueryAsync(TaskId, CancellationToken.None);
        Assert.Equal(takeover.Lease.LeaseId, current!.LeaseId);
        Assert.Equal(clock.GetUtcNow() + Duration, current.ExpiresAtUtc);
    }

    // ---------------------------------------------------------------- 4. 容差

    [Fact]
    public async Task 过期但未超时钟容差_仍视为被持有()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var first = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(first.Acquired);

        // 刚过到期时间，但还在 5 分钟容差内 → **不能**接管。
        // 容差就是为时钟漂移留的：对方可能只是时钟快了一点，人还在干活。
        clock.Advance(Duration + TimeSpan.FromMinutes(1));

        var second = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.False(second.Acquired);
        Assert.Equal(first.Lease!.LeaseId, second.ExistingLease!.LeaseId);

        var before = File.ReadAllBytes(_leasePath);
        Assert.NotEmpty(before);
    }

    [Fact]
    public async Task 容差可配置_容差为0时到期即过期()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock, TimeSpan.Zero);

        var first = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(first.Acquired);

        clock.Advance(Duration + TimeSpan.FromSeconds(1));

        var second = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        // 容差为 0 → 一过到期时间就能接管（默认 5 分钟下则不行）。
        Assert.True(second.Acquired);
        Assert.NotEqual(first.Lease!.LeaseId, second.Lease!.LeaseId);
    }

    // ---------------------------------------------------------------- 5. 释放

    [Fact]
    public async Task 错误的LeaseId释放_文件必须还在()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var acquired = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(acquired.Acquired);

        await provider.ReleaseAsync(new LeaseId("别人的租约"), CancellationToken.None);

        // 规范原话：「释放租约时仅允许删除 LeaseId 匹配的文件」。
        Assert.True(File.Exists(_leasePath), "LeaseId 不匹配时绝不能删文件");

        var current = await provider.QueryAsync(TaskId, CancellationToken.None);
        Assert.Equal(acquired.Lease!.LeaseId, current!.LeaseId);
    }

    [Fact]
    public async Task 匹配的LeaseId释放_文件被删除()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var acquired = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(acquired.Acquired);

        await provider.ReleaseAsync(acquired.Lease!.LeaseId, CancellationToken.None);

        Assert.False(File.Exists(_leasePath));
        Assert.Null(await provider.QueryAsync(TaskId, CancellationToken.None));

        // 释放后别人能立刻拿到。
        var next = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(next.Acquired);
        Assert.NotEqual(acquired.Lease.LeaseId, next.Lease!.LeaseId);
    }

    [Fact]
    public async Task 释放不存在的租约不抛()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        // 没有租约文件时释放：目标状态（没有租约）已达成，不该抛。
        await provider.ReleaseAsync(new LeaseId("随便"), CancellationToken.None);

        Assert.False(File.Exists(_leasePath));
    }

    // ---------------------------------------------------------------- 6. 损坏文件

    [Theory]
    [InlineData("这不是 JSON")]
    [InlineData("{ \"taskId\": \"task-a\" }")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"taskId\": \"t\", \"leaseId\": \"x\", \"ownerId\": \"o\", \"expiresAtUtc\": \"2000-01-01T00:00:00Z\", \"formatVersion\": 99 }")]
    public async Task 租约文件损坏_获取被拒绝且原文件字节不变(string content)
    {
        // 这条最容易写错：读不懂 → 当成「没人持有」→ 直接接管 → 覆盖掉别人正在写的租约。
        File.WriteAllText(_leasePath, content);
        var before = File.ReadAllBytes(_leasePath);

        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var result = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.False(result.Acquired);
        Assert.Null(result.Lease);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason), "被拒绝时必须给出原因");

        // 字节级不变：不是「内容等价」，是一模一样。
        Assert.Equal(before, File.ReadAllBytes(_leasePath));
    }

    [Fact]
    public async Task 租约文件损坏_Query抛InvalidDataException而不是返回null()
    {
        // Query 是诊断入口。返回 null 会让「文件坏了」被当成「没人持有」，
        // 进而被误判成可以安全接管。
        File.WriteAllText(_leasePath, "这不是 JSON");

        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await provider.QueryAsync(TaskId, CancellationToken.None));
    }

    [Fact]
    public async Task 租约文件损坏_无法续租也无法释放()
    {
        File.WriteAllText(_leasePath, "这不是 JSON");
        var before = File.ReadAllBytes(_leasePath);

        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        // 续租：读不懂就无从「保留原内容只改到期时间」。
        Assert.False(await provider.TryRenewAsync(
            new LeaseId("随便"),
            Duration,
            CancellationToken.None));

        // 释放：删一个读不懂的文件可能删的是别人正在写的租约。
        await provider.ReleaseAsync(new LeaseId("随便"), CancellationToken.None);

        Assert.Equal(before, File.ReadAllBytes(_leasePath));
    }

    // ---------------------------------------------------------------- 7. 并发接管

    [Fact]
    public void 并发接管过期租约_恰好一个成功()
    {
        // 用**真实线程**制造并发，而不是 Task.WhenAll：
        // 本实现的 ValueTask 内部全是同步文件 IO，WhenAll 的多个任务实际上会被
        // 同一个线程串行执行 —— 那个版本测不出任何竞态，是个假绿。
        //
        // 重复多轮：竞态本来就是概率事件，跑一次通过并不能说明问题。
        for (var round = 0; round < 10; round++)
        {
            var leasePath = Path.Combine(_root, $"round-{round}", "lease.json");
            var clock = new MutableTimeProvider();
            var seeder = new FileLeaseProvider(leasePath, clock);

            var seed = AwaitSync(seeder.TryAcquireAsync(TaskId, Duration, CancellationToken.None));
            Assert.True(seed.Acquired);

            // 推进到明确过期。
            clock.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

            var wins = RunConcurrently(
                contenders: 4,
                () => new FileLeaseProvider(leasePath, clock),
                round);

            // 核心断言一：**绝不允许两个都赢**。这是互斥的底线。
            Assert.True(wins <= 1, $"第 {round} 轮并发接管有 {wins} 个成功 —— 互斥已被破坏");

            // 核心断言二：**必须恰好一个赢**。
            //
            // 「≤ 1」太弱：「全部失败」也满足它，而一个「接管大多数时候都失败」的实现
            // 接进引擎就是「大多数时候都不同步」。这条正是有界重试（最多 4 轮）存在的理由：
            // 第一版没有重试，探针里 6 次跑出 4 次全输。
            Assert.Equal(1, wins);

            // 文件里最终只有一个租约，且已不是最初那个。
            var current = AwaitSync(seeder.QueryAsync(TaskId, CancellationToken.None));
            Assert.NotNull(current);
            Assert.NotEqual(seed.Lease!.LeaseId, current.LeaseId);
        }
    }

    [Fact]
    public void 并发首次获取_恰好一个成功()
    {
        // 首次获取走的是 CREATE_NEW：「恰好一个成功」是这个实现的唯一基石。
        // 若这条在本机不成立，整个互斥假设都不成立（SMB 上是否成立尚未验证）。
        for (var round = 0; round < 10; round++)
        {
            var leasePath = Path.Combine(_root, $"first-{round}", "lease.json");
            var clock = new MutableTimeProvider();

            var wins = RunConcurrently(contenders: 8, () => new FileLeaseProvider(leasePath, clock), round);

            Assert.Equal(1, wins);
        }
    }

    // ---------------------------------------------------------------- 8. 「已存在」的判定依据（Card M）

    [Fact]
    public void 接管路径_失败方必须是Acquired为false带原因_而不是抛异常()
    {
        // Card M 回归钉。
        //
        // 缺陷形状：TryCreateExclusive 原来用 `catch (IOException) when (File.Exists(_leasePath))`。
        // 在接管路径上，抢占者先把 lease.json 移走再建新的，另一个竞争者又把它移走 ——
        // 于是「CreateNew 抛 ERROR_FILE_EXISTS」与「File.Exists 读到 false」同时成立，
        // 异常从 TryAcquireAsync **冒出来**，上层把一次正常的并发竞争当成故障。
        //
        // 实测：全量并行下 7/15 轮红（47%），单跑 2/20。所以这里的断言必须盯住
        // **失败方拿到了什么结论**，而不只是「成功数对不对」：
        // 只看成功数的用例会让「抛异常」藏在里面（抛异常时成功数恰好是 0，看起来只是「全输」）。
        for (var round = 0; round < 10; round++)
        {
            var leasePath = Path.Combine(_root, $"takeover-reason-{round}", "lease.json");
            var clock = new MutableTimeProvider();
            var seeder = new FileLeaseProvider(leasePath, clock);

            var seed = AwaitSync(seeder.TryAcquireAsync(TaskId, Duration, CancellationToken.None));
            Assert.True(seed.Acquired);

            clock.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

            var results = RunConcurrentlyCollecting(contenders: 4, () => new FileLeaseProvider(leasePath, clock), round);

            // 竞争结论：最多一个赢（互斥底线，与既有用例同口径，不削弱）。
            var wins = results.Count(r => r.Acquired);
            Assert.True(wins <= 1, $"第 {round} 轮并发接管有 {wins} 个成功 —— 互斥已被破坏");

            // 本卡的加强项：**输的一方必须是「没拿到」这个结论，不能是异常**。
            // RunConcurrentlyCollecting 里线程异常会被重新抛出，所以走到这里就说明没抛；
            // 但还要钉住「失败的都带着可读原因」，否则上层无从判断能不能重试。
            foreach (var lost in results.Where(r => !r.Acquired))
            {
                Assert.Null(lost.Lease);
                Assert.False(
                    string.IsNullOrWhiteSpace(lost.Reason),
                    $"第 {round} 轮：未获得租约的一方必须给出原因（Acquired=false 但 Reason 为空）。");
            }
        }
    }

    [Fact]
    public async Task 文件确实已存在_CreateNew撞已存在_返回未获得而不是抛异常()
    {
        // 回归钉：文件确实在，走的是首次获取路径（不是接管）。
        // 这条一直是对的，钉住它是为了证明改动没有把「正常拒绝」弄坏。
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var first = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(first.Acquired);

        var second = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.False(second.Acquired);
        Assert.Null(second.Lease);
        Assert.Equal(first.Lease!.LeaseId, second.ExistingLease!.LeaseId);
        Assert.False(string.IsNullOrWhiteSpace(second.Reason));
    }

    [Fact]
    public async Task 非已存在的IOException必须上抛_不许被吞成有人持有()
    {
        // 另一半回归钉：**不是竞争结论**的 IO 故障必须冒出来。
        // 吞掉它的后果是「磁盘满 / 目录只读」被当成「别人在跑」，同步静默停摆且无人知道。
        //
        // 两条造法都不依赖机器状态（不靠只读盘符、不靠 SMB）：
        //
        // A) 租约路径的父级是一个**普通文件**：EnsureDirectory 的 Directory.CreateDirectory
        //    抛 IOException（Win32 183）。它在「建目录」上，不在「不覆盖式建租约」上 ——
        //    这正是要钉的语义：判定必须只作用在 CreateNew 的 catch 里，
        //    不能扩散到方法体或靠文本/存在性判断，否则目录类故障会被吞掉。
        // B) 租约路径的中段是一个**不存在**的路径分量：CreateDirectory 抛
        //    ERROR_PATH_NOT_FOUND(3) 一类，同样必须上抛。
        var plainFile = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(plainFile, "我是一个普通文件，不是目录");

        var providerA = new FileLeaseProvider(Path.Combine(plainFile, "lease.json"), new MutableTimeProvider());

        var exA = await Assert.ThrowsAnyAsync<IOException>(
            async () => await providerA.TryAcquireAsync(TaskId, Duration, CancellationToken.None));

        Assert.Equal(LeaseFileErrors.ErrorAlreadyExists, LeaseFileErrors.Win32Error(exA));

        // B 用「盘符 Z: 不存在」造不出稳定的非 80 码，改用 Windows 非法路径字符
        // （Win32 123 / ERROR_INVALID_NAME），失败与机器无关。
        var providerB = new FileLeaseProvider(Path.Combine(_root, "bad<>name", "lease.json"), new MutableTimeProvider());

        var exB = await Assert.ThrowsAnyAsync<Exception>(
            async () => await providerB.TryAcquireAsync(TaskId, Duration, CancellationToken.None));

        // B 的异常类型随 .NET 版本可能变（ArgumentException / IOException / NotSupportedException），
        // 但无论哪种都**不许**被 TryCreateExclusive 的「已存在」判定吞成「有人持有」——
        // 也就是说调用方拿到的是异常，不是 { Acquired = false }。
        Assert.NotNull(exB);
    }

    /// <summary>
    /// 与 <see cref="RunConcurrently"/> 同结构，但**收集每一方的结论**而不只是成功个数。
    ///
    /// 为什么需要另一份：只看成功数的用例无法区分「输了」和「抛了」——
    /// 抛异常时成功数也是 0，看起来只是「全输」。Card M 的缺陷正是藏在这个盲区里。
    /// 线程内异常仍然收集后重新抛出（否则测试进程会带着未处理异常随机中止）。
    /// </summary>
    private static List<LeaseAcquireResult> RunConcurrentlyCollecting(
        int contenders,
        Func<FileLeaseProvider> factory,
        int round)
    {
        using var start = new ManualResetEventSlim(false);
        var results = new System.Collections.Concurrent.ConcurrentBag<LeaseAcquireResult>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var ready = new CountdownEvent(contenders);
        var threads = new Thread[contenders];

        for (var i = 0; i < contenders; i++)
        {
            var contender = factory();
            threads[i] = new Thread(() =>
            {
                try
                {
                    ready.Signal();
                    start.Wait();

                    results.Add(AwaitSync(contender.TryAcquireAsync(TaskId, Duration, CancellationToken.None)));
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            });

            threads[i].IsBackground = true;
            threads[i].Start();
        }

        Assert.True(ready.Wait(TimeSpan.FromSeconds(30)), $"第 {round} 轮：竞争者线程未全部就位");
        start.Set();

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)), $"第 {round} 轮：竞争者线程未在预算内结束");
        }

        Assert.True(
            errors.IsEmpty,
            $"第 {round} 轮：竞争者线程抛了 {errors.Count} 个异常（TryAcquireAsync 的契约是返回 Acquired=false，不是抛）："
            + string.Join("; ", errors.Select(e => $"{e.GetType().Name}: {e.Message}")));

        Assert.Equal(contenders, results.Count);

        return [.. results];
    }

    /// <summary>
    /// 让 N 个<b>真线程</b>同时调用 <c>TryAcquireAsync</c>，返回成功个数。
    ///
    /// 三个坑（都实际踩过）：
    /// <list type="number">
    /// <item><b>不能用 <c>Task.WhenAll</c></b>：本实现的 ValueTask 内部是同步文件 IO，
    /// 多个 task 会被同一个线程串行执行，竞态根本发生不发生 —— 假绿。</item>
    /// <item><b>不能用 <see cref="Barrier"/> 做起跑信号</b>：某个线程抛异常就不再到达 barrier，
    /// 其余线程会永远等下去（Barrier 不会因参与者异常自动降参），
    /// 表现为「测试随机中止、只跑了 N 项」。</item>
    /// <item><b>线程内异常必须收集起来</b>：否则测试进程带着未处理异常退出，
    /// 同样表现为随机中止而不是一条清楚的失败。</item>
    /// </list>
    /// 所以这里用 <see cref="ManualResetEventSlim"/> 做起跑信号（不需要全员到齐），
    /// 并在主线程 join 完之后重新抛出收集到的异常。
    /// </summary>
    private static int RunConcurrently(int contenders, Func<FileLeaseProvider> factory, int round)
    {
        using var start = new ManualResetEventSlim(false);
        var wins = 0;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var ready = new CountdownEvent(contenders);
        var threads = new Thread[contenders];

        for (var i = 0; i < contenders; i++)
        {
            var contender = factory();
            threads[i] = new Thread(() =>
            {
                try
                {
                    ready.Signal();
                    start.Wait();

                    var result = AwaitSync(contender.TryAcquireAsync(TaskId, Duration, CancellationToken.None));

                    if (result.Acquired)
                    {
                        Interlocked.Increment(ref wins);
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            });

            threads[i].IsBackground = true;
            threads[i].Start();
        }

        // 等所有线程都就位再放闸 —— 这样才是真并发（否则先启动的线程早就跑完了）。
        Assert.True(ready.Wait(TimeSpan.FromSeconds(30)), $"第 {round} 轮：竞争者线程未全部就位");
        start.Set();

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)), $"第 {round} 轮：竞争者线程未在预算内结束");
        }

        // 线程里的异常重新抛出来：否则「失败」会变成「结果不对」这种二阶现象。
        Assert.True(errors.IsEmpty, $"第 {round} 轮：竞争者线程抛了 {errors.Count} 个异常：{string.Join("; ", errors.Select(e => e.Message))}");

        return wins;
    }

    // ---------------------------------------------------------------- 契约细节

    [Fact]
    public async Task 不存在的租约_Query返回null()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        Assert.Null(await provider.QueryAsync(TaskId, CancellationToken.None));
    }

    [Fact]
    public void 非绝对路径的租约路径被拒绝()
    {
        // 相对路径会随进程工作目录漂移 —— 两个进程可能指向不同的文件，
        // 那样「互斥」是假的。必须在构造时就拒绝。
        Assert.Throws<ArgumentException>(() => new FileLeaseProvider("lease.json"));
    }

    [Fact]
    public void 负的时钟容差被拒绝()
    {
        // 负容差会把「还没过期」判成「过期」→ 直接允许接管 → 破坏互斥。
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new FileLeaseProvider(_leasePath, null, TimeSpan.FromMinutes(-1)));
    }

    [Fact]
    public async Task 租约时长必须大于0()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await provider.TryAcquireAsync(TaskId, TimeSpan.Zero, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await provider.TryRenewAsync(
                new LeaseId("x"),
                TimeSpan.Zero,
                CancellationToken.None));
    }

    [Fact]
    public async Task 租约文件是合法JSON且字段可读()
    {
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        var acquired = await provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(acquired.Acquired);

        // 这是个「人能打开看」的格式（排障要读它），不是二进制。
        using var document = JsonDocument.Parse(File.ReadAllText(_leasePath));
        var root = document.RootElement;

        Assert.Equal(TaskId, root.GetProperty("taskId").GetString());
        Assert.Equal(acquired.Lease!.LeaseId.Value, root.GetProperty("leaseId").GetString());
        Assert.Equal(FileLeaseProvider.FormatVersion, root.GetProperty("formatVersion").GetInt32());
        Assert.True(root.TryGetProperty("expiresAtUtc", out _));
        Assert.True(root.TryGetProperty("processInstanceId", out _));
    }

    [Fact]
    public async Task 每端点各自一份租约_互不干扰()
    {
        // 分端点数据目录时会有多份 lease.json。它们必须是**独立的**互斥域：
        // A 端点被占不该让 B 端点也拿不到。
        var clock = new MutableTimeProvider();
        var pathA = Path.Combine(_root, "endpoint-a", "lease.json");
        var pathB = Path.Combine(_root, "endpoint-b", "lease.json");

        var providerA = new FileLeaseProvider(pathA, clock);
        var providerB = new FileLeaseProvider(pathB, clock);

        var acquiredA = await providerA.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        var acquiredB = await providerB.TryAcquireAsync(TaskId, Duration, CancellationToken.None);

        Assert.True(acquiredA.Acquired);
        Assert.True(acquiredB.Acquired);
        Assert.NotEqual(acquiredA.Lease!.LeaseId, acquiredB.Lease!.LeaseId);
    }

    // ---------------------------------------------------------------- 辅助

    // ---------------------------------------------------------------- 9. 接管锁（2026-12-14 复现的「两个成功」）

    [Fact]
    public void 锁被他人持有时_本轮不接管_给出可读原因_且不抛()
    {
        // 背景：没有锁时，「二次确认 → 把旧文件搬走 → 建新」是可被打断的三步，
        // 抢到的人可能搬走的是别人**仍然有效**的租约，重试再盲 CREATE_NEW 成功
        // → 两方同时持有（实测 12 个 testhost 并发下稳定复现）。
        // 这条钉住底线的另一半：**拿不到锁时一个字节都不许写**。
        var clock = new MutableTimeProvider();
        var provider = new FileLeaseProvider(_leasePath, clock, null, TimeSpan.FromMilliseconds(50));

        var seed = AwaitSync(provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None));
        Assert.True(seed.Acquired);

        clock.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

        // 模拟「另一个客户端正在临界区里」：自己以 FileShare.None 占住锁文件。
        using (var held = new FileStream(
                   provider.LockPath,
                   FileMode.OpenOrCreate,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            var result = AwaitSync(provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None));

            Assert.False(result.Acquired);
            Assert.Null(result.Lease);
            Assert.Contains("锁", result.Reason!);

            // 拿不到锁 → 什么都没动：文件里仍是种子租约。
            var still = AwaitSync(provider.QueryAsync(TaskId, CancellationToken.None));
            Assert.Equal(seed.Lease!.LeaseId, still!.LeaseId);
        }

        // 锁释放后同一个 provider 可以正常完成接管（锁没有泄成永久死锁）。
        var after = AwaitSync(provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None));
        Assert.True(after.Acquired);
    }

    [Fact]
    public void 锁文件残留不阻塞_锁由共享模式而不是文件存在性表达()
    {
        // 锁文件**永远不删**（删锁文件与拿锁之间有窗口；崩溃时删不掉的锁文件会变成死锁）。
        // 所以「文件存在」必须与「被占用」无关 —— 这条钉住它，防止有人把它改成
        // 「存在即被占用」的写法。
        var clock = new MutableTimeProvider();
        var provider = Create(clock);

        File.WriteAllText(provider.LockPath, "上一次运行留下的锁文件内容");

        var result = AwaitSync(provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None));

        Assert.True(result.Acquired);
    }

    [Fact]
    public async Task 续租与释放_拿不到锁时不改文件不删文件()
    {
        var clock = new MutableTimeProvider();
        var provider = new FileLeaseProvider(_leasePath, clock, null, TimeSpan.FromMilliseconds(50));

        var acquired = AwaitSync(provider.TryAcquireAsync(TaskId, Duration, CancellationToken.None));
        Assert.True(acquired.Acquired);

        var before = File.ReadAllText(_leasePath);

        using (var held = new FileStream(
                   provider.LockPath,
                   FileMode.OpenOrCreate,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            // 续租：拿不到锁 → false（安全方向：调用方据此停止破坏性操作）。
            Assert.False(AwaitSync(provider.TryRenewAsync(acquired.Lease!.LeaseId, Duration, CancellationToken.None)));

            // 释放：拿不到锁 → 不删（让租约到期自然失效，比错删安全）。
            await provider.ReleaseAsync(acquired.Lease!.LeaseId, CancellationToken.None);
            Assert.True(File.Exists(_leasePath));
        }

        Assert.Equal(before, File.ReadAllText(_leasePath));
    }

    [Fact]
    public async Task 并发接管_在持续IO抖动下也只有一个成功()
    {
        // 专题回归钉（不是性能测试）：没有锁时“两个成功”在普通并行负载下就会偶发，
        // IO 抖动只是把时间窗放大，让它更稳定地复现。
        // 变异检验（监督者验收时可重做）：把 TryAcquireAsync 里的 `using var leaseLock`
        // 注释掉，这条应该变红（2026-12-14 实测：12 个 testhost 并发下 2/12 进程红）。
        using var stop = new CancellationTokenSource();
        var churn = Task.Run(() => ChurnFiles(stop.Token));

        try
        {
            for (var round = 0; round < 5; round++)
            {
                var leasePath = Path.Combine(_root, $"churn-takeover-{round}", "lease.json");
                var clock = new MutableTimeProvider();
                var seeder = new FileLeaseProvider(leasePath, clock);

                var seed = AwaitSync(seeder.TryAcquireAsync(TaskId, Duration, CancellationToken.None));
                Assert.True(seed.Acquired);

                clock.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

                var wins = RunConcurrently(4, () => new FileLeaseProvider(leasePath, clock), round);

                Assert.True(wins <= 1, $"第 {round} 轮（IO 抖动下）有 {wins} 个成功 —— 互斥已被破坏");
                Assert.Equal(1, wins);
            }
        }
        finally
        {
            stop.Cancel();
            // 超时会抛 TimeoutException（把抖动线程挂住变成一条清楚的失败，而不是一直等到总超时）。
            await churn.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>持续建/改名/删同盘小文件，制造与租约目录共享的 IO 干扰（只在自己的工作目录里动）。</summary>
    private void ChurnFiles(CancellationToken ct)
    {
        var dir = Path.Combine(_root, "churn");
        Directory.CreateDirectory(dir);
        var i = 0;

        while (!ct.IsCancellationRequested)
        {
            var path = Path.Combine(dir, $"f{i % 8}.tmp");

            try
            {
                File.WriteAllText(path, new string('x', 512));
                File.Move(path, path + ".moved", overwrite: true);
                File.Delete(path + ".moved");
            }
            catch (IOException)
            {
                // 抖动本来就允许失败：它只是为了制造调度与文件系统压力。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上。
            }

            i++;
        }
    }

    // ---------------------------------------------------------------- 9. 分区恢复与时钟漂移（F16 / T2.5）

    [Fact]
    public async Task 分区恢复_旧客户端既续不了租也删不掉新持有者的租约()
    {
        var clockOld = new MutableTimeProvider();
        var clockNew = new MutableTimeProvider();

        var oldClient = Create(clockOld);
        var newClient = Create(clockNew);

        var oldLease = await oldClient.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(oldLease.Acquired);

        // 分区期间：新客户端这边的时钟走到了「旧租约过期 + 超过容差」，于是接管。
        clockNew.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance + TimeSpan.FromSeconds(1));

        var newLease = await newClient.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(newLease.Acquired, $"新客户端应能接管过期租约：{newLease.Reason}");
        Assert.NotEqual(oldLease.Lease!.LeaseId, newLease.Lease!.LeaseId);

        // 分区恢复：旧客户端回来了。
        // 1) 它不能续租 —— 否则就是双写（F16 要守的正好是这条）。
        var renewed = await oldClient.TryRenewAsync(oldLease.Lease.LeaseId, Duration, CancellationToken.None);
        Assert.False(renewed, "分区恢复后旧客户端不能再续租。");

        // 2) 它也不能把自己的过期租约号拿去删文件 —— 那会把新持有者的租约删掉。
        await oldClient.ReleaseAsync(oldLease.Lease.LeaseId, CancellationToken.None);

        var current = await newClient.QueryAsync(TaskId, CancellationToken.None);
        Assert.NotNull(current);
        Assert.Equal(newLease.Lease.LeaseId, current!.LeaseId);

        // 3) 新持有者照常续租。
        Assert.True(await newClient.TryRenewAsync(newLease.Lease.LeaseId, Duration, CancellationToken.None));
    }

    [Fact]
    public async Task 时钟漂移_容差之内不接管_越过容差才能接管()
    {
        var clockHolder = new MutableTimeProvider();
        var clockDrifter = new MutableTimeProvider();

        var holder = Create(clockHolder);
        var drifter = Create(clockDrifter);

        var held = await holder.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(held.Acquired);

        // 快 13 分钟：到期 Duration + 容差 5 分钟 = 15 分钟，还没到 → 不许接管。
        // 否则「时钟快一点的机器」会把一个正常工作的持有者踢掉，比不互啤更糟。
        clockDrifter.Advance(Duration + FileLeaseProvider.DefaultSkewTolerance - TimeSpan.FromMinutes(2));

        var tooEarly = await drifter.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.False(tooEarly.Acquired, "容差之内不许接管。");
        Assert.Equal(held.Lease!.LeaseId, tooEarly.ExistingLease!.LeaseId);

        // 再快 3 分钟：越过容差 → 可以接管。
        clockDrifter.Advance(TimeSpan.FromMinutes(3));

        var takeover = await drifter.TryAcquireAsync(TaskId, Duration, CancellationToken.None);
        Assert.True(takeover.Acquired);
        Assert.NotEqual(held.Lease.LeaseId, takeover.Lease!.LeaseId);
    }

    // ---------------------------------------------------------------- 辅助

    private FileLeaseProvider Create(TimeProvider clock, TimeSpan? skewTolerance = null) =>
        new(_leasePath, clock, skewTolerance);

    /// <summary>
    /// 在线程里同步等一个 <see cref="ValueTask{TResult}"/>。
    ///
    /// 为什么不用 <c>Task.WhenAll</c>：本实现的 <c>ValueTask</c> 内部全是同步文件 IO，
    /// <c>WhenAll</c> 的多个任务会被同一个线程串行执行 —— 那样测不出任何竞态（假绿）。
    /// 真并发只能用真线程，而真线程里不能 <c>await</c>。
    ///
    /// 这里用 <c>AsTask().GetAwaiter().GetResult()</c> 是安全的：本实现的异步方法
    /// 同步完成（没有真正的 await 点），也就不存在死锁所需的同步上下文。
    /// </summary>
    private static T AwaitSync<T>(ValueTask<T> task) => task.AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// 可推进的时钟。过期判定全靠它 —— 生产代码里没有任何 <c>Thread.Sleep</c> 等过期。
    /// </summary>
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
