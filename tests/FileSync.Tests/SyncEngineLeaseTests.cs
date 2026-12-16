using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Leases;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Leases;

namespace FileSync.Tests;

/// <summary>
/// 引擎侧的任务租约接线（T2.4 第二刀）。
///
/// 这里守的不变量只有一条，但它是数据安全级的：
/// **拿不到租约不启动、租约丢了不执行** —— 任何一条破了，两个客户端就会同时写同一份数据（F10）。
///
/// 用例全部用真实 NTFS 临时目录 + 真实端点 + 假的 <see cref="ILeaseProvider"/>：
/// 端点必须真（要能看见「文件到底有没有被复制过去」），租约提供方必须假（要让它在第 N 次调用时失败）。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SyncEngineLeaseTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    public SyncEngineLeaseTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-lease-wire-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _task = new SyncTask
        {
            TaskId = "task-lease",
            Name = "lease",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);
    }

    public void Dispose()
    {
        _workspace.Dispose();

        var basePath = Path.GetDirectoryName(_rootA)!;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(basePath))
                {
                    Directory.Delete(basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 真实文件租约被别人拿着_引擎不启动且不碰任何文件()
    {
        // 这一条把两段真实代码接起来验：引擎 ↔ 产品租约实现（FileLeaseProvider）。
        // 用真文件而不是假提供方，因为「第二个客户端到底看到什么」是这个功能的全部意义。
        var leasePath = Path.Combine(_state, "leases", "lease.json");
        Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);

        var holder = new FileLeaseProvider(leasePath);
        var held = await holder.TryAcquireAsync("task-lease", TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.True(held.Acquired, $"第一个客户端应该能拿到租约：{held.Reason}");

        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var error = await Assert.ThrowsAsync<LeaseNotHeldException>(() => RunAsync(new FileLeaseProvider(leasePath)));

        Assert.Contains("不启动", error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.Holder);
        Assert.Equal(held.Lease!.LeaseId.Value, error.Holder!.LeaseId.Value);

        // 一个文件都没写：连复制都不该发生。
        Assert.Empty(Directory.GetFileSystemEntries(_rootB));

        await holder.ReleaseAsync(held.Lease.LeaseId, CancellationToken.None);
    }

    [Fact]
    public async Task 不配租约时_单客户端行为完全不变()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var result = await RunAsync(lease: null);

        Assert.Null(result.LeaseId);
        Assert.False(result.LeaseVerifiedBeforeExecution);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")), "单客户端模式下复制照旧。");
    }

    [Fact]
    public async Task 租约被他人持有_整轮不启动_一个文件都不写()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var provider = new FakeLeaseProvider
        {
            DenyAcquire = true,
            Existing = new TaskLease
            {
                TaskId = "task-lease",
                LeaseId = new LeaseId("someone-else"),
                OwnerId = "OTHER-PC\\other",
                ProcessInstanceId = "proc-other",
                FormatVersion = 1,
                AcquiredAtUtc = DateTimeOffset.UnixEpoch,
                ExpiresAtUtc = DateTimeOffset.UnixEpoch.AddHours(1),
            },
        };

        var error = await Assert.ThrowsAsync<LeaseNotHeldException>(() => RunAsync(provider));

        // 拒绝要能被用户读懂：谁持有、租约号、到期时间。
        Assert.Contains("不启动", error.Message, StringComparison.Ordinal);
        Assert.Contains("OTHER-PC", error.Message, StringComparison.Ordinal);
        Assert.Equal("someone-else", error.Holder?.LeaseId.Value);

        // 「不启动」必须是字面意义：B 侧一个文件都没有，连扫描都不该跑。
        Assert.Empty(Directory.GetFileSystemEntries(_rootB));
        Assert.Equal(1, provider.AcquireCalls);
        Assert.Equal(0, provider.QueryCalls);
        Assert.Equal(0, provider.RenewCalls);
        Assert.Empty(provider.Released);
    }

    [Fact]
    public async Task 正常持有_执行前复核过_结束后释放()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var provider = new FakeLeaseProvider();

        var result = await RunAsync(provider);

        Assert.Equal("lease-1", result.LeaseId);
        Assert.True(result.LeaseVerifiedBeforeExecution);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")), "拿到租约后同步照常进行。");

        // 先续租（可能有多次尝试），再复核，最后释放 —— 顺序本身就是语义。
        Assert.True(provider.RenewCalls >= 1, "每轮尝试开头都要续租。");
        Assert.True(provider.QueryCalls >= 1, "执行破坏性动作前必须复核持有者。");
        Assert.Equal(["lease-1"], provider.Released);
    }

    [Fact]
    public async Task 执行前发现已被接管_放弃执行_不产生任何破坏性动作()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var provider = new FakeLeaseProvider { PretendTakenOver = true };

        await Assert.ThrowsAsync<LeaseLostException>(() => RunAsync(provider));

        // 扫描与计划都做完了，但一个文件都没动 —— 复核点在执行之前。
        Assert.False(File.Exists(Path.Combine(_rootB, "a.txt")));
        Assert.True(provider.QueryCalls >= 1);

        // 即使是被抢走，也要尽力把「自己的那份」还回去（提供方按 LeaseId 匹配，删不掉别人的）。
        Assert.Equal(["lease-1"], provider.Released);
    }

    [Fact]
    public async Task 续租被拒_立刻停止_且不执行()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var provider = new FakeLeaseProvider { FailRenewFromCall = 1 };

        await Assert.ThrowsAsync<LeaseLostException>(() => RunAsync(provider));

        Assert.False(File.Exists(Path.Combine(_rootB, "a.txt")));

        // 续租失败发生在执行之前 → 不该走到复核，更不该执行。
        Assert.Equal(0, provider.QueryCalls);
        Assert.Equal(["lease-1"], provider.Released);
    }

    [Fact]
    public async Task 预览模式不拿租约_不挡正在同步的客户端()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var provider = new FakeLeaseProvider();

        var baseOptions = _workspace.BuildEngineOptions(previewOnly: true, runStartupSequence: false);
        var options = baseOptions with { Lease = new LeaseWiring { Provider = provider } };

        var result = await new SyncEngine(options)
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.True(result.IsPreview);
        Assert.Equal(0, provider.AcquireCalls);
        Assert.False(File.Exists(Path.Combine(_rootB, "a.txt")), "预览不写任何东西。");
    }

    // ---------------------------------------------------------------- 心跳续租

    [Fact]
    public async Task 心跳续租_扫描被阻塞期间也续租_结束后心跳停止()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        var provider = new FakeLeaseProvider();
        bool Open() => provider.RenewCalls >= 2; // 1 = 尝试开头的续租，2 = 心跳的那一次

        var gatedTask = _task with { EndpointA = new GatedEndpoint(_task.EndpointA, Open) };

        var options = _workspace.BuildEngineOptions(runStartupSequence: false) with
        {
            Lease = new LeaseWiring
            {
                Provider = provider,
                HeartbeatInterval = TimeSpan.FromMinutes(10), // 间隔值不重要：延迟函数是注入的
            },
            HeartbeatDelay = async (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            },
        };

        var result = await new SyncEngine(options)
            .RunAsync(gatedTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.Equal("lease-1", result.LeaseId);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")), "心跳不妨碍正常同步。");
        Assert.Equal(["lease-1"], provider.Released);

        // 结束后心跳必须停：不能给已经释放的租约继续续命。
        var atEnd = provider.RenewCalls;
        await Task.Delay(30);
        Assert.Equal(atEnd, provider.RenewCalls);
    }

    [Fact]
    public async Task 心跳失败只退出循环_不掩盖真正的停手点()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "alpha");

        // 第 1 次续租（尝试开头）成功，之后（含心跳）全失败：
        // 心跳自己退出循环，但下一处边界/复核会抛出 LeaseLost；
        // 这里用 PretendTakenOver 让执行前复核拦住：必须一个文件都不写。
        var provider = new FakeLeaseProvider { PretendTakenOver = true };

        var options = _workspace.BuildEngineOptions(runStartupSequence: false) with
        {
            Lease = new LeaseWiring
            {
                Provider = provider,
                HeartbeatInterval = TimeSpan.FromSeconds(1),
            },
            HeartbeatDelay = async (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            },
        };

        await Assert.ThrowsAsync<LeaseLostException>(() => new SyncEngine(options)
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_rootB, "a.txt")));
        Assert.Equal(["lease-1"], provider.Released);
    }

    /// <summary>
    /// 枚举时等闸门打开（等心跳把续租次数推上去）——没有心跳就会超时红。
    ///
    /// 闸门只在首次枚举阻塞；打开后永久放行。不真的睡时间：每 1 ms 查一次，上限 5 s。
    /// </summary>
    private sealed class GatedEndpoint(IFileSystemEndpoint inner, Func<bool> gate) : DelegatingEndpoint(inner)
    {
        public override async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var waited = 0;
            while (!gate() && waited < 5000)
            {
                await Task.Delay(1, ct).ConfigureAwait(false);
                waited++;
            }

            if (!gate())
            {
                throw new TimeoutException("心跳续租没有发生（闸门未放行）。");
            }

            await foreach (var entry in base.EnumerateAsync(directory, ct).ConfigureAwait(false))
            {
                yield return entry;
            }
        }
    }

    // ---------------------------------------------------------------- 装配

    private async Task<SyncRunResult> RunAsync(ILeaseProvider? lease)
    {
        var options = _workspace.BuildEngineOptions(runStartupSequence: false);

        if (lease is not null)
        {
            options = options with { Lease = new LeaseWiring { Provider = lease } };
        }

        return await new SyncEngine(options)
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }

    /// <summary>
    /// 可编程的假租约提供方：能在指定调用次数上失败，用来验证引擎的时序。
    /// </summary>
    private sealed class FakeLeaseProvider : ILeaseProvider
    {
        private readonly object _gate = new();

        private TaskLease? _current;

        public int AcquireCalls { get; private set; }

        public int RenewCalls { get; private set; }

        public int QueryCalls { get; private set; }

        public List<string> Released { get; } = [];

        public bool DenyAcquire { get; set; }

        public string DenyReason { get; set; } = "任务已被占用：另一个客户端正在同步。";

        public TaskLease? Existing { get; set; }

        /// <summary>第几次续租开始返回 false（1 = 第一次就失败；null = 永不失败）。</summary>
        public int? FailRenewFromCall { get; set; }

        /// <summary>查询时假装已被别人接管。</summary>
        public bool PretendTakenOver { get; set; }

        public ValueTask<LeaseAcquireResult> TryAcquireAsync(string taskId, TimeSpan duration, CancellationToken ct)
        {
            lock (_gate)
            {
                AcquireCalls++;

                if (DenyAcquire)
                {
                    return new ValueTask<LeaseAcquireResult>(new LeaseAcquireResult
                    {
                        Acquired = false,
                        Reason = DenyReason,
                        ExistingLease = Existing,
                    });
                }

                _current = new TaskLease
                {
                    TaskId = taskId,
                    LeaseId = new LeaseId("lease-1"),
                    OwnerId = "TEST-PC\\tester",
                    ProcessInstanceId = "proc-1",
                    FormatVersion = 1,
                    AcquiredAtUtc = DateTimeOffset.UnixEpoch,
                    ExpiresAtUtc = DateTimeOffset.UnixEpoch.Add(duration),
                };

                return new ValueTask<LeaseAcquireResult>(new LeaseAcquireResult
                {
                    Acquired = true,
                    Lease = _current,
                });
            }
        }

        public ValueTask<bool> TryRenewAsync(LeaseId leaseId, TimeSpan duration, CancellationToken ct)
        {
            lock (_gate)
            {
                RenewCalls++;

                var failing = FailRenewFromCall is { } from && RenewCalls >= from;

                return new ValueTask<bool>(!failing);
            }
        }

        public ValueTask ReleaseAsync(LeaseId leaseId, CancellationToken ct)
        {
            lock (_gate)
            {
                Released.Add(leaseId.Value);
                _current = null;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<TaskLease?> QueryAsync(string taskId, CancellationToken ct)
        {
            lock (_gate)
            {
                QueryCalls++;

                if (PretendTakenOver)
                {
                    return new ValueTask<TaskLease?>(new TaskLease
                    {
                        TaskId = taskId,
                        LeaseId = new LeaseId("someone-else"),
                        OwnerId = "OTHER-PC\\other",
                        ProcessInstanceId = "proc-other",
                        FormatVersion = 1,
                        AcquiredAtUtc = DateTimeOffset.UnixEpoch,
                        ExpiresAtUtc = DateTimeOffset.UnixEpoch.AddHours(1),
                    });
                }

                return new ValueTask<TaskLease?>(_current);
            }
        }
    }
}
