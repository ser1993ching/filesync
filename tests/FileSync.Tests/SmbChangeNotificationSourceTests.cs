using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Paths;
using FileSync.Engine.Cleanup;
using FileSync.Engine.Monitoring;
using FileSync.Engine.Recovery;
using FileSync.Platform.Windows.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// SMB Change Notification 变化源（阶段 3 T3.3，**真机**）。
///
/// 用真实 NAS 共享：合成事件源「通过」而真实实现收不到事件，
/// 这种退化在别处已经发生过（WORKLOG 坑 #14）。
/// 真机结论见 <c>docs/experiments/14-smb-change-notification-真机验收.md</c>。
///
/// 需要真实 SMB 端点：环境变量 <c>FILESYNC_PROBE_SMB_ROOT</c>。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SmbChangeNotificationSourceTests : IDisposable
{
    private readonly string nasRoot;

    private readonly List<string> _created = [];

    public SmbChangeNotificationSourceTests()
    {
        var root = SmbTestEndpoint.Root;

        if (root is null)
        {
            // 没有真机时只跑不依赖 NAS 的那一条（本地路径必须被明确拒绝）。
            // 不能在这里抛：类构造函数抛异常会让**所有**用例（包括被跳过的）算失败。
            nasRoot = string.Empty;
            return;
        }

        // 在共享里建一个自己的工作目录（用完删掉，不许碰共享根下的其他内容）。
        nasRoot = Path.Combine(root, $"filesync-cn-{Guid.NewGuid():N}"[..36]);
        Directory.CreateDirectory(nasRoot);
        _created.Add(nasRoot);
    }

    public void Dispose()
    {
        foreach (var path in _created)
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

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------- 提示到达

    [SmbFact]
    public async Task 新建文件_产出_created_提示_路径是端点内相对路径()
    {
        using var source = NewSource();

        await source.StartAsync(CancellationToken.None);

        await File.WriteAllTextAsync(Path.Combine(NasRoot, "hello.txt"), "hi");

        var hints = await CollectAsync(source, h => h.Any(x => x.Kind == ChangeHintKind.Created));

        Assert.Contains(hints, hint => hint.Kind == ChangeHintKind.Created && hint.Path.Value == "hello.txt");
        Assert.All(hints, hint => Assert.StartsWith("smbcn:", hint.Source, StringComparison.Ordinal));
    }

    [SmbFact]
    public async Task 修改文件_产出_changed_提示()
    {
        var file = Path.Combine(NasRoot, "edit.txt");
        await File.WriteAllTextAsync(file, "v1");

        using var source = NewSource();

        await source.StartAsync(CancellationToken.None);

        await File.WriteAllTextAsync(file, "v2");

        var hints = await CollectAsync(source, h => h.Any(x => x.Kind == ChangeHintKind.Changed));

        Assert.Contains(hints, hint => hint.Kind == ChangeHintKind.Changed && hint.Path.Value == "edit.txt");
    }

    [SmbFact]
    public async Task 删除文件_产出_deleted_提示()
    {
        var file = Path.Combine(NasRoot, "gone.txt");
        await File.WriteAllTextAsync(file, "x");

        using var source = NewSource();

        await source.StartAsync(CancellationToken.None);

        File.Delete(file);

        var hints = await CollectAsync(source, h => h.Any(x => x.Kind == ChangeHintKind.Deleted));

        Assert.Contains(hints, hint => hint.Kind == ChangeHintKind.Deleted && hint.Path.Value == "gone.txt");
    }

    [SmbFact]
    public async Task 改名_旧名算删除_新名出现_两种服务端口径都接住()
    {
        var file = Path.Combine(NasRoot, "old.txt");
        var renamed = Path.Combine(NasRoot, "new.txt");
        await File.WriteAllTextAsync(file, "x");

        using var source = NewSource();

        await source.StartAsync(CancellationToken.None);

        File.Move(file, renamed);

        // 改名必须**两边都给**：旧名消失（Deleted）与新名出现，
        // 否则上层会把改名当成「一个文件没了」。
        //
        // 新名那一边，这台 NAS（fnOS，SMB 3.0.2）实测**不是每次都报 RENAMED_NEW**：
        // 有时报 Renamed，有时报 ADDED（随后一条 Changed）—— 两者都是「新名出现了」的提示。
        // 提示只用来置脏，两种口径产物语义完全等价，所以这里两种都接住；
        // 但旧名 Deleted + 新名有提示这两件事必须同时成立（不能只给一边）。
        //
        // 注意：必须**收齐一批**再断言，不能「等到匹配为止就丢掉其余的」——
        // 边等边丢会把同一批里的其它提示丢掉（这正是本用例最初偶发红的原因）。
        var hints = await CollectAsync(
            source,
            h => h.Any(x => x.Kind == ChangeHintKind.Deleted && x.Path.Value == "old.txt")
                && h.Any(x => x.Path.Value == "new.txt" && x.Kind is ChangeHintKind.Renamed or ChangeHintKind.Created));

        Assert.Contains(hints, hint => hint.Kind == ChangeHintKind.Deleted && hint.Path.Value == "old.txt");
        Assert.Contains(
            hints,
            hint => hint.Path.Value == "new.txt" && hint.Kind is ChangeHintKind.Renamed or ChangeHintKind.Created);
    }

    [SmbFact]
    public async Task 子目录里的变化_也收得到_路径带子目录前缀()
    {
        // 真机结论：这台 NAS 的服务端支持递归通知（bWatchSubtree=TRUE）。
        // 递归是服务端行为而不是协议保证，所以这里钉的是「本机实测成立」。
        var sub = Path.Combine(NasRoot, "sub");
        Directory.CreateDirectory(sub);
        _created.Add(sub);

        using var source = NewSource();

        await source.StartAsync(CancellationToken.None);

        await File.WriteAllTextAsync(Path.Combine(sub, "deep.txt"), "x");

        var hints = await CollectAsync(
            source,
            h => h.Any(x => x.Path.Value.Contains("deep.txt", StringComparison.Ordinal)));

        Assert.Contains(
            hints,
            hint => hint.Path.Value.Contains("deep.txt", StringComparison.Ordinal)
                && hint.Path.Value.Contains("sub", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 纪律

    [SmbFact]
    public void 源自报不可信()
    {
        using var source = NewSource();

        // 通知可能不投递、可能合并、可能丢：引擎永远不能靠它推断「没有变化」。
        Assert.False(source.IsReliable);
    }

    [SmbFact]
    public async Task 删除提示只是提示_不构成删除结论_也不要求对账()
    {
        var file = Path.Combine(NasRoot, "temp.txt");
        await File.WriteAllTextAsync(file, "x");

        using var source = NewSource();

        await source.StartAsync(CancellationToken.None);

        File.Delete(file);

        var hints = await CollectAsync(source, h => h.Any(x => x.Kind == ChangeHintKind.Deleted));

        var deleted = hints.First(x => x.Kind == ChangeHintKind.Deleted);

        // 「某个文件没了」只能由完整扫描得出。提示层不许越权。
        Assert.False(deleted.RequiresReconcile);
    }

    [SmbFact]
    public async Task 事件塞不下时_必须产出_overflow_提示_不许静默丢弃()
    {
        using var source = new SmbChangeNotificationSource(new SmbChangeNotificationSourceOptions
        {
            RootPath = NasRoot,

            // 容量 1：第二个事件就塞不下 → 必然溢出。
            QueueCapacity = 1,
        });

        await source.StartAsync(CancellationToken.None);

        // 先造事件、**不消费**：队列塞满后再来的事件只能走溢出路径。
        for (var i = 0; i < 8; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(NasRoot, $"f{i}.txt"), "x");
        }

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (source.DroppedCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(source.DroppedCount > 0, "队列应当溢出（容量 1、8 个事件、无人消费）。");

        var hints = await CollectAsync(source, h => h.Any(x => x.Kind == ChangeHintKind.Overflow));

        var overflow = hints.First(x => x.Kind == ChangeHintKind.Overflow);

        // 溢出的含义是「必须对账」——这是上层强制全量扫描的唯一依据。
        Assert.True(overflow.RequiresReconcile);
    }

    [SmbFact]
    public async Task 源失效_产出_sourceLost_且要求对账()
    {
        // 指向一个不存在的共享：打开目录必然失败 → 整条源失效。
        var server = SmbTestEndpoint.Root!.TrimStart('\\').Split('\\')[0];
        var bogus = $@"\\{server}\filesync-no-such-share-{Guid.NewGuid():N}"[..60];

        using var source = new SmbChangeNotificationSource(new SmbChangeNotificationSourceOptions
        {
            RootPath = bogus,
            ReconnectDelay = TimeSpan.FromMilliseconds(200),
        });

        await source.StartAsync(CancellationToken.None);

        var hints = await CollectAsync(source, h => h.Any(x => x.Kind == ChangeHintKind.SourceLost));

        var lost = hints.First(x => x.Kind == ChangeHintKind.SourceLost);

        // SourceLost = 整条源没了：上层必须立刻全量对账。
        Assert.True(lost.RequiresReconcile);
    }

    [Fact]
    public void 本地路径被明确拒绝_不给用户一个看着在监控其实可能一直丢事件的东西()
    {
        var exception = Assert.Throws<NotSupportedException>(
            () => new SmbChangeNotificationSource(new SmbChangeNotificationSourceOptions
            {
                RootPath = Path.GetTempPath(),
            }));

        Assert.Contains("T3.1", exception.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 接线

    [SmbFact]
    public async Task 变化提示会让监控层置脏_下一轮强制全量()
    {
        // 这是「提示 → 置脏 → 强制对账」整条链路的真机证据。
        var flagDirectory = Path.Combine(Path.GetTempPath(), $"filesync-cn-flag-{Guid.NewGuid():N}"[..36]);
        Directory.CreateDirectory(flagDirectory);
        var flagPath = Path.Combine(flagDirectory, "dirty.json");

        try
        {
            using var source = NewSource();

            await using var monitor = new ChangeMonitor([source], flagPath);
            await monitor.StartAsync(HealthyStartup(), CancellationToken.None);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var running = monitor.RunAsync(cts.Token);

            await File.WriteAllTextAsync(Path.Combine(NasRoot, "dirty-me.txt"), "x");

            var state = await WaitForDirtyAsync(flagPath, cts.Token);

            Assert.True(state.Dirty);
            Assert.Contains("变化提示", state.Reason!, StringComparison.Ordinal);

            cts.Cancel();
            await running;

            Assert.True(monitor.Report.HintCount >= 1);
        }
        finally
        {
            try
            {
                Directory.Delete(flagDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // ---------------------------------------------------------------- 辅助

    private SmbChangeNotificationSource NewSource() => new(new SmbChangeNotificationSourceOptions
    {
        RootPath = NasRoot,
    });

    /// <summary>真机工作目录（没有真机时为 null —— 那些用例会被 <see cref="SmbFactAttribute"/> 跳过）。</summary>
    private string NasRoot => nasRoot.Length == 0
        ? throw new InvalidOperationException("SMB 端点未配置。")
        : nasRoot;

    /// <summary>
    /// 在超时内收集提示；<paramref name="done"/> 满足就收工。
    ///
    /// **必须收齐一批再断言**：提示是流，边等边丢会把同一批里的其它提示丢掉
    /// （服务端把 RENAMED_OLD / RENAMED_NEW 放在同一批里）。
    /// </summary>
    private static async Task<List<ChangeHint>> CollectAsync(
        SmbChangeNotificationSource source,
        Func<List<ChangeHint>, bool> done)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var hints = new List<ChangeHint>();

        try
        {
            await foreach (var hint in source.WatchAsync(cts.Token))
            {
                hints.Add(hint);

                if (done(hints))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 超时：把已经收到的交回去，断言会自己说明问题。
        }

        return hints;
    }

    private static async Task<DirtyFlagState> WaitForDirtyAsync(string flagPath, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var state = await DirtyFlag.ReadAsync(flagPath, ct);

            // Generation > 0：排除掉「文件正在被原子替换、这次没读出来」的保守回退
            // （ReadAsync 读不出来时返回 Dirty=true / Generation=0 / Reason=不可读）。
            // 那是瞬态，等下次轮询就行 —— 否则会把回退当成真正的置脏，Assert Reason 假红。
            if (state is { Dirty: true, Generation: > 0 })
            {
                return state;
            }

            await Task.Delay(50, ct);
        }

        throw new TimeoutException("等待置脏超时。");
    }

    private static StartupSequenceReport HealthyStartup() => new()
    {
        Recovery = new RecoveryReport
        {
            JournalHealthy = true,
            TruncatedBytes = 0,
            PendingOperationCount = 0,
            ResolvedCount = 0,
            RetryableCount = 0,
            ManualRecoveryCount = 0,
            BaseAdvanced = false,
        },
        Cleanup = new TemporaryFileCleanupReport
        {
            ScannedCount = 0,
            TemporaryFileCount = 0,
            DeletedCount = 0,
            QuarantinedCount = 0,
            KeptCount = 0,
            SkippedCount = 0,
            DeletedBytes = 0,
            Truncated = false,
            ReasonCounts = new Dictionary<CleanupReason, int>(),
            Actions = [],
        },
        CleanupExecuted = true,
    };
}
