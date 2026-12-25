using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Storage;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 端点扫描器（v3 同步引擎 §3、v3 低内存存储与扫描架构 §3）。
///
/// 硬约束：
/// 1. **流式、有界内存**：目录逐层推进，任何时刻只持有当前目录的有界缓冲；
///    内存占用与文件总数无关（实验七：100 万文件存活堆约 450 KB）。
/// 2. **扫描结果落盘**：观察结果以小批次写入磁盘索引，完成并校验后才成为该 ScanEpoch 的有效观察结果。
/// 3. **端点故障不得压成「不存在」**：端点不可达时抛端点级错误；
///    子目录失败时该子树标记为未知，整轮扫描标记为不完整，不产生删除候选。
/// 4. **临时文件不是用户文件**：用 TemporaryFileNaming 过滤，否则半截临时文件会被同步出去。
/// 5. **不跟随链接/联接**：避免环路。
/// 6. **USN 不可用时按完整遍历**：本机 USN 读取在阶段 0 全部失败（需管理员权限），
///    因此第一版一律完整遍历子树，不使用「目录 mtime/条目数」跳过任何子树。
/// 7. **中断可续扫**（T1.8）：每完成若干目录就 Flush 索引并原子写 checkpoint；
///    中断后下一轮可以复用已完成子树，但**未完成扫描永远不能证明删除**
///    （v3 低内存存储与扫描架构 §3「扫描进度写入磁盘 ScanCheckpoint；中断后可以重扫未完成目录，
///    但未完成扫描不能证明删除」）。
///
/// 续扫的公开形态（T1.8，完整说明见 <see cref="ScanResumeInfo"/>）：
/// <list type="bullet">
/// <item><see cref="ScanAsync(IFileSystemEndpoint, CancellationToken)"/> 行为不变：
/// 有可用 checkpoint 时自动续扫，没有就全新扫描。</item>
/// <item><see cref="ResumeAsync"/> 是续扫语义的显式入口（无 checkpoint 时仍是全新扫描，
/// 绝不返回「空结果冒充续扫完成」）。</item>
/// <item><see cref="LastResumeInfo"/> 报告上一次扫描是否复用了旧 epoch 的观察（全量扫描时为 null）。</item>
/// </list>
/// 选择「返回 <see cref="ScanResult"/> + 实例属性」而不是「新返回类型的理由」：
/// 上层（Reconciler / Host）已按 <see cref="ScanResult"/> 编排，换返回类型会波及无关模块；
/// 而「本轮是否跨 epoch 复用观察」是一条**独立的诊断信息**，混进 ScanResult 会让
/// IsComplete 的可信度变得含糊。
///
/// IsComplete 的续扫语义：
/// 只有「本轮重新走过的目录全部成功，且被复用的目录在旧 epoch 里也全部成功、
/// 并且没有任何跳过/冲突」时才为 true。复用的子树即使全部成功，也会通过
/// <see cref="ScanResumeInfo.ResumedAcrossEpochs"/> 声明「它们不是当前 epoch 看到的」。
/// </summary>
public sealed class Scanner
{
    /// <summary>失败/冲突/跳过路径明细的保留上限（有界）。</summary>
    internal const int MaxRecordedDirectories = 256;

    private readonly ScanOptions _options;
    private readonly IComparer<ScanEntry> _entryComparer;

    public Scanner(ScanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.MaxEntriesInMemory < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "单目录内存缓冲上限至少为 1。");
        }

        if (options.MaxOpenRuns < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "同时打开的排序段至少为 2。");
        }

        if (options.CheckpointEveryDirectories < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "checkpoint 间隔至少为 1 个目录。");
        }

        if (options.MaxCompletedDirectoriesInCheckpoint < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "checkpoint 已完成目录前缀容量至少为 1。");
        }

        _options = options;
        _entryComparer = new EntryNameComparer(PathOrder.NameComparer(options.NameComparison));
    }

    /// <summary>
    /// 上一次扫描的续扫信息；上一次是完整全量扫描时为 null（T1.8）。
    ///
    /// 「续扫了」不等于「当前 epoch 看到了全部」：调用方必须结合
    /// <see cref="ScanResumeInfo.ResumedAcrossEpochs"/> 判断能否产生删除候选。
    /// </summary>
    public ScanResumeInfo? LastResumeInfo { get; private set; }

    /// <summary>checkpoint 文件路径（与索引同目录：<c>&lt;IndexDirectory&gt;/scan.ckpt</c>）。</summary>
    public string CheckpointPath => Path.Combine(_options.IndexDirectory, "scan" + ScanCheckpoint.FileExtension);

    /// <summary>
    /// 上一轮**完整**扫描索引的保留名（重命名识别要拿它做对比）。
    ///
    /// 落在**子目录** <c>previous/</c> 里，而不是与本轮索引同级：
    /// <list type="bullet">
    /// <item><c>StateArtifactPruner</c> 只把 <c>scans/</c> 顶层（或 <c>scans/spill/</c>）的文件
    /// 认成扫描产物，放进子目录就不会被当成「上一轮遗留的扫描索引」清掉；</item>
    /// <item>「每侧只剩本轮那一份索引」这条既有不变量（StatePruneTests 守着）也能继续成立。</item>
    /// </list>
    /// </summary>
    public const string PreviousIndexDirectoryName = "previous";

    /// <summary>上一轮索引的文件名（固定名字：本轮无从得知上一轮叫什么）。</summary>
    public const string PreviousIndexFileName = "previous.idx";

    /// <summary>上一轮完整索引的绝对路径（不存在 = 没有可比对象，例如第一次扫描）。</summary>
    public string PreviousIndexPath =>
        Path.Combine(_options.IndexDirectory, PreviousIndexDirectoryName, PreviousIndexFileName);

    /// <summary>
    /// 扫描一个端点，返回扫描结果。扫描结果同时落盘为排序索引。
    ///
    /// 如果存在与本端点匹配的 checkpoint（同一端点、根身份、名称比较规则、扫描器版本），
    /// 并且部分索引可读且与 checkpoint 尺寸一致，则**自动续扫**；
    /// 任何一项不满足都退化成全新全量扫描。
    /// </summary>
    /// <exception cref="EndpointException">
    /// 根目录不可枚举或端点不可用时抛出。绝不能返回一个「空目录」冒充成功。
    /// </exception>
    public async Task<ScanResult> ScanAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        return await RunAsync(endpoint, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 明确按「续扫」语义扫描（T1.8）。
    ///
    /// 与 <see cref="ScanAsync(IFileSystemEndpoint, CancellationToken)"/> 的区别只在意图标注：
    /// 没有可用 checkpoint 时这里是**全新全量扫描**，绝不返回「空结果冒充续扫完成」。
    /// 结果与 <see cref="LastResumeInfo"/> 一起描述最近一次扫描。
    /// </summary>
    public async Task<ScanResult> ResumeAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        return await RunAsync(endpoint, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- 扫描主流程

    private async Task<ScanResult> RunAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
    {
        var epoch = new ScanEpoch
        {
            Id = Guid.NewGuid(),
            EndpointId = endpoint.Descriptor.EndpointId,
            StartedAtUtc = DateTimeOffset.UtcNow,
            ScannerVersion = _options.ScannerVersion,
        };

        Directory.CreateDirectory(_options.IndexDirectory);
        Directory.CreateDirectory(_options.SpillDirectory);

        var indexPath = Path.Combine(_options.IndexDirectory, $"scan-{epoch.Id:N}.idx");
        var checkpointPath = CheckpointPath;

        // 上一轮的 checkpoint 一旦被本轮读取就必须删掉：否则本轮再次中断时，
        // 磁盘上会同时存在新旧两份「已完成目录」，续扫逻辑会互相污染。
        var resumePlan = _options.ResumeEnabled
            ? await TryBuildResumePlanAsync(endpoint, checkpointPath, ct).ConfigureAwait(false)
            : null;

        ScanCheckpoint.Delete(checkpointPath);
        DeleteStaleTempIndexes(indexPath);

        var state = new RunState(resumePlan, _options.MaxCompletedDirectoriesInCheckpoint, _options.NameComparison)
        {
            RootIdentity = endpoint.Descriptor.RootIdentity,
        };
        var run = new RunContext(this, epoch, indexPath, checkpointPath, state, resumePlan);

        // 开始前就被取消：根本没有任何观察，不要留下任何产物（空索引会被当成续扫线索）。
        ct.ThrowIfCancellationRequested();

        try
        {
            await run.ExecuteAsync(endpoint, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 取消或异常：已经产生的观察必须留成可续扫的 checkpoint + 部分索引（T1.8 的核心承诺）。
            // 但如果一条记录都没写出去，就没有任何值得复用的东西：删掉空产物，保持索引目录干净。
            var status = ex is OperationCanceledException
                ? ScanIndexFormat.PartialStatusCancelled
                : ScanIndexFormat.PartialStatusFailed;

            await run.SealAsync(status).ConfigureAwait(false);
            LastResumeInfo = resumePlan is null ? null : state.BuildResumeInfo(run.DiscardedEntryCount);
            throw;
        }

        LastResumeInfo = resumePlan is null ? null : state.BuildResumeInfo(run.DiscardedEntryCount);

        // 能走到这里，说明这一轮**跑完了**（每个目录都被决策过：要么枚举成功，要么枚举失败）。
        //
        // 三种结局必须严格区分（T1.8）：
        // 1. 完整扫描：发布完成索引，删掉 checkpoint；
        // 2. 中断（异常/取消）：在这里之前就抛出并封存了可续扫的部分索引 + checkpoint；
        // 3. 跑完但仍有目录读不到：仍然发布完成索引（它如实包含「本轮观察到的内容」），
        //    IsComplete = false 已经阻断一切删除结论 —— 未观察的子树里的路径根本不在索引里，
        //    绝不可能变成删除候选。此时 checkpoint 必须删掉：它不是「已观察」的替代品，
        //    留着只会让下一轮误以为还有半截工作要接着做（v3 低内存存储与扫描架构 §3）。
        ScanCheckpoint.Delete(checkpointPath);

        // 把**本轮**的完整索引记成「下一轮的上一轮」，供重命名识别对比。
        //
        // 为什么在这里（跑完之后）而不是开扫之前：索引文件名每轮唯一，但「上一轮叫什么」
        // 只有跑完才知道 —— 开扫之前去动索引目录会把**别的调用方**刚扫完正要读的那份改走
        // （判定层在本轮结束后立刻读 IndexPath）。所以等这一轮的 IndexPath 发布之后，
        // 再复制一份固定名字。
        //
        // 为什么是复制而不是移动：本轮的 IndexPath 仍然要交给判定层读（Reconciler 按它取全量条目），
        // 移动会让调用方拿到一个不存在的路径。
        //
        // 失败一律降级（不保留、不抛）：重命名识别是优化，不是正确性前提。
        if (state.IsComplete)
        {
            PreservePreviousIndex(indexPath);
        }

        return new ScanResult
        {
            Epoch = epoch with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Confidence = state.IsComplete ? ObservationConfidence.Complete : ObservationConfidence.Incomplete,
            },
            EndpointId = endpoint.Descriptor.EndpointId,
            RootIdentity = endpoint.Descriptor.RootIdentity,
            Capabilities = endpoint.Descriptor.Capabilities,
            IsComplete = state.IsComplete,
            HasAccessErrors = state.HasAccessErrors,
            HasPermissionErrors = state.HasPermissionErrors,
            HasSkippedPaths = state.HasSkippedPaths,
            FailedDirectories = state.FailedDirectories,
            FailedDirectoryCount = state.FailedDirectoryCount,
            ObservedEntryCount = state.EntryCount,
            ObservedFileCount = state.FileCount,
            ObservedDirectoryCount = state.DirectoryCount,
            ObservedTotalBytes = state.TotalBytes,
            TemporaryFileCount = state.TemporaryFileCount,
            IndexPath = indexPath,
            ConflictedPaths = state.ConflictedPaths,
            SkippedPaths = state.SkippedPaths,
            SkippedPathCount = (int)state.SkippedPathCount,
            TraversalMode = ScanTraversalMode.FullTraversal,
            Duration = DateTimeOffset.UtcNow - epoch.StartedAtUtc,
        };
    }

    /// <summary>
    /// 把这一轮的**完整**扫描索引复制成 <see cref="PreviousIndexFileName"/>（重命名识别用）。
    ///
    /// 纪律：
    /// <list type="number">
    /// <item><b>只保留完整索引</b>：调用方只在 <c>state.IsComplete</c> 时进来，
    /// 部分索引不是「这一轮的观察」，拿它比会把没扫完的路径当成「消失了」；</item>
    /// <item><b>只留最近的一份</b>：固定名字覆盖写，永远只有一份可比对象；</item>
    /// <item><b>复制而不是移动</b>：本轮的 IndexPath 还要交给判定层读。</item>
    /// </list>
    ///
    /// 失败一律降级（不保留、不抛）：下一轮认不出重命名，等于退化成删除 + 新建。
    /// </summary>
    private void PreservePreviousIndex(string currentIndexPath)
    {
        var preserved = PreviousIndexPath;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preserved)!);

            // 先复制到临时名再改名：中途被打断也不会留下一份半截的「上一轮索引」。
            var temp = preserved + ".tmp";
            SafeDelete(temp);
            File.Copy(currentIndexPath, temp, overwrite: true);
            File.Move(temp, preserved, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or NotSupportedException)
        {
            SafeDelete(preserved);
            SafeDelete(preserved + ".tmp");
        }
    }

    /// <summary>
    /// 清理上一轮中断时留下的临时索引（<c>scan-*.idx.tmp</c>）。
    /// 只删本扫描器自己产生的命名，不碰用户文件。
    /// </summary>
    private void DeleteStaleTempIndexes(string currentIndexPath)
    {
        if (!Directory.Exists(_options.IndexDirectory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(_options.IndexDirectory, "scan-*.idx.tmp"))
        {
            SafeDelete(file);
        }

        SafeDelete(currentIndexPath + ".tmp");
    }

    internal static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响正确性：这些中转文件不会被当成有效索引。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 续扫计划

    /// <summary>
    /// 判断磁盘上的 checkpoint 能不能用来续扫，并把它翻译成 <see cref="ScanResumePlan"/>。
    ///
    /// 任何一项不满足都返回 null（= 全新全量扫描），并且不删 checkpoint
    /// （由调用方统一删除，避免「读失败但残留」的状态被下一轮捡起来）：
    /// <list type="number">
    /// <item>checkpoint 可读且 schema 版本可识别；</item>
    /// <item>端点标识、根目录身份、名称比较规则、扫描器版本全部一致；</item>
    /// <item>部分索引可读、是部分索引（不是已完成索引）、epoch 与 checkpoint 一致，
    /// 并且记录数与 checkpoint 记录的条目数相同（尺寸不一致 = 两侧不是同一次中断，索引不可信）；</item>
    /// <item>部分索引的记录按前序遍历序**递增**（中断可能停在半条记录上，但已刷盘的记录必须有序，
    /// 否则前缀语义不成立）；</item>
    /// <item>有已完成目录前缀或未完成目录栈（完全没有进度的 checkpoint 不值得续扫）。</item>
    /// </list>
    /// </summary>
    private async Task<ScanResumePlan?> TryBuildResumePlanAsync(
        IFileSystemEndpoint endpoint,
        string checkpointPath,
        CancellationToken ct)
    {
        var data = await ScanCheckpoint.ReadAsync(checkpointPath, ct).ConfigureAwait(false);
        if (data is null)
        {
            return null;
        }

        if (!string.Equals(data.EndpointId, endpoint.Descriptor.EndpointId, StringComparison.Ordinal)
            || !string.Equals(data.RootIdentity, endpoint.Descriptor.RootIdentity, StringComparison.Ordinal)
            || !string.Equals(data.ScannerVersion, _options.ScannerVersion, StringComparison.Ordinal))
        {
            return null;
        }

        // 排除规则变了就不能续扫：旧观察里被剪掉的子树，在新规则下可能不再被剪掉，
        // 拿旧观察续扫会把「本轮没观察到」当成「它不存在了」→ 删除结论。
        if (!string.Equals(data.ExcludeSignature, _options.Excludes.Signature(), StringComparison.Ordinal))
        {
            return null;
        }

        var storedComparison = ScanIndexFormat.FromWireName(data.NameComparison);
        if (storedComparison != _options.NameComparison)
        {
            return null;
        }

        if (data.CompletedDirectoryCount < 1 || data.CompletedDirectoryPrefix.Count < 1)
        {
            return null;
        }
        // 根目录没有完成过：确认被中断目录的根身份之前，无法保证复用前缀仍然有效。
        if (data.PendingFrames.Count > 0)
        {
            var rootFrame = data.PendingFrames[0];
            if (!string.IsNullOrEmpty(rootFrame.Directory))
            {
                return null;
            }
        }

        var partialIndexPath = Path.Combine(_options.IndexDirectory, data.PartialIndexFileName);
        if (!File.Exists(partialIndexPath))
        {
            return null;
        }

        long partialCount;
        try
        {
            using var reader = ScanIndexReader.Open(partialIndexPath, requireOrdered: true, nameComparison: _options.NameComparison);

            // 部分尾在文件末尾：必须先读完记录才能知道它是不是部分索引。
            if (reader.Header.EpochId != data.EpochId || !reader.Header.IsResumable)
            {
                return null;
            }

            partialCount = await CountEntriesAsync(reader, ct).ConfigureAwait(false);

            if (!reader.IsPartial || reader.IsVerified || reader.FooterEntryCount != partialCount)
            {
                return null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            // 部分索引不可用：只能整轮重扫。
            return null;
        }

        // 尺寸必须与 checkpoint 完全一致：否则 checkpoint 描述的「已完成目录」与实际落盘记录对不上。
        // checkpoint 是「先刷索引、再写 checkpoint」，因此两者应当严格相等；
        // 不相等只能说明其中一份被外力改动或写坏，此时不能拿它去省枚举。
        if (partialCount != data.ObservedEntryCount)
        {
            return null;
        }

        var prefix = data.CompletedDirectoryPrefix;

        // 前缀必须有序（读取端已校验索引有序，这里再校验前缀本身，防止被改坏的文件）。
        for (var i = 1; i < prefix.Count; i++)
        {
            if (!ScanCheckpoint.TryParseDirectory(prefix[i - 1], out var previous)
                || !ScanCheckpoint.TryParseDirectory(prefix[i], out var current)
                || PathOrder.Compare(previous, current, _options.NameComparison) >= 0)
            {
                return null;
            }
        }

        // 可整体复用的子树：前缀里「子树已经走完」的那些目录。
        //
        // 前缀是按前序遍历序连续追加的，所以「D 的子树走完了」等价于：
        // **前缀的最后一项已经跳出了 D 的子树**（不再是 D 自身或它的子孙）。
        //
        // 不能只看「D 的后一项」：D 可能有多个子项（D/x、D/y），后一项很可能还在 D 里面，
        // 而 D 真正的最后一个子项早已越过。只看后一项会漏掉 a/b 这种「有兄弟子目录」的路径。
        //
        // 也不能「末项永不算」：被打断的目录根本不在前缀里，前缀末项往往是它前面
        // 那个已经完全枚举成功的兄弟分支（如 a/b2）——把它排除掉就等于白丢一段完成的工作。
        // 真正的「不完整」由下面的 interruptedChain / retryDirectories 过滤负责。
        var subtreeRoots = new List<RelativePath>();
        var parsedPrefix = new List<RelativePath>(prefix.Count);
        foreach (var item in prefix)
        {
            if (!ScanCheckpoint.TryParseDirectory(item, out var directory))
            {
                return null;
            }

            parsedPrefix.Add(directory);
        }

        for (var i = 0; i < parsedPrefix.Count; i++)
        {
            var candidate = parsedPrefix[i];
            var last = parsedPrefix[^1];

            // 根目录永远是祖先，不能整棵跳过（那样等于什么都不扫）。
            // 末项落在 candidate 子树内部（且不是它自己）→ 子树没走完，不能复用。
            // last == candidate 说明它是叶子或者最后一个子目录没跑完，但它自己的子项集合已经定完了，可以复用。
            if (candidate.IsRoot || last.IsUnder(candidate))
            {
                continue;
            }

            subtreeRoots.Add(candidate);
        }

        // 被打断目录的身份复核：fileId 可用时必须是同一个目录（端点重置/重建目录 → 不能复用）。
        if (!VerifyPendingDirectoryIdentity(data))
        {
            return null;
        }

        // 栈顶帧就是「被打断的地方」：被打断目录的子项只写了一部分，因此**它这一整层都要重走**。
        //
        // 要区分两种「有未完成目录」的情形（T1.8 DoD）：
        // 1. 上一轮被中断（异常/取消）：栈是活的、栈顶帧就是被打断的目录；
        // 2. 上一轮跑完但有目录枚举失败：栈已经空了，PendingFrames 全是我们记下的失败目录。
        //    它们不是在「继续」上一轮的遍历，必须整棵重走 —— 这些子树上一轮根本没读到里面，
        //    里面有什么本轮完全不知道（未观察到 ≠ 不存在）。
        var retryDirectories = new List<RelativePath>();
        var interruptedChain = new List<RelativePath>();

        if (data.PendingFrames.Count > 0)
        {
            if (data.Interrupted)
            {
                if (!ScanCheckpoint.TryParseDirectory(data.PendingFrames[^1].Directory, out var interrupted))
                {
                    return null;
                }

                // 被打断目录的祖先链全部不参与子树跳过：它们本轮会重新枚举并重新产出子项，
                // 如果其中某一层被整体跳过，新产出的子项就会被旧索引的顺序拆散（不再前序）。
                // 被打断目录自身也要重走：它的子项只写了一部分，剩下的必须重新观察。
                var ancestor = interrupted;
                while (!ancestor.IsRoot)
                {
                    interruptedChain.Add(ancestor);
                    ancestor = ancestor.Parent;
                }

                interruptedChain.Reverse();

                // 中断点以下的目录（被打断目录的祖先）本轮必然重走，它们的旧记录会被本轮覆盖。
                for (var i = 1; i < data.PendingFrames.Count - 1; i++)
                {
                    if (ScanCheckpoint.TryParseDirectory(data.PendingFrames[i].Directory, out var pending))
                    {
                        retryDirectories.Add(pending);
                    }
                }
            }
            else
            {
                foreach (var frame in data.PendingFrames)
                {
                    if (!ScanCheckpoint.TryParseDirectory(frame.Directory, out var retry))
                    {
                        return null;
                    }

                    if (!retry.IsRoot)
                    {
                        retryDirectories.Add(retry);
                    }
                }
            }
        }

        // 上一轮枚举失败的目录必须全部重走。
        //
        // 它们的记录可能「看起来完整」（目录项已写入、只是子树没读到），光看旧索引是分不出
        // 「里面真的是空的」还是「里面根本没读到」的 —— 后者一旦被当成真实观察，
        // 就会把整棵子树判成删除候选。未观察到 ≠ 不存在，这类目录一律不得复用。
        foreach (var failed in data.FailedDirectories)
        {
            if (!ScanCheckpoint.TryParseDirectory(failed, out var failedDirectory) || failedDirectory.IsRoot)
            {
                return null;
            }

            retryDirectories.Add(failedDirectory);
        }

        // 只保留真正可以整体跳过的子树：
        // 被打断的目录链（本轮要重走）与失败目录（本轮要补扫）都不能复用，
        // 否则会出现「复用了上一轮没看全的子树」这种漏项。
        var reusable = new List<RelativePath>();
        foreach (var candidate in subtreeRoots)
        {
            if (IsOnChain(candidate, interruptedChain) || IsUnderAny(candidate, retryDirectories))
            {
                continue;
            }

            reusable.Add(candidate);
        }

        // 归并边界：这里之前的旧记录原样保留，从这里起整段换成新记录。
        //
        // 必须落在「被中断目录的父目录」，理由有两条：
        // 1. 父目录在旧索引里已经存在，本轮会重写它 —— 从更靠后的位置接，就会把同一条路径写两遍；
        // 2. 被打断目录自己可能连一次枚举都没返回（枚举第一次就抛错），此时旧索引里也没有它的子项，
        //    只有从父目录重走，才既补齐了目录项、又把「没看全」的状态清干净。
        // 代价是父目录的前几个子项会被重写一遍 —— 这是有意的：重走的目录本就要重写。
        RelativePath? boundary = null;
        if (interruptedChain.Count > 0)
        {
            boundary = interruptedChain[^1];
        }

        // 第二批复用候选：旧索引里「整棵子树都落在边界之前」的目录。
        //
        // 这些目录自己还没轮到枚举（上一轮在它之前就被打断了），不在已完成的目录前缀里，
        // 但它们的名字与全部内容都已经由父目录的枚举写进了旧索引 —— 跳过去既省枚举又不会漏项。
        // 判据完全来自磁盘上的旧索引，不依赖任何内存中的树：只要它的最后一条子孙记录
        // 仍严格早于边界，整棵子树就是完整的。
        if (boundary is { } mergeBoundary && File.Exists(partialIndexPath))
        {
            foreach (var extra in await FindCompleteSubtreesBeforeAsync(
                partialIndexPath, mergeBoundary, ct).ConfigureAwait(false))
            {
                if (IsOnChain(extra, interruptedChain) || IsUnderAny(extra, retryDirectories))
                {
                    continue;
                }

                if (!IsUnderAny(extra, reusable) && !IsUnderAny(extra.Parent, reusable))
                {
                    reusable.Add(extra);
                }
            }

            // IsReusableSubtree 的判定与顺序无关，但保持前序序便于调试与诊断。
            reusable.Sort((left, right) => PathOrder.Compare(left, right, _options.NameComparison));
        }

        // checkpoint 记录的是「端点枚举真正返回过的最后一个目录」。
        // 它用来交叉校验 checkpoint 里的帧与索引进度是否同源：
        // 最后枚举成功的目录必须排在归并边界**之前**（前序序），
        // 因为边界及之后的内容是本轮要重写的、上一轮不可能已经枚举完整。
        //
        // 注意不能用相等去卡：被打断的是 d，而最后枚举成功的是它前面的兄弟分支 a/b2，
        // 二者并不相等。要求相等会把合法的 checkpoint 全部判为不可信（续扫直接失效）。
        if (!string.IsNullOrEmpty(data.LastEnumeratedDirectory))
        {
            if (!ScanCheckpoint.TryParseDirectory(data.LastEnumeratedDirectory, out var enumerated))
            {
                return null;
            }

            if (boundary is { } expected
                && enumerated != expected
                && !expected.IsUnder(enumerated)
                && PathOrder.Compare(enumerated, expected, _options.NameComparison) > 0)
            {
                return null;
            }
        }

        return new ScanResumePlan
        {
            CompletedPrefix = prefix,
            CompletedDirectoryCount = data.CompletedDirectoryCount,
            PreviousEpochId = data.EpochId,
            RetryDirectories = retryDirectories,
            BaseEntryCount = data.ObservedEntryCount,
            PreviousIndexPath = partialIndexPath,
            ReusableSubtrees = reusable,
            DiscardFrom = null,
            DiscardTo = null,
            InterruptedChain = interruptedChain,
            MergeBoundary = boundary,
            FileCount = data.FileCount,
            DirectoryCount = data.DirectoryCount,
            TotalBytes = data.TotalBytes,
            TemporaryFileCount = data.TemporaryFileCount,
            SkippedPathCount = data.SkippedPathCount,
            FailedDirectoryCount = data.FailedDirectoryCount,
            HasAccessErrors = data.HasAccessErrors,
            HasPermissionErrors = data.HasPermissionErrors,
            HasSkippedPaths = data.HasSkippedPaths,
            ConflictedPaths = data.ConflictedPaths,
            SkippedPaths = data.SkippedPaths,
            FailedDirectories = data.FailedDirectories,
        };
    }

    private static bool IsOnChain(RelativePath candidate, IReadOnlyList<RelativePath> chain)
    {
        foreach (var item in chain)
        {
            if (item == candidate || item.IsUnder(candidate) || candidate.IsUnder(item))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnderAny(RelativePath candidate, IReadOnlyList<RelativePath> roots)
    {
        foreach (var root in roots)
        {
            if (root == candidate || root.IsUnder(candidate) || candidate.IsUnder(root))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 从旧部分索引里找出「整棵子树都严格早于 <paramref name="boundary"/>」的目录。
    ///
    /// 旧索引是按前序遍历序写的，所以一个目录的子树完不完整，完全看磁盘上的事实：
    /// 它的所有子孙记录都连续排在它后面。这里用一个小栈做前序扫描，
    /// 只在「新记录不再是当前候选的后代」时才结算候选 —— 栈深 = 目录深度，不随条目数增长。
    /// </summary>
    private static async Task<List<RelativePath>> FindCompleteSubtreesBeforeAsync(
        string indexPath,
        RelativePath boundary,
        CancellationToken ct)
    {
        var complete = new List<RelativePath>();

        // 待结算的候选（自下而上的前序栈）。
        var pending = new Stack<RelativePath>();

        try
        {
            using var reader = ScanIndexReader.Open(indexPath, requireOrdered: true);

            await foreach (var entry in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
            {
                if (PathOrder.Compare(entry.Path, boundary, StringComparison.Ordinal) >= 0)
                {
                    break;
                }

                if (!entry.IsDirectory)
                {
                    continue;
                }

                // 新记录已跳出栈顶候选的子树 → 栈顶候选的子树完整结束了。
                while (pending.Count > 0 && !entry.Path.IsUnder(pending.Peek()))
                {
                    complete.Add(pending.Pop());
                }

                pending.Push(entry.Path);
            }

            // 扫描结束时仍在栈上的候选也一样完整（它们的子孙都已经落盘到边界之前）。
            while (pending.Count > 0)
            {
                complete.Add(pending.Pop());
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            // 旧索引读不动：不复用任何子树（退化成重走），绝不拿半份数据去省枚举。
            return [];
        }

        return complete;
    }

    /// <summary>
    /// 复核 checkpoint 里未完成目录的身份。
    ///
    /// 当前只做路径级校验：checkpoint 里的每一帧都必须是合法相对路径（根帧是空串）。
    /// 端点级身份（fileId）比对留给后续版本：目录自身的 fileId 需要额外的定点元数据查询，
    /// 很多端点不支持，而路径不存在时随后的枚举会自然把该子树标记为失败（扫描仍然正确，只是不复用）。
    /// </summary>
    private static bool VerifyPendingDirectoryIdentity(ScanCheckpointData data)
    {
        foreach (var frame in data.PendingFrames)
        {
            if (!ScanCheckpoint.TryParseDirectory(frame.Directory, out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>统计索引条目数（流式，不物化）。</summary>
    private static async Task<long> CountEntriesAsync(ScanIndexReader reader, CancellationToken ct)
    {
        var count = 0L;
        await foreach (var _ in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
        {
            count++;
        }

        return count;
    }
    // ---------------------------------------------------------------- 一次扫描的运行上下文

    /// <summary>
    /// 一次扫描的运行上下文：持有写入器、状态、checkpoint 节奏，并负责「续扫 → 归并 → 发布」的收尾。
    ///
    /// 三种结局在这里分工（T1.8）：
    /// <list type="bullet">
    /// <item><see cref="ExecuteAsync"/> 正常返回 = 每个目录都被决策过 → 发布完成索引；</item>
    /// <item>异常/取消穿过 <see cref="ExecuteAsync"/> → <see cref="SealAsync"/> 封存部分索引并写 checkpoint；</item>
    /// <item>「跑完但仍有目录读不到」不是中断：仍然发布完成索引，只是 IsComplete = false，
    /// checkpoint 由调用方删除（它不是「已观察」的替代品）。</item>
    /// </list>
    /// </summary>
    private sealed class RunContext
    {
        private readonly Scanner _scanner;
        private readonly ScanEpoch _epoch;
        private readonly string _indexPath;
        private readonly string _checkpointPath;
        private readonly RunState _state;
        private readonly ScanResumePlan? _resumePlan;
        private readonly Stack<Frame> _stack = new();

        private ScanIndexWriter? _writer;
        private List<ScanCheckpointFrame>? _capturedFrames;

        private long _directoriesSinceCheckpoint;
        private string _lastCompletedDirectory = string.Empty;

        /// <summary>
        /// 最近一个**端点枚举真正返回过**的目录（前序遍历序）。
        ///
        /// 被打断目录自己如果连一次枚举都没返回（例如它的枚举第一次就抛错），
        /// 旧索引里也就没有它的任何子项；此时续扫必须回过头重走它的父目录，
        /// 否则「被中断目录及其后」的旧记录会被原样带进新索引（报告与去重都会失真）。
        /// 只存一条字符串，与文件数量无关。
        /// </summary>
        private string _lastEnumerated = string.Empty;

        private bool _indexPublished;

        /// <summary>被打断目录（= 本轮第一条新记录的父目录）在 DFS 里的「父指针」，按路径惰性记录。</summary>
        private readonly Dictionary<string, string> _frameParents = new(StringComparer.Ordinal);

        public RunContext(
            Scanner scanner,
            ScanEpoch epoch,
            string indexPath,
            string checkpointPath,
            RunState state,
            ScanResumePlan? resumePlan)
        {
            _scanner = scanner;
            _epoch = epoch;
            _indexPath = indexPath;
            _checkpointPath = checkpointPath;
            _state = state;
            _resumePlan = resumePlan;
        }

        /// <summary>本轮从旧索引里丢弃的残留记录数（续扫时被覆盖或被重走的那部分）。</summary>
        public int DiscardedEntryCount { get; private set; }

        /// <summary>本轮是否有值得续扫的观察（写出去过至少一条记录）。</summary>
        public bool HasProgress => _state.EntryCount > 0;

        /// <summary>
        /// 走完一整轮：发布最终索引。
        ///
        /// 无论本轮是否所有目录都读得到，都会发布一份**完成索引** —— 它如实包含「本轮观察到的内容」。
        /// 未观察的子树里有什么，索引里就没有什么，于是它们绝不可能变成删除候选；
        /// 这比「保留一份半成品索引」更安全，也更符合读取端的期待（完成索引才有校验和）。
        /// </summary>
        public async Task ExecuteAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
        {
            await WalkAsync(endpoint, ct).ConfigureAwait(false);
            await PublishAsync(ct).ConfigureAwait(false);
        }

        /// <summary>中断收尾：把部分索引封存成可读形态，并写一份自洽的 checkpoint。</summary>
        public async Task SealAsync(int status)
        {
            if (_writer is not null && !_indexPublished)
            {
                try
                {
                    // 先把已缓存的批次落盘：EntryCount 只统计已落盘记录，
                    // 不刷批次的话「已扫过若干条目」的中断会被当成「一条观察都没有」。
                    await _writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    await _writer.SealPartialAsync(status, CancellationToken.None).ConfigureAwait(false);
                    _state.ObservedEntryCount = _writer.EntryCount;
                }
                catch (IOException)
                {
                    // 封存失败只影响「能不能续扫」，不改变「本轮已经中断」这个事实。
                }
            }

            // 必须在刷批次之后判断：批次未落盘时 EntryCount 仍为 0。
            var hasProgress = _writer is not null && _writer.EntryCount > 0;

            // 中断时栈上的帧就是「未完成目录」：必须在清理之前快照下来，
            // 否则 checkpoint 里会丢掉 pending 帧（下一轮无法定位被打断的目录）。
            if (_stack.Count > 0)
            {
                CapturePendingFrames();
            }

            foreach (var frame in _stack)
            {
                await frame.DisposeAsync().ConfigureAwait(false);
            }

            _stack.Clear();

            if (hasProgress)
            {
                // 中断可能发生在「某一帧还没入栈」时（例如根目录枚举就失败，或者子目录建帧失败）：
                // 此时栈已经空了，但 checkpoint 必须仍能表达「从根开始、被打断的是哪里」。
                // 没有根帧的 checkpoint 会被续扫逻辑判为不可信（复用前缀无从校验），整份观察就白白丢掉。
                _capturedFrames ??= [];

                if (_capturedFrames.Count == 0 || !string.IsNullOrEmpty(_capturedFrames[0].Directory))
                {
                    _capturedFrames.Insert(0, new ScanCheckpointFrame { Directory = string.Empty });
                }

                // 只有根帧：被打断的就是根目录自己（再也没有更深的帧可指）。
                // 补一条重复的根帧，语义与「正在枚举根目录时被打断」完全一致。
                if (_capturedFrames.Count == 1)
                {
                    _capturedFrames.Add(_capturedFrames[0] with { });
                }

                await WriteCheckpointAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                // 一条观察都没落盘：续扫也无从下手，把空产物清掉，绝不留下「假进度」。
                ScanCheckpoint.Delete(_checkpointPath);
                Scanner.SafeDelete(_indexPath);
            }

            _writer?.Dispose();
            _writer = null;
        }

        // ------------------------------------------------------------ 遍历

        private async Task WalkAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
        {
            _frameParents[string.Empty] = string.Empty;

            // 根目录的失败要当端点级错误抛出，因此它的枚举留在第一次访问时同步完成：
            // WalkAsync 里没有 try 兜住 BuildFrameAsync，异常会直接冒到 RunAsync。
            _stack.Push(new Frame(RelativePath.Root));

            try
            {
                while (_stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    var frame = _stack.Peek();

                    // 目录的枚举是一次做完的：条目先全部进排序段，再按序吐出来。
                    // 所以「第一次访问 Enumerator」就等于「枚举已经结束」，子项集合从此确定，
                    // 可以安全地把它记进 checkpoint —— 哪怕紧接着就在某个子目录上被打断。
                    if (!frame.Enumerated)
                    {
                        await BuildFrameAsync(endpoint, frame, ct).ConfigureAwait(false);
                    }

                    var enumerator = frame.Enumerator(ct);

                    bool moved;
                    var failed = false;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (EndpointException ex)
                    {
                        // 枚举中途失败：只影响这个目录，其余部分继续扫描。
                        _state.OnDirectoryFailure(frame.Directory, ex.Kind);
                        moved = false;
                        failed = true;
                    }

                    if (!moved)
                    {
                        await PopFrameAsync(frame, failed, ct).ConfigureAwait(false);
                        continue;
                    }

                    var entry = enumerator.Current;

                    // 名称冲突：同一目录下比较键相同但原始名称不同。
                    // 名称冲突优先于一切判定，必须停止该路径的自动写入。
                    if (frame.PreviousName is { } previousName
                        && string.Equals(previousName, entry.Path.Name, _scanner._options.NameComparison)
                        && !string.Equals(previousName, entry.Path.Name, StringComparison.Ordinal))
                    {
                        _state.OnNameConflict(frame.Directory);
                    }

                    frame.PreviousName = entry.Path.Name;

                    await EnsureWriterAsync(ct).ConfigureAwait(false);

                    await _writer!.WriteAsync(entry, ct).ConfigureAwait(false);
                    _state.OnEntry(entry);
                    frame.ProducedChildCount++;

                    if (!entry.IsDirectory)
                    {
                        continue;
                    }

                    // ★ 被排除且**规则覆盖整棵子树**的目录：不再枚举它。
                    //
                    // 只有目录前缀规则才能剪枝（普通规则只匹配那一个路径，
                    // 它下面的子项并不在排除范围内 —— 剪掉它们会让子项「凭空消失」，
                    // 而消失会被判定成「另一侧删了它」→ 删除结论）。
                    if (entry.IsExcluded && _scanner._options.Excludes.CoversSubtree(entry.Path))
                    {
                        continue;
                    }

                    // 旧 epoch 已完成子树不重新枚举（T1.8 的 DoD「已完成子树不重复枚举」）：
                    // 目录项本身仍然写入（父目录的观察必须完整，计数也才对得上），
                    // 但不再枚举它的子树 —— 那些子项已经在旧段的索引里。
                    if (_resumePlan is not null && _resumePlan.IsReusableSubtree(entry.Path))
                    {
                        await ReuseSubtreeAsync(entry, ct).ConfigureAwait(false);
                        _state.OnDirectoryCompleted(entry.Path);
                        continue;
                    }

                    var child = new Frame(entry.Path);
                    _frameParents[entry.Path.Value] = frame.Directory.Value;
                    _stack.Push(child);
                }
            }
            finally
            {
                // 异常或取消时也必须清理排序段文件（帧的 Dispose 是幂等的）。
                foreach (var frame in _stack)
                {
                    await frame.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 把当前栈（根 → 栈顶）快照到 checkpoint 待写列表。
        ///
        /// 最后两帧是「被打断的地方」：栈顶帧 = 被打断目录的最后一段祖先链，
        /// 它后面再追加一帧表示「被打断的是它自己还没枚举完的子项」。
        /// 续扫据此判断「被打断目录及其祖先本轮必须重走」（见 <see cref="ScanResumePlan.InterruptedChain"/>）。
        /// </summary>
        private void CapturePendingFrames()
        {
            var frames = new List<ScanCheckpointFrame>(_stack.Count + 1);
            var buffer = new List<Frame>(_stack.Count);

            foreach (var frame in _stack)
            {
                buffer.Add(frame);
            }

            // Stack<T> 的枚举顺序是「栈顶 → 栈底」，checkpoint 需要根 → 栈顶。
            for (var i = buffer.Count - 1; i >= 0; i--)
            {
                frames.Add(new ScanCheckpointFrame
                {
                    Directory = buffer[i].Directory.Value,
                    DirectoryFileId = buffer[i].DirectoryFileId,
                    ProducedChildCount = buffer[i].ProducedChildCount,
                });
            }

            // 被打断的就是栈顶这一层：追溯记录表示「它自己的子项没走完」。
            var deepest = frames[^1];
            frames.Add(deepest with { ProducedChildCount = 0 });

            _capturedFrames = frames;
        }

        /// <summary>
        /// 统计一个被复用子树的旧观察：从旧部分索引里流式扫描一遍（不物化条目）。
        ///
        /// 为什么不直接用 checkpoint 的全局计数：那是整轮的计数，无法拆到单棵子树；
        /// 而子树跳过后的计数必须先行可对（否则 ObservedEntryCount 会与索引对不上）。
        /// </summary>
        private async Task ReuseSubtreeAsync(ScanEntry directory, CancellationToken ct)
        {
            long entries = 0;
            long files = 0;
            long directories = 0;
            long bytes = 0;

            var previous = _resumePlan!.PreviousIndexPath;

            using (var reader = ScanIndexReader.Open(previous, requireOrdered: true, nameComparison: _scanner._options.NameComparison))
            {
                await foreach (var existing in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
                {
                    if (!existing.Path.IsUnder(directory.Path))
                    {
                        continue;
                    }

                    entries++;

                    if (existing.IsDirectory)
                    {
                        directories++;
                    }
                    else
                    {
                        files++;
                        bytes += existing.Length;
                    }
                }
            }

            _state.OnReusedSubtree(entries, files, directories, bytes);
        }

        /// <summary>
        /// 登记一个即将被枚举的目录：让它在「已完成目录」清单里占住自己的前序位置。
        /// 不登记就只能追加，而后序的出栈顺序会破坏前缀的递增性（见 <see cref="RunState"/>）。
        /// </summary>
        private void RegisterDirectory(RelativePath directory)
        {
            _state.RegisterDirectory(directory);
        }

        /// <summary>
        /// 让一个目录帧出栈：标记完成、按节奏写 checkpoint。
        ///
        /// 完成顺序必须是「该目录的全部子项与子树都已写入索引」之后，
        /// 因此 checkout 点在 MoveNext 返回 false 之后（前序遍历序里这一段的末尾）。
        /// </summary>
        private async Task PopFrameAsync(Frame frame, bool failed, CancellationToken ct)
        {
            await frame.DisposeAsync().ConfigureAwait(false);
            _stack.Pop();

            // 「完成」已在枚举结束时结算（见 BuildFrameAsync）；这里只结算「走完了这个目录」。
            _state.OnDirectoryWalked();

            _directoriesSinceCheckpoint++;

            if (_directoriesSinceCheckpoint >= _scanner._options.CheckpointEveryDirectories)
            {
                _directoriesSinceCheckpoint = 0;
                await CheckpointAsync(ct).ConfigureAwait(false);
            }
        }

        // ------------------------------------------------------------ checkpoint

        /// <summary>
        /// 持久化点：索引 Flush(flushToDisk) → 原子写 checkpoint。
        ///
        /// 顺序不能反：checkpoint 记录的条目数必须 <= 索引里实际存在的记录数，
        /// 否则续扫时「尺寸一致性」检查会把 checkpoint 判为不可信。
        /// 「已完成目录数」也必须在写 checkpoint 之前就结算好（见 <see cref="RunState.OnDirectoryCompleted"/>）。
        /// </summary>
        private async Task CheckpointAsync(CancellationToken ct)
        {
            if (_writer is null)
            {
                return;
            }

            await _writer.FlushAsync(ct).ConfigureAwait(false);

            _state.ObservedEntryCount = _writer.EntryCount;

            await WriteCheckpointAsync(ct).ConfigureAwait(false);
        }

        private async Task WriteCheckpointAsync(CancellationToken ct)
        {
            var prefix = ScanCheckpoint.BoundPrefix(
                _state.CompletedDirectories,
                _scanner._options.MaxCompletedDirectoriesInCheckpoint);

            var frames = _capturedFrames ?? new List<ScanCheckpointFrame>(_stack.Count);

            if (_capturedFrames is null)
            {
                // Stack<T> 的枚举顺序是「栈顶 → 栈底」，checkpoint 需要根 → 栈顶。
                var buffer = new List<Frame>(_stack.Count);
                foreach (var frame in _stack)
                {
                    buffer.Add(frame);
                }

                for (var i = buffer.Count - 1; i >= 0; i--)
                {
                    frames.Add(new ScanCheckpointFrame
                    {
                        Directory = buffer[i].Directory.Value,
                        DirectoryFileId = buffer[i].DirectoryFileId,
                        ProducedChildCount = buffer[i].ProducedChildCount,
                    });
                }
            }

            var data = new ScanCheckpointData
            {
                SchemaVersion = ScanCheckpointData.CurrentSchemaVersion,
                EpochId = _epoch.Id,
                EndpointId = _epoch.EndpointId,
                RootIdentity = _state.RootIdentity,
                NameComparison = ScanIndexFormat.ToWireName(_scanner._options.NameComparison),
                ScannerVersion = _scanner._options.ScannerVersion,
                ExcludeSignature = _scanner._options.Excludes.Signature(),
                PartialIndexFileName = Path.GetFileName(_indexPath),
                ObservedEntryCount = _state.ObservedEntryCount,
                LastCompletedDirectory = _lastCompletedDirectory,
                LastEnumeratedDirectory = _lastCompletedDirectory,
                CompletedDirectoryCount = _state.CompletedCount,
                CompletedDirectoryPrefix = prefix,
                Interrupted = true,
                PendingFrames = frames,
                FileCount = _state.FileCount,
                DirectoryCount = _state.DirectoryCount,
                TotalBytes = _state.TotalBytes,
                TemporaryFileCount = _state.TemporaryFileCount,
                SkippedPathCount = (int)_state.SkippedPathCount,
                FailedDirectoryCount = _state.FailedDirectoryCount,
                HasAccessErrors = _state.HasAccessErrors,
                HasPermissionErrors = _state.HasPermissionErrors,
                HasSkippedPaths = _state.HasSkippedPaths,
                ConflictedPaths = _state.ConflictedPaths,
                SkippedPaths = _state.SkippedPaths,
                FailedDirectories = _state.FailedDirectories,
            };

            await ScanCheckpoint.WriteAsync(_checkpointPath, data, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// 本轮观察从哪个路径开始（旧索引里排在它之前的记录都必须原样保留）。
        ///
        /// 续扫时它是「被打断目录的父目录」（见 <see cref="ScanResumePlan.MergeBoundary"/>）。
        /// 父目录本轮会被重写，它排在被中断目录之前，因此旧索引里那条目录项必须一起丢掉，
        /// 否则同一条路径会出现两次、索引不再严格递增。
        /// </summary>
        private IReadOnlyList<string> BuildMergeBoundary()
        {
            if (_resumePlan?.MergeBoundary is not { } boundary)
            {
                return [];
            }

            return [boundary.Value];
        }

        // ------------------------------------------------------------ 发布

        /// <summary>
        /// 收尾：把本轮写到一半的索引封存，然后与续扫的旧段按前序序归并成最终索引。
        ///
        /// 归并是必要的：续扫时旧段是严格有序的、新段也是严格有序的，但两段拼接可能重叠
        /// （被打断目录被重走、其父目录的目录项被重写），直接拼接会破坏前序遍历序。
        /// 全新全量扫描不归并：原地把部分尾换成完成尾即可。
        /// </summary>
        private async Task PublishAsync(CancellationToken ct)
        {
            await EnsureWriterAsync(ct).ConfigureAwait(false);

            await _writer!.FlushAsync(ct).ConfigureAwait(false);
            await _writer.SealPartialAsync(ScanIndexFormat.PartialStatusSealed, ct).ConfigureAwait(false);

            var previous = _resumePlan?.PreviousIndexPath;
            var boundary = BuildMergeBoundary();
            var canMerge = _resumePlan is not null
                && previous is not null
                && File.Exists(previous)
                && boundary.Count > 0
                && await ScanStreamMerge.IsPrefixOfAsync(previous, _indexPath, _scanner._options.NameComparison, ct).ConfigureAwait(false);

            if (!canMerge)
            {
                // 只有本段：原地把部分尾换成完成尾，不需要归并。
                var summary = await _writer.CompleteAsync(ct).ConfigureAwait(false);
                _writer.Dispose();
                _writer = null;
                _state.ObservedEntryCount = summary.EntryCount;
                _indexPublished = true;

                if (previous is not null)
                {
                    // 旧的部分索引没有被合并进去：删掉它（本轮的结果已经是全量的，不需要它）。
                    Scanner.SafeDelete(previous);
                }

                return;
            }

            _writer.Dispose();
            _writer = null;

            // 归并的输出必须落到**另一个文件**：本轮段就是 _indexPath，而它此刻正被读游标打开着。
            // 直接写回同一个文件在 Windows 上必然失败（写者与读者不能共享同一句柄），
            // 也会把「边读边写」的中间状态暴露给读取端。写完再原子覆盖。
            var mergedPath = _indexPath + ".merged";

            var merge = new ScanStreamMerge(_scanner._options.NameComparison);
            var entries = merge.MergeAsync(
                [previous!],
                _indexPath,
                _resumePlan!.MergeBoundary!.Value,
                ct);

            var count = await ScanIndexStreamWriter.WriteCompletedAsync(
                mergedPath,
                _epoch.Id,
                _epoch.EndpointId,
                entries,
                _scanner._options.NameComparison,
                ct).ConfigureAwait(false);

            await AtomicFileReplace.MoveAsync(mergedPath, _indexPath, overwrite: true, ct).ConfigureAwait(false);

            DiscardedEntryCount += merge.DiscardedEntryCount;
            _state.ObservedEntryCount = count;

            // 旧 epoch 的部分索引已经被合并进去：现在才能删掉它。
            Scanner.SafeDelete(previous!);

            _indexPublished = true;
        }

        private async Task EnsureWriterAsync(CancellationToken ct)
        {
            if (_writer is not null)
            {
                return;
            }

            _writer = ScanIndexWriter.OpenResumable(
                _indexPath,
                _epoch.Id,
                _epoch.EndpointId,
                _resumePlan?.CompletedDirectoryCount ?? 0,
                _scanner._options.ScannerVersion,
                _scanner._options.NameComparison,
                _scanner._options.BatchSize);

            // 第一次打开写入器时就落下 checkpoint：即使随后立刻崩溃，也有一份可读的进度。
            await WriteCheckpointAsync(ct).ConfigureAwait(false);
        }

        // ------------------------------------------------------------ 建帧

        /// <summary>
        /// 填充一个目录帧：枚举 → 过滤 → 有界排序。
        ///
        /// 「枚举结束」是 checkpoint 的语义边界：只有枚举完的目录才敢写进「已完成目录」，
        /// 因为复用它的前提是「它的子项集合不会再变」。所以这里在枚举结束后立刻标记
        /// <see cref="Frame.Enumerated"/>，而把子树遍历留给调用方。
        /// 失败时按错误分类处理：根目录或端点不可用直接抛端点级错误，子目录失败只标记不完整。
        /// </summary>
        private async Task BuildFrameAsync(IFileSystemEndpoint endpoint, Frame frame, CancellationToken ct)
        {
            var directory = frame.Directory;

            RegisterDirectory(directory);

            var sorter = new DirectoryChildSorter(_scanner._options, _scanner._entryComparer);

            // 先挂到帧上：后面任何一条退出路径（成功/取消/失败）都由帧统一收尾，段文件不会漏删。
            frame.Sorter = sorter;

            try
            {
                await foreach (var raw in endpoint.EnumerateAsync(directory, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();

                    // 子项的 fileId 是**子项**的身份，不是目录的身份：目录身份只从 GetMetadataAsync 取。

                    // 临时文件不是用户文件（v3 文件操作事务与崩溃恢复 §6）。
                    if (TemporaryFileNaming.IsTemporaryFileName(raw.Path.Name))
                    {
                        _state.TemporaryFileCount++;
                        continue;
                    }

                    // 回收区目录不是用户文件：旧版本必须可恢复，但它不属于同步内容。
                    // 排除**任意层级**：回收区目录就放在同步 root 里（默认 <root>\.filesync-trash），
                    // 不排除就会把旧版本同步到对端（并在对端也长出一个回收区）。
                    //
                    // 这里**不能**记成「跳过的路径」：那会把本轮扫描标成不完整 → 同步拒绝运行
                    // （而回收区目录恰恰在 root 里，不排除就跑不起来）。
                    // 它是保留名、从来不会进索引也不会进基线，
                    // 所以「本轮没观察它」不会产生任何删除结论 —— 与临时文件同一种处理。
                    if (string.Equals(raw.Path.Name, ReservedPaths.TrashDirectoryName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // 联接/符号链接不跟随，避免环路；其他类型同样跳过。
                    // 被跳过的路径本轮没有观察，其缺失不得视为删除 → 记录下来。
                    if ((raw.Attributes & FileAttributes.ReparsePoint) != 0 || raw.Kind == EntryKind.Other)
                    {
                        _state.OnSkippedPath(raw.Path);
                        continue;
                    }

                    var entry = ScanEntry.FromDirectoryEntry(raw);

                    // ★ 排除规则在**扫描层**生效（T4.5 补齐）：
                    //   · 不算摘要（省掉整棵子树的读盘与哈希）；
                    //   · 目录被前缀规则覆盖时，下面就不再枚举它（连枚举都省了）。
                    //
                    // 但它**仍然要写进索引**：排除项必须被如实报出来（预览里的「排除项」），
                    // 而且索引里必须有它 —— 否则判定层会以为「这个路径不存在了」，
                    // 而「不存在」在三方判定里就是**删除结论**（排除绝不能变成删除）。
                    if (_scanner._options.Excludes.Matches(raw.Path))
                    {
                        await sorter.AddAsync(entry with { IsExcluded = true }, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_scanner._options.ComputeDigests && entry.Kind == EntryKind.File)
                    {
                        entry = await WithDigestAsync(endpoint, entry, ct).ConfigureAwait(false);
                    }

                    await sorter.AddAsync(entry, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                frame.Sorter = null;
                sorter.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                frame.Sorter = null;
                sorter.Dispose();

                var wrapped = EndpointErrors.Wrap(ex, directory);
                _state.OnDirectoryFailure(directory, wrapped.Kind);

                // 根目录失败或端点整体不可用 → 端点级错误。
                // 绝不能把远端当成空目录（阶段 0 实验五：断线时报 Win32 53 而不是 2/3）。
                if (directory.IsRoot || EndpointErrors.IsAvailabilityLoss(wrapped.Kind))
                {
                    throw wrapped;
                }

                frame.Enumerated = true;
                frame.Children = null;
                return;
            }

            _lastEnumerated = directory.Value;

            var children = await sorter.CompleteAsync(ct).ConfigureAwait(false);

            frame.Children = children;
            frame.Enumerated = true;

            // 枚举结束 = 这个目录的子项集合已经确定。checkpoint 的「已完成目录」就是按这个定义，
            // 因此必须在这里结算，而不是等子树走完再结算：
            // 子树里任何一层被打断，本轮都还没走到出栈，那样 checkpoint 会声称「一个目录都没完成」，
            // 续扫时便无从复用任何已完成的工作（断点等于白留）。
            _state.OnDirectoryCompleted(directory);
            _lastCompletedDirectory = directory.Value;
        }

        /// <summary>
        /// 计算完整内容摘要。哈希前后复核元数据：文件在计算过程中变化时摘要作废，
        /// 不得用不稳定的摘要参与内容等价判断（v3 同步引擎 §4）。
        /// </summary>
        private static async Task<ScanEntry> WithDigestAsync(
            IFileSystemEndpoint endpoint,
            ScanEntry entry,
            CancellationToken ct)
        {
            // 「哈希前」的长度与修改时间直接用枚举时拿到的值：
            // 枚举与元数据查询走的是同一套系统调用（File.GetLastWriteTimeUtc / FileInfo.Length），
            // 数值口径一致。差别只在时点：枚举更早，因此这里的比较比原来更保守 ——
            // 枚举之后、哈希之前被改过的文件同样会被判定为「不稳定」并丢弃摘要。
            // 保守方向是安全的：摘要作废只会让这一轮多同步一次，不会拿不稳定的摘要参与内容等价判断。
            var beforeLength = entry.Length;
            var beforeWriteTimeUtc = entry.LastWriteTimeUtc;

            string digest;
            try
            {
                await using var stream = await endpoint.OpenReadAsync(entry.Path, ct).ConfigureAwait(false);
                digest = ContentDigest.OfStream(stream, ct);
            }
            catch (EndpointException)
            {
                return entry;
            }

            FileMetadata? after;
            try
            {
                after = await endpoint.GetMetadataWithoutIdentityAsync(entry.Path, ct).ConfigureAwait(false);
            }
            catch (EndpointException)
            {
                return entry;
            }

            if (after is null
                || after.Length != beforeLength
                || after.LastWriteTimeUtc != beforeWriteTimeUtc)
            {
                // 文件在哈希过程中变化：本次摘要不可信，留空。
                return entry;
            }

            return entry with { FullHash = digest };
        }
    }

    // ---------------------------------------------------------------- 内部类型

    /// <summary>一个目录帧：已排序的子项流 + 对外部排序段的持有。</summary>
    private sealed class Frame : IAsyncDisposable
    {
        private IAsyncEnumerator<ScanEntry>? _enumerator;

        public Frame(RelativePath directory)
        {
            Directory = directory;
        }

        public RelativePath Directory { get; }

        /// <summary>
        /// 本目录的排序器（含它写出的排序段文件）。
        ///
        /// 必须挂在这个帧上：枚举成功时它的「有序条目流」会交给 <see cref="Children"/>，
        /// 而段文件要等这棵树遍历完才允许删。放在 BuildFrameAsync 的局部变量里就没人收尾，
        /// 段文件会永久留在 spill 目录（低内存场景下每个宽目录都会漏一批）。
        /// </summary>
        public DirectoryChildSorter? Sorter { get; set; }

        /// <summary>枚举完成之后的子项流（未完成或失败时为 null）。</summary>
        public IAsyncEnumerable<ScanEntry>? Children { get; set; }

        /// <summary>目录的端点文件身份（取该目录第一个子项的 fileId；端点不提供时为 null）。</summary>
        public string? DirectoryFileId { get; set; }

        /// <summary>本目录的枚举已经结束（它仍会留在栈上继续遍历子树）。</summary>
        public bool Enumerated { get; set; }

        /// <summary>上一个条目的名称（用于名称冲突检测）。</summary>
        public string? PreviousName { get; set; }

        /// <summary>本目录已经产出（并已写入索引）的直接子项数。</summary>
        public int ProducedChildCount { get; set; }

        /// <summary>取子项迭代器：只在枚举完成之后可用（失败目录没有子项）。</summary>
        public IAsyncEnumerator<ScanEntry> Enumerator(CancellationToken ct)
        {
            return _enumerator ??= (Children ?? Empty()).GetAsyncEnumerator(ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (_enumerator is not null)
            {
                await _enumerator.DisposeAsync().ConfigureAwait(false);
                _enumerator = null;
            }

            Sorter?.Dispose();
            Sorter = null;
        }

        private static async IAsyncEnumerable<ScanEntry> Empty()
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    private sealed class EntryNameComparer(IComparer<string> nameComparer) : IComparer<ScanEntry>
    {
        public int Compare(ScanEntry? x, ScanEntry? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            return nameComparer.Compare(x.Path.Name, y.Path.Name);
        }
    }
}
