using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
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

        var state = new RunState(resumePlan, _options.MaxCompletedDirectoriesInCheckpoint)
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

        // 收尾口径（T1.8 DoD「保留已完成目录与未完成目录清单」）：
        //
        // 「跑完但仍有失败目录」的扫描必须保留「已完成目录 + 待补扫目录」清单，
        // 否则下一轮只能整棵重扫。因此 ExecuteAsync 在这种情况下封存成可续扫的部分索引
        // （而不是发布完成索引），并写好与之一致的 checkpoint。
        // 其余情形（完整扫描、或已关闭续扫）一律删掉 checkpoint，避免残留误导；
        // 不完整本身已经被 ScanResult.IsComplete = false 如实报告，
        // 删除结论依旧被阻断（v3 低内存存储与扫描架构 §3「未完成扫描不能证明删除」）。
        if (!(!state.IsComplete && _options.ResumeEnabled && run.HasProgress))
        {
            ScanCheckpoint.Delete(checkpointPath);
        }

        return new ScanResult
        {
            Epoch = epoch with { CompletedAtUtc = DateTimeOffset.UtcNow },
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

        // 已完成前缀覆盖的顶层子树：前缀里每一项向上走到根，收集根目录下的那一层。
        var subtreeRoots = new List<RelativePath>();
        foreach (var item in prefix)
        {
            if (!ScanCheckpoint.TryParseDirectory(item, out var directory))
            {
                return null;
            }

            var top = directory;
            for (var i = 0; i < directory.SegmentCount - 1; i++)
            {
                top = top.Parent;
            }

            if (top.IsRoot)
            {
                // 根目录下的直接子项不是「整棵子树」，跳过（它的子项各自会被判定）。
                continue;
            }

            if (subtreeRoots.Count == 0 || !subtreeRoots[^1].Equals(top))
            {
                subtreeRoots.Add(top);
            }
        }

        // 被中断目录的身份复核：fileId 可用时必须是同一个目录（端点重置/重建目录 → 不能复用）。
        if (!VerifyPendingDirectoryIdentity(data))
        {
            return null;
        }

        // 栈顶帧就是被中断的目录：它的子项只写了一部分，续扫时必须整个重列。
        //
        // 但要区分两种「有未完成目录」的情形（T1.8 DoD）：
        // 1. 上一轮被中断（异常/取消）：栈是活的，栈顶帧目录有半成品记录 → InterruptedDirectory；
        // 2. 上一轮跑完但有目录枚举失败：栈已经空了，PendingFrames 全是我们记下的失败目录 → RetryDirectories，
        //    它们本轮会被正常枚举到（父目录重走时自然走到），因此不需要「裁切旧段」。
        var retryDirectories = new List<RelativePath>();
        RelativePath? interruptedDirectory = null;

        if (data.PendingFrames.Count > 0)
        {
            var rootOnly = data.PendingFrames.Count == 1
                && string.IsNullOrEmpty(data.PendingFrames[0].Directory);

            // 根帧是「活的栈」，还是仅仅「根本身枚举失败」？
            // 后者代表整轮什么都没观察到，CompletedDirectoryCount 不可能大于 1（根自己）。
            var looksLikeCompletedRun = !rootOnly && data.CompletedDirectoryCount > data.PendingFrames.Count;

            if (looksLikeCompletedRun)
            {
                foreach (var frame in data.PendingFrames)
                {
                    if (ScanCheckpoint.TryParseDirectory(frame.Directory, out var retry))
                    {
                        retryDirectories.Add(retry);
                    }
                }
            }
            else if (ScanCheckpoint.TryParseDirectory(data.PendingFrames[^1].Directory, out var interrupted))
            {
                interruptedDirectory = interrupted;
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
            CompletedSubtreeRoots = subtreeRoots,
            InterruptedDirectory = interruptedDirectory,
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

        /// <summary>
        /// 本轮枚举失败（因而整棵子树没有观察）的目录，按前序遍历序追加。
        ///
        /// 它们是真正的「未完成目录清单」：跑完但仍有失败目录时，checkpoint 要把它们写进 PendingFrames，
        /// 下一轮据此只补扫这几棵子树，而不是整轮重扫（T1.8 DoD）。
        /// </summary>
        private readonly List<ScanCheckpointFrame> _failedFrames = [];

        private long _directoriesSinceCheckpoint;
        private string _lastCompletedDirectory = string.Empty;
        private bool _indexPublished;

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

        public int DiscardedEntryCount { get; private set; }

        /// <summary>本轮是否有值得续扫的观察（写出去过至少一条记录）。</summary>
        public bool HasProgress => _state.EntryCount > 0;

        /// <summary>
        /// 把旧段里「被中断目录及其之后」的记录裁掉，只保留可以安全复用的前缀部分。
        ///
        /// 为什么必须裁：被中断的目录本轮会整个重列（它的子项只写了一部分），
        /// 旧段里那一段记录是新旧混合的，直接归并会把两轮的部分结果拼接成
        /// 一个看似有序、实则缺项/重复的索引。
        ///
        /// 返回裁切后的临时段路径；没有可复用前缀或不需要裁切时返回原段。
        /// </summary>
        private async Task<string?> TrimPreviousSegmentAsync(CancellationToken ct)
        {
            var plan = _resumePlan!;
            var comparison = _scanner._options.NameComparison;

            // 没有中断目录（正常完成前就停的文件末尾）→ 不需要裁。
            if (plan.InterruptedDirectory is not { } interrupted)
            {
                return plan.PreviousIndexPath;
            }

            var trimmedPath = _indexPath + ".prev-trimmed";
            var scratch = new byte[ScanIndexFormat.MaxRecordLength];
            var kept = 0L;

            // 裁切输出写成一份完整的索引（头 + 记录 + 完成尾）：
            // 归并器只接受「带头的索引段」，不认裸记录流。
            await using (var output = new FileStream(trimmedPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
            {
                var header = BuildSegmentHeader(plan.PreviousEpochId, _epoch.EndpointId);
                var crc = new System.IO.Hashing.Crc32();
                crc.Append(header);
                await output.WriteAsync(header, ct).ConfigureAwait(false);

                using var reader = ScanIndexReader.Open(
                    plan.PreviousIndexPath,
                    requireOrdered: true,
                    nameComparison: comparison);

                await foreach (var entry in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
                {
                    if (PathOrder.Compare(entry.Path, interrupted, comparison) >= 0
                        && !IsReusedSubtreeRecord(entry.Path, interrupted))
                    {
                        // 落在「本轮已重列」范内的旧记录：丢弃。
                        // （被复用、已完成的子树不属于重列范围，必须保留。）
                        DiscardedEntryCount++;
                        continue;
                    }

                    var size = ScanIndexFormat.Encode(entry, scratch);
                    crc.Append(scratch.AsSpan(0, size));
                    await output.WriteAsync(scratch.AsMemory(0, size), ct).ConfigureAwait(false);
                    kept++;
                }

                var footer = new byte[ScanIndexFormat.CompleteFooterLength];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(footer, kept);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(sizeof(long)), crc.GetCurrentHashAsUInt32());
                ScanIndexFormat.EndMagic.CopyTo(footer.AsSpan(sizeof(long) + sizeof(uint)));

                await output.WriteAsync(footer, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            if (kept == 0)
            {
                // 前缀部分一条都不剩：没有可复用的，整段都不用。
                Scanner.SafeDelete(trimmedPath);
                return null;
            }

            return trimmedPath;
        }

        /// <summary>
        /// 该旧记录是否属于「本轮不会重列」的复用子树。
        ///
        /// 被中断的目录 D 本轮会整个重列，但它内部可能有**已经完成**的兄弟子树，
        /// 那些子树本轮是直接跳过的（它们的旧记录必须保留，否则归并后就少了内容）。
        /// </summary>
        private bool IsReusedSubtreeRecord(RelativePath path, RelativePath interrupted)
        {
            foreach (var root in _resumePlan!.CompletedSubtreeRoots)
            {
                if (path == root || path.IsUnder(root))
                {
                    return true;
                }
            }

            // D 本身以及 D 下面未被完成子树覆盖的内容都会本轮重列。
            return !path.IsUnder(interrupted) && path != interrupted;
        }

        /// <summary>构造索引段文件头（与 ScanIndexWriter 一致；不带可续扫头）。</summary>
        private static byte[] BuildSegmentHeader(Guid epochId, string endpointId)
        {
            var endpointBytes = System.Text.Encoding.UTF8.GetByteCount(endpointId);
            var header = new byte[ScanIndexFormat.FileMagic.Length + sizeof(int) + 16 + sizeof(long) + sizeof(int) + endpointBytes];

            var position = 0;
            ScanIndexFormat.FileMagic.CopyTo(header.AsSpan(position));
            position += ScanIndexFormat.FileMagic.Length;

            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), ScanIndexFormat.CurrentVersion);
            position += sizeof(int);

            epochId.TryWriteBytes(header.AsSpan(position, 16));
            position += 16;

            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(position), DateTimeOffset.UtcNow.UtcTicks);
            position += sizeof(long);

            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), endpointBytes);
            position += sizeof(int);

            System.Text.Encoding.UTF8.GetBytes(endpointId, header.AsSpan(position));

            return header;
        }

        /// <summary>
        /// 走完一整轮：续扫时先归并、再判断是否还需要继续走未完成目录，最后发布索引。
        ///
        /// 结束尾的选择（T1.8 DoD「保留已完成目录与未完成目录清单」）：
        /// 本轮跑完但仍有目录观察不到（枚举失败）时，索引不能写成「完成尾」——
        /// 那会让下一轮误以为这是一份完整观察、无内容可补。它必须保留为**可续扫的部分索引**，
        /// 与一份记录了「已完成目录 + 待补扫目录」的 checkpoint 配套。
        /// </summary>
        public async Task ExecuteAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
        {
            await WalkAsync(endpoint, ct).ConfigureAwait(false);

            if (!_state.IsComplete && _scanner._options.ResumeEnabled && _state.EntryCount > 0)
            {
                // 跑完但仍有未完成目录：保留可续扫形态（部分索引 + checkpoint）。
                await FinishResumableAsync(ct).ConfigureAwait(false);
                return;
            }

            // 所有目录都走完了：把「旧段 + 新段」归并成一个严格前序的索引并发布。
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

            foreach (var frame in _stack)
            {
                await frame.DisposeAsync().ConfigureAwait(false);
            }

            _stack.Clear();

            if (hasProgress)
            {
                // 中断可能发生在「某一帧还没入栈」时（例如根本目录枚举就失败，或者子目录建帧失败）：
                // 此时栈已经空了，但 checkpoint 必须仍能表达「从根开始、待补扫的目录是哪些」。
                // 没有根帧的 checkpoint 会被续扫逻辑判为不可信（复用前缀无从校验），整份观察就白白丢掉。
                if (_capturedFrames is null || _capturedFrames.Count == 0)
                {
                    _capturedFrames = new List<ScanCheckpointFrame>(_failedFrames);
                }

                // 仍然没有根帧：补一个，保证 checkpoint 描述的是「从根重走」而不是「从中间重走」。
                if (_capturedFrames.Count == 0 || !string.IsNullOrEmpty(_capturedFrames[0].Directory))
                {
                    _capturedFrames.Insert(0, new ScanCheckpointFrame { Directory = string.Empty });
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
            var root = await CreateFrameAsync(endpoint, RelativePath.Root, ct).ConfigureAwait(false);
            if (root is null)
            {
                // 根目录失败会被当作端点级错误抛出；这里只是防御。
                return;
            }

            _stack.Push(root);

            try
            {
                while (_stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    var frame = _stack.Peek();
                    frame.Enumerator ??= frame.Children.GetAsyncEnumerator(ct);

                    bool moved;
                    try
                    {
                        moved = await frame.Enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (EndpointException ex)
                    {
                        // 枚举中途失败：只影响这个目录，其余部分继续扫描。
                        _state.OnDirectoryFailure(frame.Directory, ex.Kind);
                        moved = false;
                    }

                    if (!moved)
                    {
                        await PopFrameAsync(frame, ct).ConfigureAwait(false);
                        continue;
                    }

                    var entry = frame.Enumerator.Current;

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

                    // 旧 epoch 已完成子树不重新枚举（T1.8 的 DoD「已完成子树不重复枚举」）：
                    // 目录项本身仍然写入（父目录的观察必须完整，计数也才对得上），
                    // 但不再枚举它的子树 —— 那些子项已经在旧段的索引里。
                    if (_resumePlan is not null && _resumePlan.IsCompletedSubtree(entry.Path))
                    {
                        await ReuseSubtreeAsync(entry, ct).ConfigureAwait(false);
                        continue;
                    }

                    var child = await CreateFrameAsync(endpoint, entry.Path, ct).ConfigureAwait(false);
                    if (child is not null)
                    {
                        _stack.Push(child);
                    }
                }
            }
            finally
            {
                // 中断时栈上的帧就是「未完成目录」：必须在清理之前快照下来，
                // 否则 checkpoint 里会丢掉 pending 帧（下一轮无法定位被中断的目录）。
                if (_stack.Count > 0)
                {
                    CapturePendingFrames();
                }

                // 异常或取消时也必须清理排序段文件（帧的 Dispose 是幂等的）。
                foreach (var frame in _stack)
                {
                    await frame.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>把当前栈（根 → 栈顶）快照到 checkpoint 待写列表。</summary>
        private void CapturePendingFrames()
        {
            var frames = new List<ScanCheckpointFrame>(_stack.Count);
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

            _capturedFrames = frames;
        }

        /// <summary>
        /// 记录一个「本轮没有观察到任何子项」的目录。
        ///
        /// 它的整棵子树本轮都是未知的：必须进入未完成目录清单，
        /// 否则「跑完但目录失败」的 checkpoint 会缺项，下一轮无法定位要补扫的子树。
        /// </summary>
        private void RecordFailedDirectory(RelativePath directory)
        {
            foreach (var frame in _failedFrames)
            {
                if (string.Equals(frame.Directory, directory.Value, StringComparison.Ordinal))
                {
                    return;
                }
            }

            _failedFrames.Add(new ScanCheckpointFrame
            {
                Directory = directory.Value,
                DirectoryFileId = null,
                ProducedChildCount = 0,
            });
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
        /// 让一个目录帧出栈：标记完成、按节奏写 checkpoint。
        ///
        /// 完成顺序必须是「该目录的全部子项与子树都已写入索引」之后，
        /// 因此 checkout 点在 MoveNext 返回 false 之后（前序遍历序里这一段的末尾）。
        /// </summary>
        private async Task PopFrameAsync(Frame frame, CancellationToken ct)
        {
            await frame.DisposeAsync().ConfigureAwait(false);
            _stack.Pop();

            _state.OnDirectoryCompleted(frame.Directory, _scanner._options.NameComparison);
            _lastCompletedDirectory = frame.Directory.Value;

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

            var frames = _capturedFrames ?? new List<ScanCheckpointFrame>(_stack.Count + _failedFrames.Count);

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
                    var frame = buffer[i];
                    frames.Add(new ScanCheckpointFrame
                    {
                        Directory = frame.Directory.Value,
                        DirectoryFileId = frame.DirectoryFileId,
                        ProducedChildCount = frame.ProducedChildCount,
                    });
                }

                // 本轮枚举失败的目录同样是「未完成目录」：整棵子树没有观察到，
                // 续扫时必须补扫它们，否则索引会缺内容而扫描却自称跑完了。
                frames.AddRange(_failedFrames);
            }

            var data = new ScanCheckpointData
            {
                SchemaVersion = ScanCheckpointData.CurrentSchemaVersion,
                EpochId = _epoch.Id,
                EndpointId = _epoch.EndpointId,
                RootIdentity = _state.RootIdentity,
                NameComparison = ScanIndexFormat.ToWireName(_scanner._options.NameComparison),
                ScannerVersion = _scanner._options.ScannerVersion,
                PartialIndexFileName = Path.GetFileName(_indexPath),
                ObservedEntryCount = _state.ObservedEntryCount,
                LastCompletedDirectory = _lastCompletedDirectory,
                CompletedDirectoryCount = _state.CompletedCount,
                CompletedDirectoryPrefix = prefix,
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
        /// 收尾：把本轮的部分索引封存成「可续扫的部分尾」并写一份与之自洽的 checkpoint。
        ///
        /// 用于「跑完但仍有失败目录」的扫描（T1.8 DoD）：本轮观察已经可信，但未完成的目录必须留待下一轮补扫，
        /// 因此要留下非完成尾的索引 + checkpoint。绝不能写成完成尾：那会让下一轮误以为无内容可补。
        /// </summary>
        public async Task FinishResumableAsync(CancellationToken ct)
        {
            if (_writer is null)
            {
                return;
            }

            await _writer.FlushAsync(ct).ConfigureAwait(false);
            await _writer.SealPartialAsync(ScanIndexFormat.PartialStatusSealed, ct).ConfigureAwait(false);
            _state.ObservedEntryCount = _writer.EntryCount;

            _writer.Dispose();
            _writer = null;

            // 部分索引已经在磁盘上：checkpoint 必须指向它，否则下一轮读不到可续扫的段。
            await WriteCheckpointAsync(ct).ConfigureAwait(false);
        }

        // ------------------------------------------------------------ 发布

        /// <summary>
        /// 把本轮写到一半的索引封存，然后与续扫的旧段一起归并成最终索引。
        ///
        /// 归并是必要的：续扫时旧段是严格有序的、新段也是严格有序的，但两段拼接可能重叠
        /// （被中断目录被整个重列），直接拼接会破坏前序遍历序。
        /// 全新全量扫描也走同一条路径：归并器负责写完成尾并重新读取校验，
        /// 这样「扫描器产出的索引」只有一个发布口径。
        ///
        /// 归并的输出必须先落到一个独立文件，再改名回 <see cref="_indexPath"/>：
        /// 本轮的段自己也是输入之一，而归并器要求输入与输出不得重叠。
        /// </summary>
        private async Task PublishAsync(CancellationToken ct)
        {
            await EnsureWriterAsync(ct).ConfigureAwait(false);

            await _writer!.FlushAsync(ct).ConfigureAwait(false);
            await _writer.SealPartialAsync(ScanIndexFormat.PartialStatusSealed, ct).ConfigureAwait(false);

            var segmentPaths = new List<string>(2);
            if (_resumePlan is not null && File.Exists(_resumePlan.PreviousIndexPath))
            {
                // 被中断目录（及之后）的旧记录必须丢弃：那个目录本轮已经整个重列，
                // 旧段里属于它（或排在它之后）的记录都是崩溃时的半成品。
                // 这里流式裁切一遍（不物化），计数就是 DiscardedEntryCount。
                var trimmed = await TrimPreviousSegmentAsync(ct).ConfigureAwait(false);
                if (trimmed is not null)
                {
                    segmentPaths.Add(trimmed);
                }
            }

            segmentPaths.Add(_indexPath);

            if (segmentPaths.Count == 1)
            {
                // 只有本段：原地把部分尾换成完成尾，不需要归并。
                var summary = await _writer.CompleteAsync(ct).ConfigureAwait(false);
                _writer.Dispose();
                _writer = null;
                _state.ObservedEntryCount = summary.EntryCount;
                _indexPublished = true;
                return;
            }

            _writer.Dispose();
            _writer = null;

            var mergedPath = _indexPath + ".merged";

            await ScanIndexSegmentMerger.MergeAsync(
                segmentPaths,
                mergedPath,
                _epoch.Id,
                _epoch.EndpointId,
                _scanner._options.MaxOpenRuns,
                ct).ConfigureAwait(false);

            // 归并器已经重新读取校验过：改名即发布。
            File.Move(mergedPath, _indexPath, overwrite: true);

            // 旧 epoch 的部分索引已经被合并进去：现在才能删掉它。
            if (_resumePlan is not null)
            {
                Scanner.SafeDelete(_resumePlan.PreviousIndexPath);
                Scanner.SafeDelete(_resumePlan.PreviousIndexPath + ".ckpt");
            }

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
        /// 建立一个目录帧：枚举 → 过滤 → 有界排序。
        /// 失败时按错误分类处理：根目录或端点不可用直接抛端点级错误，子目录失败只标记不完整。
        /// </summary>
        private async Task<Frame?> CreateFrameAsync(IFileSystemEndpoint endpoint, RelativePath directory, CancellationToken ct)
        {
            var sorter = new DirectoryChildSorter(_scanner._options, _scanner._entryComparer);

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
                    if (directory.IsRoot && string.Equals(raw.Path.Name, ReservedPaths.TrashDirectoryName, StringComparison.Ordinal))
                    {
                        _state.OnSkippedPath(raw.Path);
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

                    if (_scanner._options.ComputeDigests && entry.Kind == EntryKind.File)
                    {
                        entry = await WithDigestAsync(endpoint, entry, ct).ConfigureAwait(false);
                    }

                    await sorter.AddAsync(entry, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                sorter.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                sorter.Dispose();

                var wrapped = EndpointErrors.Wrap(ex, directory);
                _state.OnDirectoryFailure(directory, wrapped.Kind);
                RecordFailedDirectory(directory);

                // 根目录失败或端点整体不可用 → 端点级错误。
                // 绝不能把远端当成空目录（阶段 0 实验五：断线时报 Win32 53 而不是 2/3）。
                if (directory.IsRoot || EndpointErrors.IsAvailabilityLoss(wrapped.Kind))
                {
                    throw wrapped;
                }
                return null;
            }

            var children = await sorter.CompleteAsync(ct).ConfigureAwait(false);
            return new Frame(directory, children, sorter, directoryFileId: null);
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
            FileMetadata? before;
            try
            {
                before = await endpoint.GetMetadataAsync(entry.Path, ct).ConfigureAwait(false);
            }
            catch (EndpointException)
            {
                return entry;
            }

            if (before is null)
            {
                return entry;
            }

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
                after = await endpoint.GetMetadataAsync(entry.Path, ct).ConfigureAwait(false);
            }
            catch (EndpointException)
            {
                return entry;
            }

            if (after is null
                || after.Length != before.Length
                || after.LastWriteTimeUtc != before.LastWriteTimeUtc)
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
        public Frame(
            RelativePath directory,
            IAsyncEnumerable<ScanEntry> children,
            DirectoryChildSorter sorter,
            string? directoryFileId)
        {
            Directory = directory;
            Children = children;
            Sorter = sorter;
            DirectoryFileId = directoryFileId;
        }

        public RelativePath Directory { get; }

        public IAsyncEnumerable<ScanEntry> Children { get; }

        public DirectoryChildSorter Sorter { get; }

        /// <summary>目录的端点文件身份（取该目录第一个子项的 fileId；端点不提供时为 null）。</summary>
        public string? DirectoryFileId { get; }

        public IAsyncEnumerator<ScanEntry>? Enumerator { get; set; }

        /// <summary>上一个条目的名称（用于名称冲突检测）。</summary>
        public string? PreviousName { get; set; }

        /// <summary>本目录已经产出（并已写入索引）的直接子项数。</summary>
        public int ProducedChildCount { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (Enumerator is not null)
            {
                await Enumerator.DisposeAsync().ConfigureAwait(false);
                Enumerator = null;
            }

            Sorter.Dispose();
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
